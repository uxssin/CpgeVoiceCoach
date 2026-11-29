"""Long-lived Edge-TTS worker. Started once by the container; Program.cs calls it on 127.0.0.1:5005.
Removes the per-request Python start-up and streams audio as soon as the first chunk arrives."""
import asyncio
import edge_tts
from aiohttp import web


async def synth(request: web.Request) -> web.StreamResponse:
    d = await request.json()
    text, voice = d["text"], d["voice"]
    stream = edge_tts.Communicate(text, voice, rate=d.get("rate", "+8%")).stream()
    first = None
    try:
        async for ch in stream:
            if ch["type"] == "audio":
                first = ch["data"]
                break
    except Exception:
        return web.Response(status=502)
    if first is None:
        return web.Response(status=502)
    resp = web.StreamResponse(headers={"Content-Type": "audio/mpeg"})
    await resp.prepare(request)
    await resp.write(first)
    try:
        async for ch in stream:
            if ch["type"] == "audio":
                await resp.write(ch["data"])
    except Exception:
        pass
    await resp.write_eof()
    return resp


app = web.Application()
app.add_routes([web.post("/tts", synth), web.get("/health", lambda r: web.Response(text="ok"))])

if __name__ == "__main__":
    web.run_app(app, host="127.0.0.1", port=5005, print=None)
