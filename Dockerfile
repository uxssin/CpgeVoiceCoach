FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:8.0
RUN apt-get update && apt-get install -y --no-install-recommends python3 python3-pip \
    && pip3 install --no-cache-dir --break-system-packages edge-tts \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app .
COPY tts_worker.py /app/tts_worker.py
# Render injects PORT at runtime; Program.cs binds to it.
# The TTS worker stays alive in the background; the CLI in Program.cs remains as a fallback.
ENTRYPOINT ["sh", "-c", "python3 /app/tts_worker.py & exec dotnet CpgeVoiceCoach.dll"]
