using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Text.Json;
using LoLProximityChat.Core.Models;

namespace LoLProximityChat.Core.Services
{
    // Settings > Record the minimap (on by default in Debug builds): saves the minimap frames the tracker captures during a game, with what it made of them and
    // what the live API said, to build test fixtures and measure the tracker and the classifier (#50, #39, #52).
    // Folder %LocalAppData%\RiftVoice\captures\<room>_<start>\, zipped next to it at game end (layout: CaptureBundle).
    public sealed class CaptureRecorder
    {
        public static readonly TimeSpan Every = TimeSpan.FromSeconds(1); // and at every tracker state change
        public const long MaxBytes = 500L * 1024 * 1024;                 // per game: saving stops past it
        public const long MaxFolderBytes = 2048L * 1024 * 1024;          // all games: the oldest zips go past it
        public static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RiftVoice", "captures");

        private readonly MinimapTracker _tracker;
        private readonly CaptureBudget _budget = new(Every, MaxBytes);
        private readonly StreamWriter _samples, _enemies, _log;
        private readonly object _lock = new(); // the tracker thread saves, the UI thread updates the state and finishes
        private GameState _state;
        private DateTime _stateAt = DateTime.UtcNow;
        private TrackingState? _lastState;
        private bool _closed, _failed, _fullLogged;

        public string Folder { get; }

        public CaptureRecorder(MinimapTracker tracker, string room, GameState state)
        {
            _tracker = tracker;
            _state = state;
            Folder = Path.Combine(Root, CaptureBundle.FolderName(room, DateTime.Now));
            Directory.CreateDirectory(Path.Combine(Folder, "minimap"));
            _samples = new StreamWriter(Path.Combine(Folder, "samples.jsonl")) { AutoFlush = true };
            _enemies = new StreamWriter(Path.Combine(Folder, "enemies.jsonl")) { AutoFlush = true };
            _log = new StreamWriter(Path.Combine(Folder, "lolproxchat.log")) { AutoFlush = true };
            File.WriteAllText(Path.Combine(Folder, "roster.json"), JsonSerializer.Serialize(state.Players));
            Log($"Room {room}, region {tracker.Region}, a frame every {Every.TotalSeconds} s, at most {MaxBytes >> 20} MB");
            foreach (var line in CaptureBundle.RosterLog(state.Players)) Log(line);
            Console.WriteLine($"[Capture] saving this game to {Folder}");
            tracker.FrameCaptured = OnFrame;
        }

        // Every live API poll (1 Hz)
        public void OnState(GameState state)
        {
            lock (_lock) (_state, _stateAt) = (state, DateTime.UtcNow);
        }

        // Tracker thread. Never throws: a failed save must not stop the tracking.
        private void OnFrame(Bitmap bmp, (float x, float y)? pos)
        {
            lock (_lock)
            {
                if (_closed || _failed) return;
                try
                {
                    var now = DateTime.UtcNow;
                    var state = _tracker.State;
                    var changed = state != _lastState;
                    _lastState = state;
                    if (!_budget.Due(now, changed))
                    {
                        if (_budget.Full && !_fullLogged) { _fullLogged = true; Log($"{MaxBytes >> 20} MB reached, no more frames"); }
                        return;
                    }

                    var gameTime = GameTimeAt(now);
                    var file = $"minimap/{CaptureBundle.ElapsedTag(gameTime)}_{(changed ? state.ToString().ToLowerInvariant() : "periodic")}.png";
                    var path = Path.Combine(Folder, file);
                    bmp.Save(path, ImageFormat.Png);

                    var me = _state.LocalPlayer;
                    var region = _tracker.Region;
                    var line = CaptureBundle.SampleLine(new CaptureSample(
                        file, now, Math.Round(gameTime, 1), region.X, region.Y, region.Size,
                        state.ToString(), _tracker.LastPixel is { } px ? [px.x, px.y] : null, pos is { } p ? [p.x, p.y] : null,
                        _tracker.Scores, _tracker.Debug,
                        me?.ChampionName ?? "", me?.RawChampionName ?? "", me?.SkinId ?? 0, me?.Team ?? "", me?.IsDead ?? false));
                    _samples.WriteLine(line);
                    _budget.Add(new FileInfo(path).Length + line.Length);
                }
                catch (Exception e) { Fail(e); }
            }
        }

        // Every tracker pass that read the minimap, once its list was sent or not. Never throws either.
        public void OnEnemies(DateTime utc, IReadOnlyList<(float x, float y)> icons, bool sent)
        {
            lock (_lock)
            {
                if (_closed || _failed || _budget.Full) return;
                try
                {
                    var line = CaptureBundle.EnemiesLine(utc, Math.Round(GameTimeAt(utc), 1), sent, icons);
                    _enemies.WriteLine(line);
                    _budget.Add(line.Length);
                }
                catch (Exception e) { Fail(e); }
            }
        }

        // The live API is polled once a second: the game moved on since
        private double GameTimeAt(DateTime utc) => _state.GameTime + (utc - _stateAt).TotalSeconds;

        private void Fail(Exception e)
        {
            _failed = true; // likely the disk: stop rather than fail every tick
            Console.WriteLine($"[Capture] stopped: {e.Message}");
            try { Log($"stopped: {e}"); } catch { }
        }

        private void Log(string line) => _log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}");

        // Game end, tracker loop stopped: zips the folder next to it and deletes it. Returns the zip's path.
        public string Finish()
        {
            lock (_lock)
            {
                if (_closed) return Folder + ".zip";
                _closed = true;
                if (_tracker.FrameCaptured == OnFrame) _tracker.FrameCaptured = null;
                Log($"Game over, {_budget.Bytes >> 20} MB saved");
                _samples.Dispose();
                _enemies.Dispose();
                _log.Dispose();
            }
            var zip = Folder + ".zip";
            ZipFile.CreateFromDirectory(Folder, zip, CompressionLevel.Fastest, includeBaseDirectory: false);
            Directory.Delete(Folder, recursive: true);
            try { CaptureBundle.CapFolder(Root, MaxFolderBytes, recording: Folder); } catch (Exception e) { Console.WriteLine($"[Capture] cleanup failed: {e.Message}"); }
            Console.WriteLine($"[Capture] game saved as {zip}");
            return zip;
        }
    }
}
