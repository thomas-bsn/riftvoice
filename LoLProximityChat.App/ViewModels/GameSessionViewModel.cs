using System.Collections.ObjectModel;
using Avalonia.Threading;
using LoLProximityChat.App.Localization;
using LoLProximityChat.Core.Audio;
using LoLProximityChat.Core.Models;
using LoLProximityChat.Core.Services;
using LoLProximityChat.Core.Voice;

namespace LoLProximityChat.App.ViewModels
{
    // Glue between the LoL Live API, the minimap tracker, the server and the room's voice.
    public class GameSessionViewModel : IAsyncDisposable
    {
        private readonly SignalRClient _signalR;
        private readonly AppConfig _config = AppConfig.Load();
        private readonly MinimapTracker _tracker;
        private readonly TrackerLoop _trackerLoop;
        private readonly VoiceSession _voice; // the room's voice: peers, volumes from the server (#45)
        private readonly WindowsAudio _audio; // mic + speakers, the app's: the room's voice plugs in while in a room

        private string _currentGameId = "";
        private int _skinsGen; // bumped when a game ends: a late skin download from it is dropped
        private bool _joinedAtLoading;  // room joined on the loading screen, before League's live API answers
        private (string Id, string LocalName)? _lobbyRoom; // the custom lobby's room, joined once the game starts
        private bool _modelLoaded;
        private string _localPlayerName = "";
        public string LocalPlayerName => _localPlayerName;
        public string CurrentGameId => _currentGameId;
        // In game, but the League client doesn't say it's a custom game: no room (#64)
        public bool NotCustomGame { get; private set; }
        private bool _isConnected = false;

        // Other players in the room (test mode shows them as cards). UI thread only.
        public ObservableCollection<string> RoomPlayers { get; } = [];

        // Read by the screen rules and the status lines
        public bool ConnectionChecked { get; private set; }
        public bool ServerConnected { get; private set; }
        public string? ServerError => _signalR.LastError;
        public bool UpdateRequired => _signalR.UpdateRequired;

        // Riot IDs of the asked lobby players that have Rift Voice open, by the server (presence)
        public IReadOnlyList<string> OnlineRiotIds { get; private set; } = [];
        private string? _sentPresence; // the server forgets it on reconnect: null = send again
        private DateTime _lastPresencePoll;
        private bool _pollingPresence;

        // Called every second by the main window: says who we are, and asks which lobby players have Rift Voice (every 3 s)
        public async Task UpdatePresenceAsync(string? myRiotId, IReadOnlyList<string> lobbyMembers)
        {
            if (_pollingPresence || !ServerConnected || DateTime.UtcNow - _lastPresencePoll < TimeSpan.FromSeconds(3)) return;
            _pollingPresence = true;
            _lastPresencePoll = DateTime.UtcNow;
            try
            {
                if (myRiotId != null && myRiotId != _sentPresence && await _signalR.SetRiotIdAsync(myRiotId))
                    _sentPresence = myRiotId;
                OnlineRiotIds = lobbyMembers.Count == 0 ? [] : await _signalR.WhoHasRiftVoiceAsync(lobbyMembers) ?? [];
            }
            finally { _pollingPresence = false; }
        }

        // Green ring: us while our mic sends, the others while we hear them (#47)
        public bool IsTalking(string riotId) =>
            riotId == _localPlayerName ? _audio.Settings.Talk.State == MicState.Talking : _voice.IsTalking(riotId);

        // Someone started or stopped talking, us included. UI thread.
        public event Action? TalkingChanged;

        // Diagnostic: last seen states
        private (float x, float y)? _lastPos;
        private CaptureRecorder? _recorder; // Settings > Record the minimap: the game's minimap frames, for fixtures (#50)

