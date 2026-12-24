namespace LoLProximityChat.Server.Services
{
    // What /admin sees of a player: never its coordinates, only whether it sent one
    public record PlayerView(string Riot, string Champion, int Skin, string Team, bool Dead, bool Positioned, DateTimeOffset Joined);
    public record RoomView(string Code, bool Test, DateTimeOffset Started, List<PlayerView> Players);
    // Reason: "left" (the last player left the game), "lost" (its connection dropped), "restart" (server stopping)
    public record ClosedRoom(string Code, DateTimeOffset Started, DateTimeOffset Ended, string Reason, List<PlayerView> Players);
    public record LogLine(long Id, DateTimeOffset Time, string Kind, string Text);

    public class RoomService
    {
        public const string TestRoom = "TEST"; // the test mode's shared room (LoLProximityChat.Core TestMode.Room)
        public const int LogCapacity = 500; // per queue: events, and volume lines

        // Game units, the same frame as UpdatePosition
        public record MapPoint(float X, float Y);

        private class Player
        {
            public required string ConnectionId;
            public required DateTimeOffset Joined;
            public (float x, float y)? Position; // null tant que le client n'en a pas envoyé
            public DateTimeOffset PositionAt;
            public List<MapPoint> EnemyIcons = new(); // what its minimap shows, without saying who is who
            public DateTimeOffset EnemyIconsAt; // default: never received
            public readonly Dictionary<string, DateTimeOffset> LastSeen = new(); // player → time of the last list with an icon where they are
            public bool Dead; // a dead player is heard only by the dead
            public string Champion = ""; // Data Dragon key, e.g. "Zed"
            public int Skin;
            public string Team = ""; // "ORDER" | "CHAOS"
        }

        private class Room
        {
            public required DateTimeOffset Started;
            public readonly Dictionary<string, Player> Players = new();
            public readonly Dictionary<string, Player> Seen = new(); // everyone who played in it, for the history
            // two queues: a full room writes ~90 volume lines a second, they must not push out joins and deaths
            public readonly Queue<LogLine> Events = new();
            public readonly Queue<LogLine> Volumes = new();
            public readonly Dictionary<(string, string), DateTimeOffset> LastVolumeLog = new();
        }

        // gameId → room ; playerName → joueur : un même pseudo dans deux rooms = deux joueurs distincts
        private readonly Dictionary<string, Room> _rooms = new();
        private readonly Dictionary<string, (string gameId, string playerName)> _connections = new();
        private readonly object _lock = new();
        private readonly TimeProvider _time;
        private long _nextLogId;

        // Raised outside the lock when a room's last player leaves
        public event Action<ClosedRoom>? RoomClosed;

        public RoomService(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

        public void AddPlayer(string connectionId, string playerName, string gameId)
        {
            ClosedRoom? closed;
            lock (_lock)
            {
                closed = RemovePlayerLocked(connectionId, "left").closed;
                var now = _time.GetUtcNow();
                if (!_rooms.TryGetValue(gameId, out var room))
                    _rooms[gameId] = room = new Room { Started = now };
                // même pseudo dans la même room : reconnexion arrivée avant le OnDisconnected de l'ancienne connexion
                if (room.Players.TryGetValue(playerName, out var previous))
                    _connections.Remove(previous.ConnectionId);
                var player = new Player { ConnectionId = connectionId, Joined = now };
                if (room.Seen.TryGetValue(playerName, out var seen)) // a reconnection keeps its champion
                    (player.Champion, player.Skin, player.Team) = (seen.Champion, seen.Skin, seen.Team);
                room.Players[playerName] = room.Seen[playerName] = player;
                _connections[connectionId] = (gameId, playerName);
                AppendLocked(room, "JOIN", previous is null ? $"{playerName} joined" : $"{playerName} reconnected");
            }
            if (closed != null) RoomClosed?.Invoke(closed);
        }

        // retourne le joueur retiré, ou null si cette connexion n'en possédait aucun
        public (string gameId, string playerName)? RemovePlayer(string connectionId, string reason = "left")
        {
            (string, string)? key;
            ClosedRoom? closed;
            lock (_lock) (key, closed) = RemovePlayerLocked(connectionId, reason);
            if (closed != null) RoomClosed?.Invoke(closed);
            return key;
        }

        private ((string gameId, string playerName)? key, ClosedRoom? closed) RemovePlayerLocked(string connectionId, string reason)
        {
            if (!_connections.Remove(connectionId, out var key)) return (null, null);
            var room = _rooms[key.gameId];
            room.Players.Remove(key.playerName);
            AppendLocked(room, "LEAVE", reason == "lost" ? $"{key.playerName}: connection lost" : $"{key.playerName} left");
            if (room.Players.Count > 0) return (key, null);
            _rooms.Remove(key.gameId); // its log goes with it
            return (key, Close(key.gameId, room, reason));
        }

        private ClosedRoom Close(string code, Room room, string reason) =>
            new(code, room.Started, _time.GetUtcNow(), reason, room.Seen.Select(p => View(p.Key, p.Value)).ToList());

        // Server stopping: every room ends now
        public void CloseAll(string reason)
        {
            List<ClosedRoom> closed;
            lock (_lock)
            {
                closed = _rooms.Select(r => Close(r.Key, r.Value, reason)).ToList();
                _rooms.Clear();
                _connections.Clear();
            }
            foreach (var room in closed) RoomClosed?.Invoke(room);
        }

        public List<string> GetPlayerNames(string gameId)
        {
            lock (_lock)
            {
                if (!_rooms.TryGetValue(gameId, out var room)) return new();
                return room.Players.Keys.ToList();
            }
        }

        // In a room with at least one other player: someone to talk to
        public bool HasPeers(string connectionId)
        {
            lock (_lock) return _connections.TryGetValue(connectionId, out var key) && _rooms[key.gameId].Players.Count >= 2;
        }

        // Signaling: the caller's Riot ID and the connection of toPlayer, only when both are in the same room
        public (string from, string toConnectionId)? FindPeer(string connectionId, string toPlayer)
        {
            lock (_lock)
            {
                if (!_connections.TryGetValue(connectionId, out var key) || key.playerName == toPlayer) return null;
                if (!_rooms[key.gameId].Players.TryGetValue(toPlayer, out var peer)) return null;
                return (key.playerName, peer.ConnectionId);
            }
        }

        // retourne la room du joueur de cette connexion, ou null s'il n'a pas rejoint
        public string? UpdatePosition(string connectionId, float x, float y)
        {
            lock (_lock)
            {
                if (!_connections.TryGetValue(connectionId, out var key)) return null;
                var player = _rooms[key.gameId].Players[key.playerName];
                (player.Position, player.PositionAt) = ((x, y), _time.GetUtcNow());
                return key.gameId;
            }
        }

        // The enemy icons on this player's minimap; an empty list says it sees nobody. Returns the room to recompute when no
        // recent position of theirs does it (tracker lost, dead): a vanished enemy would be cut late. Otherwise null
        public string? UpdateVisibleEnemies(string connectionId, List<MapPoint>? icons)
        {
            // untrusted input: 5 enemies and some false detections fit in 10
            icons = (icons ?? new()).Take(MaxIcons).Where(i => i is not null && float.IsFinite(i.X) && float.IsFinite(i.Y)).ToList();
            lock (_lock)
            {
                if (!_connections.TryGetValue(connectionId, out var key)) return null;
                var player = _rooms[key.gameId].Players[key.playerName];
                var now = _time.GetUtcNow();
                (player.EnemyIcons, player.EnemyIconsAt) = (icons, now);
                return player.Position.HasValue && now - player.PositionAt <= VisibleGrace ? null : key.gameId;
            }
        }

        // retourne la room du joueur de cette connexion, ou null s'il n'a pas rejoint
        public string? SetDead(string connectionId, bool dead)
        {
            lock (_lock)
            {
                if (!_connections.TryGetValue(connectionId, out var key)) return null;
                var room = _rooms[key.gameId];
                var player = room.Players[key.playerName];
                if (player.Dead != dead)
                    AppendLocked(room, "DEAD", dead ? $"{key.playerName} died: heard by the dead only" : $"{key.playerName} respawned");
                player.Dead = dead;
                return key.gameId;
            }
        }

        // retourne la room du joueur de cette connexion, ou null s'il n'a pas rejoint
        public string? SetChampion(string connectionId, string champion, int skin, string team)
        {
            lock (_lock)
            {
                if (!_connections.TryGetValue(connectionId, out var key)) return null;
                var player = _rooms[key.gameId].Players[key.playerName];
                (player.Champion, player.Skin, player.Team) = (champion, skin, team);
                return key.gameId;
            }
        }

        public Dictionary<string, (string connectionId, Dictionary<string, float> volumes)> ComputeVolumes(string gameId) =>
            ComputeVolumes(gameId, out _);

        // listeners: every player of the room → who hears it (volume > 0 for them), its voice goes to them only (#63).
        // A player without a fresh position, or alone in range, gets nobody.
        public Dictionary<string, (string connectionId, Dictionary<string, float> volumes)> ComputeVolumes(string gameId,
            out Dictionary<string, (string connectionId, List<string> listeners)> listeners)
        {
            Dictionary<string, (string connectionId, (float x, float y) pos)> positioned;
            Dictionary<(string listener, string speaker), string?> muted;
            List<string> unpositioned;
            Dictionary<string, string> everyone;
            listeners = new();

            lock (_lock)
            {
                if (!_rooms.TryGetValue(gameId, out var room)) return new();
                // un joueur sans position reçue, ou dont la position est périmée, n'est pas auditeur, et les autres l'entendent à 0
                var now      = _time.GetUtcNow();
                var fresh    = room.Players.Where(p => p.Value.Position.HasValue && p.Value.PositionAt >= now - StalePosition).ToList();
                positioned   = fresh.ToDictionary(p => p.Key, p => (p.Value.ConnectionId, p.Value.Position!.Value));
                RecordSightings(fresh);
                muted        = (from l in fresh from s in fresh where l.Key != s.Key
                                select (pair: (l.Key, s.Key), reason: MuteReason(gameId, l.Value, s.Key, s.Value, now)))
                               .ToDictionary(m => m.pair, m => m.reason);
                unpositioned = room.Players.Keys.Where(k => !positioned.ContainsKey(k)).ToList();
                everyone     = room.Players.ToDictionary(p => p.Key, p => p.Value.ConnectionId);
            }

            var result = new Dictionary<string, (string connectionId, Dictionary<string, float> volumes)>();
            var computed = new List<(string listener, string speaker, float distance, float volume, string? muteReason)>();

            foreach (var listener in positioned)
            {
                var volumes = new Dictionary<string, float>();
                foreach (var speaker in positioned)
                {
                    if (speaker.Key == listener.Key) continue;
                    var muteReason = muted[(listener.Key, speaker.Key)];
                    var distance = Distance(listener.Value.pos, speaker.Value.pos);
                    volumes[speaker.Key] = muteReason != null ? 0f : CalculateVolume(distance);
                    computed.Add((listener.Key, speaker.Key, distance, volumes[speaker.Key], muteReason));
                }
                foreach (var speaker in unpositioned)
                    volumes[speaker] = 0f;

                result[listener.Key] = (listener.Value.connectionId, volumes);
            }

            foreach (var (speaker, connectionId) in everyone)
                listeners[speaker] = (connectionId, result.Where(l => l.Value.volumes.GetValueOrDefault(speaker) > 0).Select(l => l.Key).ToList());

            LogVolumes(gameId, computed);
            return result;
        }

        // Which players each one's last list shows, dated from that list: an old list must not count as a new sighting.
        // The rule comes from LoLProxChat's Camera mode (src/services/camera-hearing.ts, commit f78993a): an enemy is heard
        // only while its icon is drawn on the listener's minimap. There the app decides, here the server (#69).
        private static void RecordSightings(List<KeyValuePair<string, Player>> players)
        {
            foreach (var (_, listener) in players)
                foreach (var (name, speaker) in players)
                    if (listener.EnemyIcons.Any(i => Distance((i.X, i.Y), speaker.Position!.Value) <= VisibleRadius))
                        listener.LastSeen[name] = listener.EnemyIconsAt;
        }

        // Why the listener can't hear the speaker at any distance, shown in /admin's log. null: the distance decides
        private static string? MuteReason(string gameId, Player listener, string speakerName, Player speaker, DateTimeOffset now)
        {
            if (speaker.Dead && !listener.Dead) return "speaker dead";
            var allies = listener.Team != "" && listener.Team == speaker.Team; // unknown team: treated as an enemy
            if (allies || speaker.Dead || gameId == TestRoom) return null;
            if (listener.Dead) return "listener dead"; // the living enemies around a dead player are not on its screen
            if (now - listener.EnemyIconsAt > VisibleGrace) return "no recent enemy icons from the listener";
            return listener.LastSeen.TryGetValue(speakerName, out var seen) && now - seen <= VisibleGrace ? null : "not on the listener's minimap";
        }

        // Admin only: distances are a radar, they never go to the clients
        private void LogVolumes(string gameId, List<(string listener, string speaker, float distance, float volume, string? muteReason)> computed)
        {
            if (computed.Count == 0) return;
            lock (_lock)
            {
                if (!_rooms.TryGetValue(gameId, out var room)) return;
                var now = _time.GetUtcNow();
                foreach (var (listener, speaker, distance, volume, muteReason) in computed)
                {
                    // at most one line per pair and per second: positions arrive ~4 times a second
                    if (room.LastVolumeLog.TryGetValue((listener, speaker), out var last) && now - last < TimeSpan.FromSeconds(1)) continue;
                    room.LastVolumeLog[(listener, speaker)] = now;
                    AppendLocked(room, "VOLUME", $"{listener} hears {speaker}: {distance:F0} units → " +
                        (muteReason != null ? $"0 % ({muteReason})" : $"{MathF.Round(volume * 100):F0} %"));
                }
            }
        }

        private void AppendLocked(Room room, string kind, string text)
        {
            var queue = kind == "VOLUME" ? room.Volumes : room.Events;
            queue.Enqueue(new LogLine(++_nextLogId, _time.GetUtcNow(), kind, text));
            while (queue.Count > LogCapacity) queue.Dequeue();
        }

        // Copies taken under the lock: callers never touch the live dictionaries
        public List<RoomView> Snapshot()
        {
            lock (_lock)
                return _rooms.Select(r => ViewLocked(r.Key, r.Value)).OrderByDescending(r => r.Started).ToList();
        }

        public RoomView? GetRoom(string code)
        {
            lock (_lock) return _rooms.TryGetValue(code, out var room) ? ViewLocked(code, room) : null;
        }

        // null when the room is gone
        public List<LogLine>? GetLog(string code, long after)
        {
            lock (_lock) return _rooms.TryGetValue(code, out var room)
                ? room.Events.Concat(room.Volumes).Where(l => l.Id > after).OrderBy(l => l.Id).ToList() : null;
        }

        private static RoomView ViewLocked(string code, Room room) =>
            new(code, code == TestRoom, room.Started, room.Players.Select(p => View(p.Key, p.Value)).ToList());

        private static PlayerView View(string name, Player p) =>
            new(name, p.Champion, p.Skin, p.Team, p.Dead, p.Position.HasValue, p.Joined);

        private static float Distance((float x, float y) a, (float x, float y) b) =>
            MathF.Sqrt(MathF.Pow(a.x - b.x, 2) + MathF.Pow(a.y - b.y, 2));

        // Adapted from LoLProxChat, server/src/volumes.ts STALE_POSITION_MS (commit 3d6c76b): a tracker that lost its
        // icon stops sending, and an old position would keep its player audible where they no longer are (#54).
        public static readonly TimeSpan StalePosition = TimeSpan.FromSeconds(5);

        // How far an enemy icon may be from the position that enemy sends and still be them: about half a minimap icon.
        // shortcut: a guess, not measured, tune it once captures of real games exist (#72)
        public const float VisibleRadius = 640f;
        public const int MaxIcons = 10;

        // An enemy stays heard this long after the last list that showed its icon, so that one missed image does not chop
        // the voice. No newer list (the app sends ~4 a second) ends it too: the app no longer sees the minimap.
        public static readonly TimeSpan VisibleGrace = TimeSpan.FromSeconds(1);

        // Adapted from LoLProxChat, server/src/volumes.ts (commit 3d6c76b, 2026-10-17): 100 % up to a ranged trade in
        // lane, then a quadratic fade to silence at a champion's sight range, the same for allies and enemies.
        public const float FullVolumeRange = 900f, MaxRange = 1350f;

        public static float CalculateVolume(float distance)
        {
            if (distance <= FullVolumeRange) return 1f;
            if (distance >= MaxRange) return 0f;
            var t = (distance - FullVolumeRange) / (MaxRange - FullVolumeRange);
            return 1f - t * t;
        }
    }
}
