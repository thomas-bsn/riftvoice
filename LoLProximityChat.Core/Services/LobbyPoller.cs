using System.Diagnostics;
using System.Net.Http.Headers;

namespace LoLProximityChat.Core.Services
{
    // Members = Riot IDs ("GameName#TAG") of the humans in the custom lobby, local player included.
    // IconIds: their summoner icon by Riot ID, for those the lobby gives one.
    public record LobbyState(string LocalName, List<string> Members, Dictionary<string, int> IconIds);

    // The player logged in the League client
    public record Summoner(string RiotId, int? IconId);

    // Reads the custom lobby from the League client API (LCU), so the room is joined before the game loads.
    public class LobbyPoller : IDisposable
    {
        private const int    PollIntervalMs  = 2000;
        private const string DefaultLockfile = @"C:\Riot Games\League of Legends\lockfile";

        // The LCU serves a self-signed Riot certificate on 127.0.0.1
        private static readonly HttpClient _http = new(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        private readonly Dictionary<string, string> _riotIdByPuuid = new();
        private CancellationTokenSource? _cts;

        // null = no custom lobby (client closed, not in a lobby, queue lobby, names not resolved yet)
        public event Action<LobbyState?>? OnLobbyChanged;

        // null while the League client is closed or has not answered. Read from any thread.
        public Summoner? LocalSummoner { get; private set; }

        // The game the client runs (or lobby) is a custom game, by /lol-gameflow/v1/session. false when unknown.
        public bool IsCustomGame { get; private set; }

        // Why the last poll found a room or not, for Diagnostics (technical, not translated)
        public string Status { get; private set; } = "—";

        public void Start()
        {
            _cts = new CancellationTokenSource();
            _ = PollLoopAsync(_cts.Token);
        }

        public void Stop() => _cts?.Cancel();

        private async Task PollLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                LobbyState? lobby = null;
                try { lobby = await FetchLobbyAsync(); }
                catch (Exception ex)
                {
                    LocalSummoner = null;
                    IsCustomGame = false;
                    Status = $"LCU error: {ex.GetBaseException().Message}"; // client closed or restarting
                }
                OnLobbyChanged?.Invoke(lobby);

                await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false);
            }
        }

        private async Task<LobbyState?> FetchLobbyAsync()
        {
            int port; string password;
            if (FindClient() is { } client)
            {
                (port, password) = (client.Port, client.Token);
                if (client.InstallDirectory != "") MinimapLayout.InstallDirectory = client.InstallDirectory;
            }
            else
            {
                var lockfile = LockfilePath();
                LocalSummoner = null;
                IsCustomGame = false;
                if (!File.Exists(lockfile)) { Status = $"League client not found (no LeagueClientUx process, no {lockfile})"; return null; }
                if (LcuLobby.ParseLockfile(ReadShared(lockfile)) is not var (p, pw)) { Status = "unreadable lockfile"; return null; }
                (port, password) = (p, pw);
            }

            var baseUrl = $"https://127.0.0.1:{port}";
            var auth = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"riot:{password}")));

            async Task<string?> Get(string path)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + path);
                req.Headers.Authorization = auth;
                using var res = await _http.SendAsync(req);
                return res.IsSuccessStatusCode ? await res.Content.ReadAsStringAsync() : null; // 404 = no lobby
            }

            // asked first, lobby or not: the presence and the test mode use it
            var me = await Get("/lol-summoner/v1/current-summoner");
            var local = me is null ? "" : LcuLobby.RiotIdOf(me);
            LocalSummoner = local == "" ? null : new Summoner(local, LcuLobby.ProfileIconOf(me!));
            IsCustomGame = await Get("/lol-gameflow/v1/session") is { } session && LcuLobby.IsCustomGame(session);

            if (await Get("/lol-lobby/v2/lobby") is not { } lobbyJson) { Status = "no lobby"; return null; }
            if (LcuLobby.ParseMembers(lobbyJson) is not { } members) { Status = "not a custom lobby"; return null; }

            var names = new List<string>();
            var icons = new Dictionary<string, int>();
            foreach (var m in members)
            {
                var name = m.RiotId;
                // shortcut: lookup used only if lobby members lack gameName/tagLine, unverified on a real client
                if (name == "" && m.Puuid != "" && !_riotIdByPuuid.TryGetValue(m.Puuid, out name!))
                {
                    name = await Get($"/lol-summoner/v2/summoners/puuid/{m.Puuid}") is { } s ? LcuLobby.RiotIdOf(s) : "";
                    if (name != "") _riotIdByPuuid[m.Puuid] = name;
                }
                if (string.IsNullOrEmpty(name)) { Status = $"no Riot ID for lobby member {m.Puuid}"; return null; } // an unknown name would give a different room than in game
                names.Add(name);
                if (m.IconId is { } icon) icons[name] = icon;
            }

            if (local == "") { Status = "no Riot ID for the current summoner"; return null; }
            Status = $"custom, {names.Count} player(s): {string.Join(", ", names)}";
            return new LobbyState(local, names, icons);
        }

        // .NET's Process can't read another process's command line: WMI can (null if League runs elevated and we don't)
        private static LeagueClientInfo? FindClient()
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT CommandLine FROM Win32_Process WHERE Name = 'LeagueClientUx.exe'");
                foreach (var process in searcher.Get())
                    using (process)
                        if (process["CommandLine"] is string commandLine && LcuLobby.ParseCommandLine(commandLine) is { } client)
                            return client;
            }
            catch (System.Management.ManagementException) { }
            return null;
        }

        // The lockfile sits next to LeagueClient.exe
        private static string LockfilePath()
        {
            var path = DefaultLockfile;
            foreach (var p in Process.GetProcessesByName("LeagueClient"))
            {
                try { if (ProcessPath.Of(p) is { } exe) path = Path.Combine(Path.GetDirectoryName(exe)!, "lockfile"); }
                catch { /* the client just closed: keep the default install path */ }
                finally { p.Dispose(); }
            }
            return path;
        }

        // The client keeps the lockfile open, hence FileShare.ReadWrite
        private static string ReadShared(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        public void Dispose() => Stop();
    }
}