        public GameSessionViewModel(SignalRClient signalR, WindowsAudio audio)
        {
            _signalR = signalR;
            _audio = audio;

            _tracker = new MinimapTracker(
                _config.MinimapX,
                _config.MinimapY,
                _config.MinimapSize
            );
            _trackerLoop = new TrackerLoop(_tracker.Tick, SendPositionAsync, SendEnemiesAsync);

            _voice = new VoiceSession(_signalR); // applies VolumesUpdated to each incoming voice
            _voice.TalkingChanged += (_, _) => Dispatcher.UIThread.Post(() => TalkingChanged?.Invoke());
            _audio.Settings.Talk.StateChanged += _ => Dispatcher.UIThread.Post(() => TalkingChanged?.Invoke());

            _signalR.OnPlayerJoined += playerName => Dispatcher.UIThread.Post(() => AddRoomPlayer(playerName));

            _signalR.OnExistingPlayers += players => Dispatcher.UIThread.Post(() =>
            {
                foreach (var name in players)
                    AddRoomPlayer(name);
            });

            _signalR.OnPlayerLeft += playerName => Dispatcher.UIThread.Post(() => RoomPlayers.Remove(playerName));

            _signalR.OnConnectionChanged += connected => ServerConnected = connected;

            _signalR.OnReconnected += () => RejoinAsync().LogErrors("Rejoin");
        }

        private bool? _sentDead; // the server forgets it on (re)join: null = send again
        private string? _sentChampion; // same

        private async Task RejoinAsync()
        {
            _sentDead = null;
            _sentChampion = null;
            _sentPresence = null;
            if (_currentGameId != "" && _localPlayerName != "")
            {
                StartVoice(_localPlayerName); // fresh calls to everyone the server lists again
                await _signalR.JoinGameAsync(_currentGameId, _localPlayerName);
            }
        }

        // Before every JoinGame: the server answers it with ExistingPlayers, which start the calls.
        // The mic reaches the room through TalkGate (push-to-talk / voice activity / mute).
        private void StartVoice(string localName)
        {
            _voice.Join(localName);
            _audio.Session = _voice;
        }

        private void StopVoice()
        {
            _audio.Session = null;
            _voice.Leave();
        }

        // Tracker loop thread
        private async Task SendPositionAsync(float x, float y)
        {
            _lastPos = (x, y);
            if (_currentGameId != "")
                await _signalR.UpdatePositionAsync(x, y);
        }

        // Tracker loop thread
        private async Task SendEnemiesAsync(List<(float x, float y)> icons)
        {
            var (at, recorder, sent) = (DateTime.UtcNow, _recorder, false);
            try { sent = _currentGameId != "" && await _signalR.UpdateVisibleEnemiesAsync(icons); }
            finally { recorder?.OnEnemies(at, icons, sent); }
        }

        private void AddRoomPlayer(string name)
        {
            if (name != _localPlayerName && !RoomPlayers.Contains(name))
                RoomPlayers.Add(name);
        }

        public Task StartAsync() => EnsureConnectedAsync();

        private async Task EnsureConnectedAsync()
        {
            if (_isConnected) return;
            _isConnected = true;
            await _signalR.ConnectAsync();
            await Task.Delay(500);
            ConnectionChecked = true;
        }

        private CancellationTokenSource? _testCts;
        private Task _testRun = Task.CompletedTask;
        public bool IsTestMode => _testCts != null;

        // myRiotId: the League client's, if open (then the others see our summoner icon); else the Windows user name
        public async Task StartTestModeAsync(string? myRiotId)
        {
            if (_testCts != null || (_currentGameId != "" && !_joinedAtLoading)) return;
            await EnsureConnectedAsync();
            if (_testCts != null || (_currentGameId != "" && !_joinedAtLoading)) return; // a real game may have been joined meanwhile

            _joinedAtLoading = false;
            _localPlayerName = myRiotId ?? Environment.UserName;
            _currentGameId = TestMode.Room;
            _testCts = new CancellationTokenSource();
            StartVoice(_localPlayerName);
            _testRun = TestMode.RunAsync(_signalR, _localPlayerName, _testCts.Token);
        }

        public async Task StopTestModeAsync()
        {
            var cts = _testCts;
            if (cts == null) return;
            _testCts = null;
            cts.Cancel();
            await _testRun;
            cts.Dispose();
            await OnGameEndedAsync(); // hang up and leave the TEST room
        }

