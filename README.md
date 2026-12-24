# Rift Voice

Proximity voice chat for League of Legends custom games: the closer a champion is on the map, the louder you hear its player.

Windows only. Free and open source. No account, no Discord: players are known by their Riot ID.

## How it works

```mermaid
flowchart LR
    A["Rift Voice, player A"] -- "own position, enemy icons seen" --> S["Server"]
    B["Rift Voice, player B"] -- "own position, enemy icons seen" --> S
    S -- "volume of each player" --> A
    S -- "volume of each player" --> B
    A <-- "voice, peer to peer" --> B
```

1. The app reads Riot's local APIs to know the players of the custom game, and finds your champion on the minimap with color detection and an image classifier, on your PC.
2. It sends that position to the server, with the positions of the enemy icons your minimap shows. The server computes a volume for each pair of players: 100 % up to 900 units, then a fade to silence at 1350 units, about a champion's sight range. An enemy your minimap does not show is silent.
3. Voices go directly between the players (WebRTC, Opus), and only to those who can hear them.

It reads no game memory, injects nothing and sends no input to the game: see [docs/compliance.md](docs/compliance.md).

## Play

You need Windows 10 or 11, and every player who wants to talk needs the app.

1. Download `RiftVoice.exe` from the [latest release](https://github.com/thomas-bsn/riftvoice/releases/latest) and start it. There is nothing to install.
2. Pick your mic and how you talk: push-to-talk (`V` by default) or voice detection.
3. Create or join a custom game in League. The app shows who in the lobby has Rift Voice.
4. Play: the app joins the voice room on the loading screen and leaves it at the end of the game.

If your position is not found, open **Settings**, click **Recalibrate** next to **Minimap**, and place the rectangle over your minimap.

## Limits

- Custom games on Windows only. Players in Korea should not use it: Riot restricts apps that use the League client there.
- A nearby enemy is heard only while your minimap shows an icon where they are: one hidden by fog of war or a brush can still be heard if a visible enemy stands right next to them, or for a few seconds after they disappear (about 1 s, 4 s against an ally's icon). The minimap shows what your whole team sees.
- When icons overlap, an enemy you can see may go silent by mistake, mostly when they stand almost exactly under an ally's icon for more than about 4 s.
- The position comes from reading the minimap, so it can be wrong for a while when several icons overlap.
- Voice is peer to peer: the players in your room can see your IP address.

## Run from source

With the .NET 8 SDK, on Windows for the app (the server runs anywhere):

```bash
dotnet run --project LoLProximityChat.Server
dotnet run --project LoLProximityChat.App
```

This Debug build uses the local server, `http://localhost:5128`. Run the tests with `dotnet test LoLProximityChat.Tests`.

## Server

### Server environment variables

| Variable | Default | Purpose |
|---|---|---|
| `PORT` | `5128` | HTTP port, bound on `0.0.0.0` |
| `ADMIN_USERNAME`, `ADMIN_PASSWORD` | — | Sign-in of the dashboard at `/admin`; without both, `/admin` answers 404 |
| `DATA_DIR` | `/data` in the image | Game history (`riftvoice.db`, SQLite, kept 30 days) and admin session keys |
| `APP_VERSION` | set by CI | Shown on the dashboard (`sha-<commit>`) |
| `TURN_SECRET` | — | Secret shared with coturn (`static-auth-secret`); without it coturn does not start and the voice gets STUN only |
| `TURN_HOST` | the box's public IP | Public name or IP of the relay; empty: the server finds the box's public IPv4 itself (asked to Cloudflare, `1.1.1.1/cdn-cgi/trace`, every hour) |
| `TURN_URLS` | — | Overrides `TURN_HOST`: comma-separated TURN addresses given to players, e.g. `turn:host:3478?transport=udp,turn:host:3478?transport=tcp` |
| `TURN_METRICS_URL` | — | coturn's Prometheus metrics, for the relay card of `/admin` (set by docker-compose) |

Run the server locally (`dotnet run` in `LoLProximityChat.Server`), or with the image `ghcr.io/thomas-bsn/riftvoice-server:latest` that CI publishes on every push to `main` (`docker-compose.yml`, port 8080, a volume on `/data`).

### TURN relay (strict NATs)

Players talk peer to peer; when a strict NAT (often 4G/5G) blocks that, their audio goes through a coturn relay on the box. The server gives each player in a room temporary TURN credentials, valid one day (coturn `use-auth-secret`, the scheme of LoLProxChat's `server/src/turn.ts`).

On Forgeyard, `docker-compose.yml` already has a `coturn` service next to the server:

1. Set the project variable `TURN_SECRET` (e.g. `openssl rand -hex 32`). `TURN_HOST` is optional: without it the server finds the box's public IP itself (if set, a name behind Cloudflare's proxy won't work: TURN is not HTTP).
2. On the router, forward to the box: **3478 UDP and TCP**, and **49160-49200 UDP** (relayed audio).
3. Redeploy. coturn runs on the host network and announces the box's public IP by itself.

Without `TURN_SECRET`, coturn prints `TURN_SECRET unset: no relay, STUN only` and stays stopped (it would otherwise be an open relay); the server still runs, with STUN only. The relay refuses to reach private and link-local addresses (LAN, carrier-grade NAT, IPv6 `fc00::/7` and `fe80::/10`). TURN credentials go only to a player whose room has someone else in it; room codes are not secret, so anyone with the app can use the relay.

The dashboard does not show relayed traffic: it goes through coturn, not the server.

### Admin dashboard

`https://<server>/admin`, after signing in with `ADMIN_USERNAME` / `ADMIN_PASSWORD`:

- **Live**: server health (connections, messages per second, protocol, version, uptime), CPU and memory of the server and the machine (amber at 70 %, red at 90 %), the rooms newest first with their players by team, and a search by Riot ID or champion.
- **A room** opens in its own window: both teams (champion, alive or dead) and its live log, with joins, deaths and every volume computed. The log shows distances, so it never leaves `/admin`.
- **History**: the games of the last 30 days, with a search.

Lists show 5, 10, 25 or 50 per page. Player coordinates are never shown.

### Client server URL

The Release build always connects to `https://riftvoice.thomas-forge.dev`. The Debug build defaults to `http://localhost:5128` and lets you change the server in its settings.

Settings are stored in `%APPDATA%\LoLProximityChat\config.json` (`ServerUrl`, `MicDeviceId`, `VoiceMode`, `PushToTalkKey`, minimap calibration). The first launch screen creates it.

## Testing without League

**Test mode** (Debug build only). When no game is running, click **Try it without League** in the main window. The client joins room `TEST` and sends a fixed position at the map center (7400, 7400) every second. Your player name is your Riot ID if the League client is open, else your Windows user name. Click **■ Stop test** to leave the room.

**FakePlayer.** A console client that joins a room and moves around:

```bash
cd LoLProximityChat.FakePlayer
dotnet run -- --name "Bot#TEST"
```

| Option | Default |
|---|---|
| `--server <url>` | `http://localhost:5128` |
| `--room <id>` | `TEST` |
| `--name <LoL name>` | `FakePlayer#TEST` |
| `--champion <Data Dragon key>` | `Garen` |
| `--team ORDER\|CHAOS` | `CHAOS` |

It starts at (7227, 7400), next to the test-mode position. Keys: `R` / `E` move 500 units closer to / farther from the test-mode position, `M` back to the center, `F` far away (out of range), `D` dead / alive, `Q` quit. Volumes received from the server are printed. Outside room `TEST` it follows the fog of war rule but sends no enemy icons: it hears only its own team (`--team`).

It has no voice: it shows the volumes the server computes. Both sides must use the same `--server` and room. Volume stays at 100 % up to 900 units, then fades to 0 at 1350 units (a champion's sight range).

## Credits

Rift Voice is built on the work of [LoLProxChat](https://github.com/danthi123/LoLProxChat) by [danthi123](https://github.com/danthi123), licensed under AGPL-3.0:

- **The idea**: proximity voice chat for League of Legends custom games, driven by the minimap.
- **The champion classifier**: `champion_classifier.onnx` and `champion_labels.json` (in `LoLProximityChat.App/Core/Models/`) come from its [`models/`](https://github.com/danthi123/LoLProxChat/tree/main/models) folder.
- **Methods**: where Rift Voice ports one of its solutions, the source file says so (file and version).

## Riot Games

Rift Voice isn't endorsed by Riot Games and doesn't reflect the views or opinions of Riot Games or anyone officially involved in producing or managing Riot Games properties. Riot Games, and all associated properties are trademarks or registered trademarks of Riot Games, Inc.

What the app does and doesn't do, against Riot's third-party rules: [docs/compliance.md](docs/compliance.md).

## License

[AGPL-3.0](LICENSE), the license of LoLProxChat, whose model Rift Voice ships. You may use, copy and modify Rift Voice; if you distribute it or run a modified server for others, you must publish your source under the same license.
