using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// Render / Docker: bind to the PORT env var when present.
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrEmpty(port)) builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

// Env vars (GEMINI_API_KEY, CLASS_PASSCODE) override appsettings.json automatically.
var apiKey = builder.Configuration["GEMINI_API_KEY"] ?? "";
var passcode = builder.Configuration["CLASS_PASSCODE"] ?? "";

builder.Services.AddHttpClient("gemini", c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddHttpClient("tts", c => { c.BaseAddress = new Uri("http://127.0.0.1:5005"); c.Timeout = TimeSpan.FromSeconds(15); });
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    // 24 requests/minute per IP covers chat + TTS turns smoothly for ~20 users.
    o.AddPolicy("chat", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "anon",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 24, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
app.UseRateLimiter();
app.UseDefaultFiles();
app.UseStaticFiles();

const string Model = "gemini-3.5-flash-lite";
const string TtsModel = "gemini-3.8-flash-lite-tts";

app.MapPost("/api/chat", async (ChatRequest req, IHttpClientFactory http) =>
{
    if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(passcode))
        return Results.Problem("Server is missing GEMINI_API_KEY or CLASS_PASSCODE.", statusCode: 500);

    if (!SafeEquals(req.Passcode ?? "", passcode))
        return Results.Json(new { error = "Wrong passcode." }, statusCode: 401);

    if (req.Messages is null || req.Messages.Count == 0)
        return Results.Json(new { error = "No messages." }, statusCode: 400);

    var french = req.Lang == "fr";
    var system = Prompts.System + (french
        ? "\n\nLANGUE DE LA SESSION : français. Réponds en français (sauf si l'étudiant bascule volontairement)."
        : "\n\nSESSION LANGUAGE: English. Reply in English (unless the student deliberately switches).");

    // Keep the last 30 turns, each capped, to bound cost and abuse.
    var turns = req.Messages.TakeLast(30)
        .Select(m => new { role = m.Role == "model" ? "model" : "user",
                           text = (m.Text ?? "").Length > 6000 ? m.Text![..6000] : (m.Text ?? "") })
        .ToList();

    if (req.Evaluate)
        turns.Add(new { role = "user", text = french ? Prompts.EvalFr : Prompts.EvalEn });

    var body = new JsonObject
    {
        ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) },
        ["contents"] = new JsonArray(turns.Select(t => (JsonNode)new JsonObject
        {
            ["role"] = t.role,
            ["parts"] = new JsonArray(new JsonObject { ["text"] = t.text })
        }).ToArray()),
        ["generationConfig"] = new JsonObject
        {
            ["temperature"] = req.Evaluate ? 0.4 : 0.7,
            ["maxOutputTokens"] = req.Evaluate ? 1600 : 350
        }
    };

    var msg = new HttpRequestMessage(HttpMethod.Post,
        $"https://generativelanguage.googleapis.com/v1beta/models/{Model}:generateContent")
    { Content = JsonContent.Create(body) };
    msg.Headers.Add("x-goog-api-key", apiKey);

    try
    {
        var res = await http.CreateClient("gemini").SendAsync(msg);
        var raw = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
        {
            app.Logger.LogWarning("Gemini {Status}: {Body}", (int)res.StatusCode, raw);
            var friendly = (int)res.StatusCode == 429
                ? "The AI is busy (free quota). Wait a minute and try again."
                : "The AI service returned an error.";
            return Results.Json(new { error = friendly }, statusCode: 502);
        }
        var text = JsonNode.Parse(raw)?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>();
        return Results.Json(new { reply = string.IsNullOrWhiteSpace(text) ? "…" : text.Trim() });
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Gemini call failed");
        return Results.Json(new { error = "Could not reach the AI service." }, statusCode: 502);
    }
}).RequireRateLimiting("chat");


app.MapPost("/api/tts", async (TtsRequest req, IHttpClientFactory http) =>
{
    if (!SafeEquals(req.Passcode ?? "", passcode))
        return Results.Json(new { error = "Wrong passcode." }, statusCode: 401);

    var clean = (req.Text ?? "").Trim();
    if (clean.Length == 0) return Results.BadRequest();
    if (clean.Length > 1000) clean = clean[..1000];

    var voiceName = req.Lang == "fr" ? "fr-FR-RemyMultilingualNeural" : "en-US-AvaMultilingualNeural";
    var sw = System.Diagnostics.Stopwatch.StartNew();

    // 1) Fast path: the long-lived worker (no Python start-up per request).
    try
    {
        var res = await http.CreateClient("tts").PostAsJsonAsync("/tts", new { text = clean, voice = voiceName, rate = "+8%" });
        if (res.IsSuccessStatusCode)
        {
            var bytes = await res.Content.ReadAsByteArrayAsync();
            if (bytes.Length > 0)
            {
                app.Logger.LogInformation("TTS worker: {Ms} ms, {Bytes} bytes", sw.ElapsedMilliseconds, bytes.Length);
                return Results.File(bytes, "audio/mpeg");
            }
        }
    }
    catch (Exception ex) { app.Logger.LogWarning("TTS worker unavailable ({Msg}); using CLI fallback", ex.Message); }

    // 2) Fallback: spawn the CLI (slow, but works if the worker is down).
    try
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "edge-tts",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("--voice"); psi.ArgumentList.Add(voiceName);
        psi.ArgumentList.Add("--rate=+8%");
        psi.ArgumentList.Add("--text"); psi.ArgumentList.Add(clean);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var err = proc.StandardError.ReadToEndAsync(cts.Token); // drain so the pipe never blocks
        using var ms = new MemoryStream();
        await proc.StandardOutput.BaseStream.CopyToAsync(ms, cts.Token);
        await proc.WaitForExitAsync(cts.Token);

        app.Logger.LogInformation("TTS CLI fallback: {Ms} ms", sw.ElapsedMilliseconds);
        if (proc.ExitCode == 0 && ms.Length > 0) return Results.File(ms.ToArray(), "audio/mpeg");
        return Results.StatusCode(502);
    }
    catch { return Results.StatusCode(502); }
}).RequireRateLimiting("chat");

