using LoLProximityChat.Core.Services;

namespace LoLProximityChat.Tests;

public class TrackerLoopTests
{
    [Fact]
    public async Task Sends_each_position_and_never_runs_two_ticks_at_once()
    {
        int running = 0, maxRunning = 0, sent = 0;
        var tenSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = new TrackerLoop(
            () =>
            {
                maxRunning = Math.Max(maxRunning, Interlocked.Increment(ref running));
                Thread.Sleep(2);
                Interlocked.Decrement(ref running);
                return new TrackerPass((100f, 200f), null);
            },
            async (x, y) =>
            {
                Assert.Equal((100f, 200f), (x, y));
                await Task.Delay(2); // a slow server send must not let the next tick start
                if (++sent == 10) tenSent.TrySetResult();
            },
            _ => Task.CompletedTask,
            intervalMs: 1);

        loop.Start();
        loop.Start(); // already running: no second loop
        await tenSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await loop.StopAsync();

        Assert.Equal(1, maxRunning);
    }

    [Fact]
    public async Task Keeps_tracking_after_a_failed_tick()
    {
        int ticks = 0;
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = new TrackerLoop(
            () => ++ticks <= 3 ? throw new InvalidOperationException("window gone") : new TrackerPass((1f, 1f), null),
            (_, _) => { recovered.TrySetResult(); return Task.CompletedTask; },
            _ => Task.CompletedTask,
            intervalMs: 1);

        loop.Start();
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await loop.StopAsync();
    }

    [Fact]
    public async Task No_tick_runs_once_stopped()
    {
        int ticks = 0;
        var loop = new TrackerLoop(() => { Interlocked.Increment(ref ticks); return new TrackerPass(null, null); }, (_, _) => Task.CompletedTask, _ => Task.CompletedTask, intervalMs: 1);

        loop.Start();
        await Task.Delay(20);
        await loop.StopAsync();
        var after = ticks;
        await Task.Delay(20);

        Assert.True(after > 0);
        Assert.Equal(after, ticks);
    }

    // Runs the loop over these ticks and returns what went out, in order
    private static async Task<List<string>> Run(TrackerPass[] ticks, Func<Task>? sendEnemies = null)
    {
        var sent = new List<string>();
        int i = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = new TrackerLoop(
            () => { if (i < ticks.Length) return ticks[i++]; done.TrySetResult(); return new(null, null); },
            (x, y) => { sent.Add($"position {x},{y}"); return Task.CompletedTask; },
            icons => { sent.Add($"enemies {icons.Count}"); return sendEnemies?.Invoke() ?? Task.CompletedTask; },
            intervalMs: 1);
        loop.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await loop.StopAsync();
        return sent;
    }

    // Our icon lost or dead: no position (#71)
    [Fact]
    public async Task Enemy_icons_go_out_without_a_position_even_when_there_are_none()
        => Assert.Equal(["enemies 1", "enemies 0"], await Run([new(null, [(1f, 2f)]), new(null, [])]));

    [Fact]
    public async Task No_enemy_list_goes_out_when_the_minimap_was_not_captured()
        => Assert.Equal(["position 1,2"], await Run([new((1f, 2f), null)]));

    // The list first: the server computes the volumes when the position arrives
    [Fact]
    public async Task A_failed_enemy_list_does_not_hold_back_our_position()
        => Assert.Equal(["enemies 0", "position 1,2", "enemies 0", "position 3,4"],
            await Run([new((1f, 2f), []), new((3f, 4f), [])], () => throw new IOException("connection lost")));

    [Fact]
    public async Task A_list_whose_send_never_ends_does_not_hold_back_our_position()
        => Assert.Equal(["enemies 0", "position 1,2", "enemies 0", "position 3,4"],
            await Run([new((1f, 2f), []), new((3f, 4f), [])], () => new TaskCompletionSource().Task));
}
