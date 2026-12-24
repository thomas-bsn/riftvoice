# Rift Voice

Proximity voice chat for League of Legends custom games. Avalonia client (`LoLProximityChat.App`, Windows) finds its champion on the minimap and sends its position over SignalR to an ASP.NET Core server (`LoLProximityChat.Server`), which computes a volume for each pair of players and relays WebRTC signaling; the voice flows peer to peer between the apps (SIPSorcery + NAudio + Opus), each applying its volumes to the streams it receives. No Discord.

## Working with the user
- Answer in **French**, short (they say "tldr" when it's too long). They are a beginner with build concepts.
- Big features: write a spec and tickets, and **wait for an explicit go-ahead** before coding. Bugs and small requests: go.
- Specs and tickets live in GitHub issues (sub-issues). Open specs: #40 (integrated voice, Discord removed), #50 (catch up with LoLProxChat, then do better).

## Branches and releases
- Work on **`dev`**, push to `dev`, then open a PR `dev` → `main`. Never push to `main` (ruleset "Protect main": no direct push, CI `test` required). Never delete `dev` when merging.
- On `main`, CI publishes only what changed: app (`LoLProximityChat.App/`, `LoLProximityChat.Core/`) → GitHub release `RiftVoice.exe`; server (`LoLProximityChat.Server/`, `Dockerfile`) → image `ghcr.io/thomas-bsn/riftvoice-server`.
- Push over https (`git push https://github.com/thomas-bsn/riftvoice.git dev`): ssh fails under WSL. `gh` may be old: use `gh api` when a flag is missing.

## Builds
- **Release** = community build: server fixed to `https://riftvoice.thomas-forge.dev`, **no test mode, no server setting**.
- **Debug**: server `http://localhost:5128` (editable), test mode (room `TEST`).
- Server deployed on the user's Forgeyard (self-hosted PaaS) from the GHCR image: port 8080, variables `TURN_SECRET` (coturn next to it, see docker-compose; the relay's address is the box's public IP, found by the server, or `TURN_HOST` / `TURN_URLS`), `ADMIN_USERNAME`, `ADMIN_PASSWORD`, volume on `/data` (game history, admin sessions). Dashboard at `/admin`.
- Protocol: `SignalRClient.ProtocolVersion` / `ProximityHub.MinClientVersion` (6). Bumping it turns older apps away: server and app ship together.

## Code
- Older source files are **CRLF + UTF-8 BOM**, newer ones LF: keep each file's own line endings and BOM when editing.
- Tests (`LoLProximityChat.Tests`, xUnit) run on Linux: testable client logic lives in files without Windows dependencies, linked into the test project (`<Compile Include="..." Link=...>`). The App builds on Linux with `dotnet build LoLProximityChat.App -p:EnableWindowsTargeting=true` but only runs on Windows.
- Run `dotnet test LoLProximityChat.Tests` before pushing.

## LoLProxChat is the reference
The idea and the ONNX champion classifier come from https://github.com/danthi123/LoLProxChat (AGPL-3.0, Riot-approved). Don't redo its research: for each feature, first port its most recent solution (cite file and version) and make it work, then measure and do better, or rework its architecture where it has a real flaw. Keep its model files current per patch. See spec #50.