        // isCustomGame: the League client's gameflow says so (unreachable = false)
        public async Task OnStateAsync(GameState state, bool isCustomGame)
        {
            await EnsureConnectedAsync();

            // Usually joined on the loading screen already: then nothing to join
            var gameId = GameRoom.TryGetGameId(state.Players, state.LocalPlayerName);
            NotCustomGame = GameRoom.RefusedNotCustom(gameId, _currentGameId, isCustomGame);
            if (NotCustomGame) gameId = null; // customs only: never a room from the live API alone (Riot policy)
            if (gameId != null && gameId != _currentGameId)
                await JoinRoomAsync(gameId, state.LocalPlayerName);
            if (gameId != null) _joinedAtLoading = false;

            _tracker.Dead = state.LocalPlayer?.IsDead ?? false;
            if (_currentGameId != "" && state.LocalPlayer is { } me && me.IsDead != _sentDead)
            {
                _sentDead = me.IsDead;
                await _signalR.SetDeadAsync(me.IsDead);
            }

            // joined on the loading screen, before the live API knew the champion: send it now
            if (_currentGameId != "" && state.LocalPlayer is { } local)
            {
                var champion = local.RawChampionName[(local.RawChampionName.LastIndexOf('_') + 1)..]; // Data Dragon key
                var sent = $"{champion}/{local.SkinId}/{local.Team}";
                // marked sent only once it went out: while reconnecting, the next poll tries again
                if (sent != _sentChampion && await _signalR.SetChampionAsync(champion, local.SkinId, local.Team))
                    _sentChampion = sent;
            }

            _recorder?.OnState(state);
            if (gameId != null && !_modelLoaded)
            {
                _modelLoaded = true;
                // taken before any await: the game id alone can't tell a rematch in the same lobby apart, this can
                var gen = _skinsGen;

                // League's window and settings are only known once the game runs
                var config = AppConfig.Load();
                var (x, y, size) = config.MinimapRegion();
                _tracker.SetRegion(x, y, size);
                StopRecording();
                if (config.RecordCaptures)
                    try { _recorder = new CaptureRecorder(_tracker, gameId, state); }
                    catch (Exception e) { Console.WriteLine($"[Capture] not started: {e.Message}"); }

                // off the UI thread: the first load takes a while (the loop is stopped, nothing else uses the tracker)
                await Task.Run(() => _tracker.LoadModel(
                    System.IO.Path.Combine(AppContext.BaseDirectory, "Core", "Models", "champion_classifier.onnx"),
                    System.IO.Path.Combine(AppContext.BaseDirectory, "Core", "Models", "champion_labels.json"),
                    state.LocalPlayer?.ChampionName ?? "",
                    state.LocalPlayer?.RawChampionName ?? ""
                ));
                _trackerLoop.Start();

                // skin matching (#39): downloads the team's minimap icons; until then (or without them) the model alone
                if (state.LocalPlayer != null)
                    Task.Run(async () =>
                    {
                        var skins = await SkinIcons.LoadTeamAsync(state.Players);
                        if (Volatile.Read(ref _skinsGen) == gen) _tracker.Skins = skins;
                    }).LogErrors("Skin icons");
            }
        }

        // Called every LCU poll until League's live API answers. null = no custom lobby.
        // Rift Voice is active in game only: the lobby's room is joined when the game process starts
        // (loading screen) and left when it closes; the live API then gives the same room.
        public async Task OnLobbyAsync(LobbyState? lobby)
        {
            if (IsTestMode || (_currentGameId != "" && !_joinedAtLoading)) return;

            var gameRunning = LeagueGameRunning();
            if (lobby != null && GameRoom.FromLobby(lobby.Members) is { } id)
                _lobbyRoom = (id, lobby.LocalName);
            else if (!gameRunning)
                _lobbyRoom = null; // the lobby itself is gone while the game runs: keep its room until then

            if (!gameRunning)
            {
                if (_joinedAtLoading) await OnGameEndedAsync(); // closed before the live API answered
                return;
            }
            if (_lobbyRoom is { } room && room.Id != _currentGameId)
            {
                await EnsureConnectedAsync();
                await JoinRoomAsync(room.Id, room.LocalName);
                _joinedAtLoading = true;
            }
        }

