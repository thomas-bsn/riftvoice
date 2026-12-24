# Compliance with Riot's third-party rules

Modeled on LoLProxChat's [`docs/compliance.md`](https://github.com/danthi123/LoLProxChat/blob/main/docs/compliance.md) (commit `6dd3951`, 2026-12-15), the reference project Rift Voice is built on. Every claim below describes Rift Voice's own code, with the file it lives in; where Rift Voice falls short, it is said under [Known gaps](#known-gaps).

Rift Voice isn't endorsed by Riot Games and doesn't reflect the views or opinions of Riot Games or anyone officially involved in producing or managing Riot Games properties. Riot Games, and all associated properties are trademarks or registered trademarks of Riot Games, Inc. The app shows this notice at the bottom of its Settings panel.

## What it does

**League Client (LCU) API**, on `https://127.0.0.1:<port>` (`LoLProximityChat.Core/Services/LobbyPoller.cs`, `LcuLobby.cs`):

- `GET /lol-summoner/v1/current-summoner`: your Riot ID and summoner icon.
- `GET /lol-lobby/v2/lobby`: the custom lobby's members (ignored unless `gameConfig.isCustom` is true).
- `GET /lol-summoner/v2/summoners/puuid/{puuid}`: a lobby member's Riot ID, when the lobby does not give it.
- `GET /lol-gameflow/v1/session`: whether the game is a custom game; no room is joined otherwise.

The port and password come from `LeagueClientUx.exe`'s command line (`--app-port`, `--remoting-auth-token`, read through WMI `Win32_Process`), or from the client's `lockfile`, the way every LCU tool finds them. Read-only: the app never sends a `POST`, `PUT`, `PATCH` or `DELETE` to the client.

**Live Client Data API**, on `https://127.0.0.1:2999` (`LoLProximityChat.Core/Services/LiveApiPoller.cs`), once a second while the game runs:

- `GET /liveclientdata/activeplayer`: who you are.
- `GET /liveclientdata/playerlist`: the ten players, their champion, team, skin and whether they are dead.
- `GET /liveclientdata/gamestats`: game time.

**Game settings file**: `Config/PersistedSettings.json` in League's install folder, read once per game for the minimap's size and side (`MinimapLayout.cs`). Read-only.

**Minimap capture** (`LoLProximityChat.Core/Services/MinimapTracker.cs`), about 4.5 times a second (`TrackerLoop.cs`):

- Finds League's window with `Process.GetProcessesByName("League of Legends").MainWindowHandle`, else `FindWindow` on its title, and reads its rectangle with `GetWindowRect`.
- Copies the window's image with `PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT)`, the Win32 call screenshot tools use, then keeps only the minimap square and drops the rest. When the window is not found it falls back to `Graphics.CopyFromScreen` (a `BitBlt` of the screen) on the minimap square only.
- Finds your champion's icon in that image with color blobs and LoLProxChat's ONNX champion classifier, on your PC.
- Finds the enemy champion icons the minimap is drawing at that moment by their red ring (`MinimapDetector.FindEnemies`), without working out who is who. The game draws an enemy only while your team sees them. An enemy icon under an ally's counts for as long as a sliver of its ring still shows; one that vanishes completely right against an ally's is taken to be under it and kept for 3 s at most.
- Only map positions in game units leave the machine: your own, and those of the enemy icons. No picture does.

**Optional minimap recording** (`Core/Services/CaptureRecorder.cs`), off by default, *Settings > Record the minimap for debugging*: during each game, saves the minimap squares above (about one a second, at most 500 MB) with what the tracker made of them, every list of enemy icon positions with its time and whether it was sent, and the Live Client Data state, zipped at game end in `%LocalAppData%\RiftVoice\captures`. At most 2 GB of zips are kept, the oldest go. These files stay on your PC: nothing is uploaded. Players send them by hand to help debug the tracker.

No video frame of the game's render path is hooked: the capture asks Windows for the window's pixels, like OBS or the Snipping Tool.

**Global keys** (`LoLProximityChat.Core/Audio/GlobalInput.cs`, ported from LoLProxChat's `global_keys.rs`): user-mode `WH_KEYBOARD_LL` and `WH_MOUSE_LL` hooks so push-to-talk, mute and deafen work while League has focus, the same mechanism Discord and OBS use. The hooks run in Rift Voice's own process, only observe, and pass every key and click on (`CallNextHookEx`). Rift Voice sends **no synthetic input** at all (no `SendInput`, unlike LoLProxChat's Caps Lock fix).

**Calibration overlay** (`Views/CalibrationOverlay.axaml`): an optional window of Rift Voice's own, drawn over the screen to let you frame the minimap by hand. It paints outside League's process.

**Public Riot and community assets**: champion splash art and data from Data Dragon (`ddragon.leagueoflegends.com`) and summoner icons from Community Dragon, for the player cards.

## What it does not do

- No reading of League's memory, no process injection, no DLL loading, no DirectX hooking.
- No network packet interception, modification or replay. The only traffic is the app's own (LCU, Live Client Data, its server, its voice).
- No automation and no game input: the app takes no in-game action and sends no keystroke or click, to League or anything else.
- No decision aids: no timers, no builds, no enemy information on screen. The app shows the players of your game and who is talking.
- No Riot Web API key, no use of Riot's servers beyond the public Data Dragon files.
- No advertising, no payment: free and open source (AGPL-3.0).

## What the server receives and keeps

The server (`LoLProximityChat.Server`, SignalR hub `Hubs/ProximityHub.cs`) receives:

- Your **Riot ID**, as soon as the League client is open (`SetRiotId`), so the players of a custom lobby can see who has Rift Voice open (`WhoHasRiftVoice`, at most 50 names per question). Kept in memory while you are connected.
- The **room code**: the first 8 hex digits of a SHA-256 of the human players' Riot IDs (`Core/Services/GameRoom.cs`), so everyone in the same game lands in the same room without typing anything.
- Your **position** on the map, your **dead/alive** state, and your **champion, skin and team**.
- The **positions of the enemy icons your minimap shows** (`UpdateVisibleEnemies`, about 4.5 times a second during a game, at most 10 kept, no names, also while you are dead). The server uses them only to decide which enemies you may hear: they are never sent to another player, shown on the dashboard or written to disk.
- **WebRTC signaling** (offers, answers, ICE candidates, 16 KB at most each) to relay to another player of your room.

It keeps:

- In memory, per room: the players, their last position (unused after 5 s), the last list of enemy icons each one sent (unused after 1 s), and the last 500 events and 500 computed volume lines (with distances) for the admin dashboard. Distances never go to the clients. Gone when the room closes.
- On disk, in the `/data` volume (`Services/HistoryStore.cs`, SQLite `riftvoice.db`): a summary of each game, **kept 30 days**: room code, start and end time, why it ended, and for each player their Riot ID, champion and team. No position, no voice, no log.
- The admin dashboard's session keys (`/data/keys`).
- The server's log: joins and leaves, by Riot ID and room.

The server never receives any voice. It sees no audio at all, unless the TURN relay is used (below), which forwards encrypted packets it cannot read.

## The proximity audio

The server computes a volume for every pair of players in a room from their positions (`Services/RoomService.cs`, `CalculateVolume`, adapted from LoLProxChat's `server/src/volumes.ts` at commit `3d6c76b`):

- **100 % up to 900 game units**, about the distance two ranged champions hold a lane at;
- then a quadratic fade to **silence at 1350 units**, about a champion's sight range;
- the same for allies and enemies.

**Fog of war** (#69, protocol 6; `RoomService.MuteReason`): on top of the distance, you hear an enemy only while your own minimap shows an enemy icon within 640 units (about one icon's radius) of the position that enemy's app sends. The voice is cut 1 s after the last list that showed an icon there, so that one missed image does not chop it. When the server has no list from you, or none for more than 1 s, you hear no enemy at all. A player whose team is not known yet counts as an enemy. A hidden enemy's app is told you do not hear it, so it sends you nothing. The rule does not apply to the test room `TEST`.

A player whose position is more than 5 s old (`StalePosition`), or who has none, is heard by nobody and hears nobody. The tracker itself stops sending 2 s after it last saw your icon (`MinimapTracker.LostAfter`): a lost tracker makes you silent rather than leaving you audible where you no longer are.

**While dead**: the living never hear the dead. A dead player does not hear living enemies. They hear their allies and the other dead players near their last position, for as long as the server still has a fresh position for them (5 s after the tracker last saw the icon).

The volume does not say where a player is, only that they are within 1350 units (and, for an enemy, on your minimap). The cards on the app's screen show who you hear talking (`VoiceSession.cs`), so you do learn *which* player it is.

## Voice: peer to peer, with a TURN relay

Voice goes from player to player (WebRTC through SIPSorcery, Opus codec, `Core/Voice/`), encrypted end to end by WebRTC (DTLS-SRTP). Each app opens one connection to every other player of its room and applies the server's volume to what it receives. It sends its own voice only to the players the server says hear it (`ListenersUpdated`, a volume above 0 for them; `VoiceRoom.SendOpus`), and to nobody before the first list, after leaving the room, while its position is stale, or once the last list is more than 2 s old (`VoiceRoom.ListenersExpiry`; lists normally come about 4 times a second, and the server only sends one when a player of the room sends a position, or an enemy icon list while their own position is lost): a modified client out of range, or alive while the speaker is dead, receives nothing to turn up.

When two players cannot reach each other directly (strict NAT), the voice goes through a **TURN relay** (coturn, next to the server). The app gets short-lived TURN credentials from the server only while it is in a room with someone else (`GetIceServers`, `Services/TurnCredentials.cs`). The relay forwards encrypted packets; it cannot hear them.

## Known gaps

Measured against Riot's League policy, which rules out using "information not present in the game client" for an edge, and any "game-session-specific information that would be previously unknown to the player" ([League developer docs](https://developer.riotgames.com/docs/lol)):

- ~~**Fog of war is not respected.**~~ Fixed (#69, protocol 6): an enemy in a brush, behind a wall or in the fog is no longer heard, see [The proximity audio](#the-proximity-audio). What remains:
  - The minimap shows what your *team* sees, not only you: an enemy that only a teammate sees can be heard within 1350 units.
  - The icons are matched by position, not by name: a hidden enemy within 640 units of a visible one can be heard.
  - An enemy can be heard for about 1 s after their icon vanishes, and about 4 s (3 s in the app, 1 s on the server) when it vanishes right against an ally's icon, because the app cannot tell "under that icon" from "stepped into a brush there".
  - The app reads a picture: something red and icon-shaped can be taken for an enemy icon.
  - The opposite error is possible too, a visible enemy who goes silent, when icons overlap: an enemy almost exactly under an ally's icon (centres less than about 2 pixels apart, 110 units on a 273-pixel minimap) for more than about 4 s, or whose last sliver of ring touches a red turret marker; or when that enemy's own app misplaces them. These figures come from synthetic images, not yet from real games.
  - The list comes from the listener's app: a modified client can send false icons (see "Positions come from the client" below).
- ~~**While dead**, living enemies near your last position were heard.~~ Fixed (#69): a dead player hears no living enemy. What remains: your death is read from the Live Client Data API once a second, so an enemy your minimap shows can be heard for about 1 s more; and you still hear allies and dead players near where you died, for a few seconds.
- ~~**Every voice reaches every app in the room.**~~ Fixed (#63, protocol 5): the server tells each speaker's app who hears it, and out-of-range players receive nothing. Within range, the volume is still applied by the listener's app, so a modified client can play a voice it does receive at full volume.
- **Positions come from the client.** The server computes who hears whom from the positions and enemy icons the apps send, and trusts them. A modified client can send a false position, and false enemy icons, to be within range of someone and receive their voice. The server checks nothing against the game, which it cannot see.
- **The volume is a side channel.** The server sends each listener a continuous volume per player, enemies included: a modified client learns that an enemy its minimap shows is within 1350 units, and between 900 and 1350 units it can work out the distance from the value. LoLProxChat documents the same channel in its `threat-model.md`.
- **So is the list of who hears you.** `ListenersUpdated` gives your app the names of the players your voice goes to. The official app only uses it to send the voice, but a modified client learns from an enemy's name in it that this enemy is within 1350 units and that their team sees you (or did about 1 s ago, up to 4 s near an ally's icon), which the game does not tell you. It cannot be hidden while voice is peer to peer: your app has to know whom to send to.
- **Not limited to custom games.** *Fixed (#64).* The room was joined from the Live Client Data API alone, for any game in which other players ran the app. Now `GameSessionViewModel.OnStateAsync` joins only if the League client's `GET /lol-gameflow/v1/session` says `gameData.isCustomGame` is true (`LcuLobby.IsCustomGame`); client unreachable or answer unreadable = no room. The test mode (Debug builds, room `TEST`) does not go through the Live API.

These two fixes go further than the reference: LoLProxChat (commit `f78993a`, 2026-12-15) sends its voice to every peer of the room (`src/services/peer-connection.ts`, `addLocalStream` adds the mic track to each connection, and the listener's side applies the volume), and only checks the gameflow phase (`src-tauri/src/lcu.rs`, `fetch_gameflow_phase` on `/lol-gameflow/v1/gameflow-phase`), not whether the game is a custom game.
- ~~**`Process.MainModule`** was used to find League's install folder.~~ Fixed: `ProcessPath.cs` asks Windows for the exe's path (`QueryFullProcessImageName`, with only `PROCESS_QUERY_LIMITED_INFORMATION`), and reads nothing in the process. When refused, the app falls back to the folder the client reported.
- **Korea.** Riot has restricted LCU-using apps in Korea ([LCU API policy](https://www.riotgames.com/en/DevRel/changes-to-the-lcu-api-policy)). The app does not check the region: players in Korea should not run it.
- **Unsupported endpoints.** Riot lists the LCU and Live Client Data APIs as officially unsupported: Riot can change them at any time, which would break the app.

This is not legal advice, and none of it guarantees anything against action by Riot. It describes what the code does and the published rules.

## Registration on developer.riotgames.com

Riot asks third-party products to be registered and approved. LoLProxChat is registered (App ID 809090), approved on 2026-06-01 and resubmitted on 2026-11-27 after new features. Rift Voice is a separate product and needs its own registration.

1. Sign in at https://developer.riotgames.com with a Riot account, then **Register Product**, type *Personal* or *Production* as Riot offers.
2. Paste the description below.
3. Write the App ID here: **App ID: 929322** (status: production application sent on 2026-12-24, waiting for Riot). Product URL: https://thomas-bsn.github.io/riftvoice/, served by GitHub Pages from `docs/` on `main`; keep `docs/riot.txt`, Riot's verification code.
4. **Every new feature or change that affects what the app reads, sends or lets players hear must be added to the description and resubmitted**: Riot's [General Policies](https://developer.riotgames.com/policies/general) say "any new features or changes to a product must be audited". Update this page in the same change.
5. Mention the Korea restriction (above) if the portal asks about regions.

Description to paste:

> Rift Voice is a free, open-source (AGPL-3.0) proximity voice chat for League of Legends custom games, for Windows: players hear each other louder the closer their champions are on the map. Source: https://github.com/thomas-bsn/riftvoice. It is built on LoLProxChat (App ID 809090) and uses its champion classifier.
>
> How it works: the app reads the League Client API (GET /lol-summoner/v1/current-summoner, /lol-lobby/v2/lobby, /lol-summoner/v2/summoners/puuid/{puuid}, /lol-gameflow/v1/session) for your Riot ID, the custom lobby's players and whether the game is a custom game, and the Live Client Data API (GET /liveclientdata/activeplayer, /playerlist, /gamestats) for the players of the game. It finds your champion on the minimap by capturing the minimap region of the game window with the standard Win32 PrintWindow call (screen BitBlt as fallback) and an on-device image classifier. On the same image it finds the enemy champion icons the minimap is currently showing, by their red ring, without identifying them. Your map position, the map positions of those visible enemy icons, your Riot ID, champion, skin, team and dead/alive state are sent to the Rift Voice server, which computes a volume per pair of players: full up to 900 units, fading to silence at 1350 units (about sight range), the same for allies and enemies. An enemy is heard only while the listener's own minimap shows an enemy icon at that enemy's position, so an enemy hidden by fog of war or a brush is not heard, within the limits below; the enemy icon positions are used for this check only, are never sent to other players and are not stored. The dead are not heard by the living, and do not hear living enemies. Voice goes peer to peer between players over WebRTC (encrypted), through a TURN relay when needed. The server keeps a 30-day summary of each game (Riot IDs, champions, teams, times), no positions and no audio. Push-to-talk uses a low-level keyboard/mouse hook that only observes keys and passes them all on.
>
> It does not read game memory, inject into or hook the game, intercept network traffic, automate anything or send any input to the game, and shows no timers or enemy information. It is free with no ads.
>
> Known limits, stated plainly: the minimap shows what the whole team sees, so an enemy seen only by a teammate can be heard when near; a hidden enemy within 640 units of a visible one can be heard; an enemy can be heard for about 1 second after their icon disappears, or about 4 seconds when it disappears against an ally's icon; an app has to know which players to send its voice to, so a modified app could learn that a nearby enemy's team sees its player; a dead player hears allies and dead players near where they died for a few seconds; the server trusts what the apps send, so a modified app could send false positions; the app joins a room only in custom games, but does not block itself in Korea. We will change any of these if Riot asks, and update this description with every new feature.

## References

- [LoLProxChat `docs/compliance.md`](https://github.com/danthi123/LoLProxChat/blob/main/docs/compliance.md), the model for this page
- [League of Legends third-party applications policy](https://support.riotgames.com/en-us/riot/events/third-party-applications)
- [League developer docs: game policy](https://developer.riotgames.com/docs/lol)
- [Riot Developer Portal: General Policies](https://developer.riotgames.com/policies/general)
- [Changes to the LCU API policy](https://www.riotgames.com/en/DevRel/changes-to-the-lcu-api-policy)
- [Vanguard FAQ for third-party applications](https://www.riotgames.com/en/DevRel/vanguard-faq)