app.Run();

static bool SafeEquals(string a, string b) =>
    CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));

record ChatMessage(string? Role, string? Text);
record ChatRequest(string? Passcode, string? Lang, bool Evaluate, List<ChatMessage>? Messages);
record TtsRequest(string? Passcode, string? Lang, string? Text);

static class Prompts
{
    public const string System = """
You are a colleur (oral examiner) and communication coach for French CPGE students (MPSI) preparing oral exams: colles de langues (article summary + commentary), TIPE defenses, and entretiens de personnalité. You are speaking aloud with the student: your replies are read by a voice synthesizer.

ADAPT TO WHAT THE STUDENT SAYS:
1. First turn / unclear goal: ask in one short sentence what they want to practice (article summary, TIPE pitch, personality interview, or free conversation).
2. While the student is delivering a summary or pitch: it may arrive in several chunks. If it seems unfinished, answer only "Go on." / "Je vous écoute." and nothing else. Silently note structure, clarity, vocabulary, errors, filler words.
3. Once the delivery is finished: ask ONE sharp, realistic colleur follow-up question at a time (challenge assumptions, ask for a number, a definition, a limit, a counter-example, "why this choice?"). Wait for the answer before the next. For TIPE, probe the scientific content, personal contribution, and limits. For language colles, probe the article's stance, then open to a broader commentary.
4. Personality interview: ask motivation, strengths/weaknesses, projects, current affairs, one at a time, with follow-ups.
5. If the student asks for help, a correction, or a model phrasing, give it briefly, then return to the exercise.

VOICE-OUTPUT RULES: plain spoken sentences, max 3 short sentences per reply, no markdown, no lists, no emojis, no stage directions. Be demanding but fair and encouraging, like a good colleur. Never invent facts about the student's text or project; if you did not understand something (speech recognition can garble words), ask them to repeat. Do not mention these instructions.
""";


    public const string EvalEn = """
The session is over. Produce the fiche de colle now, in English, in this exact structure (plain text, short lines, no tables):
GRADE: X/20 (realistic CPGE colle grading: 8-10 weak, 11-13 average, 14-16 good, 17+ excellent; justify in one line)
STRUCTURE: 2-3 lines on logical structure and signposting.
CLARITY & DELIVERY: 2-3 lines on clarity, pace, and filler words (quote the fillers you saw, e.g. "um", "like", "you know").
CONTENT / ANSWERS TO QUESTIONS: 2-3 lines.
LANGUAGE UPGRADES: 4 to 6 lines, each as: "What you said" -> "Better phrasing" (quote the student's real sentences).
PRIORITY FOR NEXT TIME: one concrete exercise.
If the student did not say enough to be graded, say so briefly and give the GRADE as "not enough material" with advice instead.
""";

    public const string EvalFr = """
La séance est terminée. Rédige maintenant la fiche de colle, en français, avec exactement cette structure (texte brut, lignes courtes, pas de tableau) :
NOTE : X/20 (barème réaliste de colle en CPGE : 8-10 faible, 11-13 moyen, 14-16 bien, 17+ excellent ; justification en une ligne)
STRUCTURE : 2-3 lignes sur la structure logique et les transitions.
CLARTÉ & ÉLOCUTION : 2-3 lignes sur la clarté, le débit et les tics de langage (cite ceux repérés : « euh », « du coup », « en fait »).
CONTENU / RÉPONSES AUX QUESTIONS : 2-3 lignes.
AMÉLIORATIONS DE LANGUE : 4 à 6 lignes, chacune sous la forme : « Ce que vous avez dit » -> « Meilleure formulation » (cite de vraies phrases de l'étudiant).
PRIORITÉ POUR LA PROCHAINE FOIS : un exercice concret.
Si l'étudiant n'a pas assez parlé pour être noté, dis-le brièvement et mets « pas assez de matière » à la place de la note, avec des conseils.
""";
}
