using System.Diagnostics;
using LoLProximityChat.Core.Services;
using LoLProximityChat.Core.Voice;
using LoLProximityChat.Server.Hubs;
using LoLProximityChat.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace LoLProximityChat.Tests;

// Real WebRTC (SIPSorcery) and Opus (Concentus) between two sessions on this machine, signaled by the real hub (#45)
public class VoiceSessionTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private readonly List<IAsyncDisposable> _owned = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<SignalRClient, float> _x = new();

    // Like the app's tracker: the position goes again ~4x/s, else the listener lists stop and expire (VoiceRoom.ListenersExpiry)
    private async Task Move(SignalRClient signalR, float x)
    {
        bool first;
        lock (_x) { first = !_x.ContainsKey(signalR); _x[signalR] = x; }
        await signalR.UpdatePositionAsync(x, 0);
        if (first) _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(250);
                float at;
                lock (_x) at = _x[signalR];
                try { await signalR.UpdatePositionAsync(at, 0); } catch { }
            }
        });
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<RoomService>();
        builder.Services.AddSingleton<ServerStats>();
        builder.Services.AddSingleton<PresenceService>();
        _app = builder.Build();
        _app.MapHub<ProximityHub>("/proximity");
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        _stop.Cancel();
        foreach (var o in _owned) await o.DisposeAsync();
        await _app.DisposeAsync();
    }

    private async Task<(SignalRClient signalR, VoiceSession voice)> Join(string name, float x,
        Func<SignalRClient, Func<Task<IReadOnlyList<IceServer>>>>? ice = null)
    {
        var signalR = new SignalRClient(_app.Urls.First());
        var voice = new VoiceSession(signalR, ice?.Invoke(signalR) ?? (() => Task.FromResult<IReadOnlyList<IceServer>>([]))); // host candidates only
        _owned.Add(voice);
        _owned.Add(signalR);
        await signalR.ConnectAsync();
        voice.Join(name);
        await signalR.JoinGameAsync("ROOM", name);
        await signalR.SetChampionAsync("Zed", 0, "ORDER"); // allies: no fog of war between them
        await Move(signalR, x);
        return (signalR, voice);
    }

    // Alice's mic sends a 440 Hz tone at the given amplitude while Bob's speakers play, 20 ms at a time, until `done`
    // (given the loudest sample of each 20 ms Bob hears) is true, or for `during`. Waits on a condition, not a fixed window:
    // in the full suite under load the call takes seconds to set up and the server's updates come late.
    // Stopwatch, not DateTime: the wall clock jumps by seconds under WSL.
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30); // past VoiceRoom.ConnectTimeout: one redial included
    private static async Task<bool> Play(VoiceSession alice, VoiceSession bob, float amplitude, Func<float, bool> done, TimeSpan? during = null)
    {
        var mic = new float[960];
        var output = new float[960];
        var t = 0;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < (during ?? Patience))
        {
            for (var i = 0; i < mic.Length; i++, t++) mic[i] = amplitude * MathF.Sin(2 * MathF.PI * 440 * t / 48000);
            alice.SendMic(mic);
            bob.ReadMix(output);
            if (done(output.Max(Math.Abs))) return true;
            await Task.Delay(20);
        }
        return false;
    }

    private static Task Play(VoiceSession alice, VoiceSession bob, float amplitude, TimeSpan during) =>
        Play(alice, bob, amplitude, _ => false, during);

    private static Task<bool> Hears(VoiceSession alice, VoiceSession bob) => Play(alice, bob, 0.5f, peak => peak > 0.2f);

    // Alice speaks and Bob hears nothing of her for 1 s in a row
    private static Task<bool> Silent(VoiceSession alice, VoiceSession bob)
    {
        var quiet = Stopwatch.StartNew();
        return Play(alice, bob, 0.5f, peak =>
        {
            if (peak >= 0.01f) quiet.Restart();
            return quiet.Elapsed >= TimeSpan.FromSeconds(1);
        });
    }

    [Fact]
    public async Task Two_players_of_a_room_hear_each_other_at_the_volume_the_server_gives()
    {
        var (aliceSignalR, alice) = await Join("Alice", 0);
        var (bobSignalR, bob) = await Join("Bob", 0); // same spot: 100 %

        Assert.True(await Hears(alice, bob), "Bob should hear Alice");
        Assert.True(await Hears(bob, alice), "and Alice hear Bob");

        await Move(aliceSignalR, 0); // still there (positions go stale after 5 s)
        await Move(bobSignalR, 5000); // far away: the volume slides down while Bob's speakers play
        Assert.True(await Silent(alice, bob), "too far to be heard");
    }

    [Fact]
    public async Task A_player_who_comes_back_to_the_room_is_heard_again()
    {
        var (_, alice) = await Join("Alice", 0);
        var (bobSignalR, bob) = await Join("Bob", 0);
        Assert.True(await Hears(alice, bob));

        // what the app does when Bob's network comes back: the server sees him join again
        bob.Join("Bob");
        await bobSignalR.JoinGameAsync("ROOM", "Bob");
        await Move(bobSignalR, 0);

        Assert.True(await Hears(alice, bob), "Bob should hear Alice again");
    }

    [Fact]
    public async Task The_ice_servers_are_asked_once_in_the_room_where_the_server_gives_them()
    {
        List<IceServer>? fromServer = null;
        var asked = 0;
        Func<Task<IReadOnlyList<IceServer>>> FromServer(SignalRClient s) => async () =>
        {
            Interlocked.Increment(ref asked);
            fromServer = await s.GetIceServersAsync(); // null outside a room (#44)
            return [];
        };
        var (_, alice) = await Join("Alice", 0, FromServer);
        var (_, bob) = await Join("Bob", 0);

        Assert.True(await Hears(alice, bob));
        Assert.NotNull(fromServer);
        Assert.Equal(1, asked); // once per room, not per call
    }

    [Fact]
    public async Task Bob_sees_Alice_talking_from_what_he_hears_of_her_and_not_while_she_sends_silence()
    {
        var (_, alice) = await Join("Alice", 0);
        var (bobSignalR, bob) = await Join("Bob", 0);
        var changes = new List<(string, bool)>();
        bob.TalkingChanged += (name, talking) => { lock (changes) changes.Add((name, talking)); };

        Assert.True(await Play(alice, bob, 0, _ => bob.ConnectedPeers.Any()), "Bob should be connected to Alice");
        await Play(alice, bob, 0, TimeSpan.FromSeconds(1)); // connected, gate closed: silence frames
        Assert.False(bob.IsTalking("Alice"));

        Assert.True(await Play(alice, bob, 0.5f, _ => bob.IsTalking("Alice")), "Bob should see Alice talking");
        Assert.True(await Play(alice, bob, 0, _ => !bob.IsTalking("Alice")), "and stop past the hold");
        lock (changes) Assert.Equal([("Alice", true), ("Alice", false)], changes);

        // too far to be heard: no ring either, it would tell where Alice is
        var far = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bobSignalR.OnVolumesUpdated += v => { if (v.GetValueOrDefault("Alice") == 0) far.TrySetResult(); };
        await Move(bobSignalR, 5000);
        await far.Task.WaitAsync(Patience);
        await Play(alice, bob, 0, TimeSpan.FromMilliseconds(300));
        await Play(alice, bob, 0.5f, TimeSpan.FromSeconds(1));
        Assert.False(bob.IsTalking("Alice"));
    }
}