        private static bool LeagueGameRunning()
        {
            var processes = System.Diagnostics.Process.GetProcessesByName("League of Legends");
            foreach (var p in processes) p.Dispose();
            return processes.Length > 0;
        }

        private async Task JoinRoomAsync(string gameId, string localName)
        {
            _localPlayerName = localName;
            _currentGameId = gameId;
            _sentDead = null;
            _sentChampion = null;
            Console.WriteLine($"[JOIN] room {gameId}");
            Dispatcher.UIThread.Post(RoomPlayers.Clear); // the server sends ExistingPlayers for the new room
            StartVoice(localName);
            await _signalR.JoinGameAsync(_currentGameId, _localPlayerName);
        }

        public string DiagnosticText
        {
            get
            {
                var sb = new System.Text.StringBuilder();
                string Connected(bool on) => Loc.T(on ? "ConnectedLower" : "Disconnected");
                sb.AppendLine(Loc.T("DiagServer", Connected(ServerConnected), _currentGameId == "" ? "—" : _currentGameId));
                if (!ServerConnected && _signalR.LastError is { } err)
                    sb.AppendLine(Loc.T("DiagError", err));
                sb.AppendLine(Loc.T("DiagTracker", Loc.T(_tracker.State == TrackingState.Locked ? "TrackerLocked" : "TrackerScanning"),
                    _lastPos is { } p ? $"{p.x:F0}, {p.y:F0}" : "—"));
                sb.AppendLine("  " + _tracker.Debug);
                if (_recorder != null) sb.AppendLine("  captures: " + _recorder.Folder);
                var heard = _voice.ConnectedPeers.ToList();
                sb.AppendLine(Loc.T("DiagRiftVoice", heard.Count == 0 ? "—" : string.Join(", ", heard)));
                return sb.ToString().TrimEnd();
            }
        }

        // "Try again": reconnects the server, then rejoins the game on the next tick
        public async Task ReconnectAsync()
        {
            await StopTestModeAsync(); // otherwise the test loop keeps sending positions to TEST
            StopVoice();
            _isConnected = false;
            _currentGameId = "";
            _joinedAtLoading = false;
            _modelLoaded = false;
            _localPlayerName = "";
            await _trackerLoop.StopAsync();
            StopRecording();
            Interlocked.Increment(ref _skinsGen);
            _tracker.Skins = null;
            _tracker.Reset();
            await EnsureConnectedAsync();
        }

        // Zips the game's captures off the UI thread (tracker loop stopped first)
        private void StopRecording()
        {
            var recorder = _recorder;
            _recorder = null;
            if (recorder != null) Task.Run(recorder.Finish).LogErrors("Capture zip");
        }

        public async Task OnGameEndedAsync()
        {
            await _trackerLoop.StopAsync(); // no position sent after leaving
            StopRecording();
            StopVoice();

            if (_currentGameId != "")
                await _signalR.LeaveGameAsync();

            _currentGameId = "";
            _localPlayerName = "";
            _joinedAtLoading = false;
            _modelLoaded = false;
            NotCustomGame = false;
            _sentPresence = null; // JoinGame made the room name our presence: say our Riot ID again
            Interlocked.Increment(ref _skinsGen);
            _tracker.Skins = null;
            _tracker.Reset();
            Dispatcher.UIThread.Post(RoomPlayers.Clear);
        }

        public async ValueTask DisposeAsync()
        {
            await _trackerLoop.StopAsync();
            try { _recorder?.Finish(); } catch (Exception e) { Console.WriteLine($"[Capture] zip failed: {e.Message}"); } // closing mid-game: zip before exiting
            _recorder = null;
            StopVoice();
            _tracker.Dispose();
            await _signalR.DisposeAsync();
        }
    }
}
