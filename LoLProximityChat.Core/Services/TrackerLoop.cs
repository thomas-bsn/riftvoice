namespace LoLProximityChat.Core.Services
{
    // Runs the minimap tracker off the UI thread at ~4.5 Hz, independent of the 1 Hz Live API poll.
    // One tick at a time: the next one starts only once the enemy icons and the position have been sent.
    public sealed class TrackerLoop
    {
        public const int DefaultIntervalMs = 220;
        private const int MaxBackoffMs = 2000;

        private readonly Func<((float x, float y)? Position, List<(float x, float y)>? Enemies)> _tick;
        private readonly Func<float, float, Task> _onPosition;
        private readonly Func<List<(float x, float y)>, Task> _onEnemies;
        private readonly int _intervalMs;
        private CancellationTokenSource? _cts;
        private Task _run = Task.CompletedTask;

        // tick: our position (null = unknown) and the enemy icons on the minimap (null = not captured, nothing to send)
        public TrackerLoop(Func<((float x, float y)? Position, List<(float x, float y)>? Enemies)> tick, Func<float, float, Task> onPosition,
                           Func<List<(float x, float y)>, Task> onEnemies, int intervalMs = DefaultIntervalMs)
        {
            _tick = tick;
            _onPosition = onPosition;
            _onEnemies = onEnemies;
            _intervalMs = intervalMs;
        }

        public void Start()
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _run = Task.Run(() => RunAsync(ct));
        }

        // Returns once no tick is running, so the tracker can be reset safely
        public async Task StopAsync()
        {
            var cts = _cts;
            if (cts == null) return;
            _cts = null;
            cts.Cancel();
            await _run;
            cts.Dispose();
        }

        private async Task RunAsync(CancellationToken ct)
        {
            int failures = 0;
            bool enemiesFailed = false;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var (position, enemies) = _tick();
                    // before the position, on which the server computes the volumes; a failure must not hold it back
                    if (enemies != null)
                        try { await _onEnemies(enemies); enemiesFailed = false; }
                        catch (Exception e)
                        {
                            if (!enemiesFailed) Console.WriteLine($"[Tracker] enemy icons not sent: {e.Message}");
                            enemiesFailed = true;
                        }
                    if (position is { } p) await _onPosition(p.x, p.y);
                    failures = 0;
                }
                catch (Exception e)
                {
                    // back off so a missing window or a dead server does not spin the CPU or flood the log
                    if (failures++ == 0) Console.WriteLine($"[Tracker] tick failed: {e.Message}");
                }

                var delay = Math.Min(_intervalMs << Math.Min(failures, 4), Math.Max(_intervalMs, MaxBackoffMs));
                try { await Task.Delay(delay, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
