using LoLProximityChat.Core.Services;
using LoLProximityChat.Server.Hubs;
using LoLProximityChat.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace LoLProximityChat.Tests;

public class SignalRClientTests
{
    [Fact]
    public async Task OnPlayerJoined_receives_the_name_from_hub()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<RoomService>();
        builder.Services.AddSingleton<ServerStats>();
        builder.Services.AddSingleton<PresenceService>();
        await using var app = builder.Build();
        app.MapHub<ProximityHub>("/proximity");
        await app.StartAsync();
        var url = app.Urls.First();

        await using var alice = new SignalRClient(url);
        await using var bob   = new SignalRClient(url);
        var joined = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.OnPlayerJoined += name => joined.TrySetResult(name);

        await alice.ConnectAsync();
        await bob.ConnectAsync();
        await alice.JoinGameAsync("ROOM", "Alice");
        await bob.JoinGameAsync("ROOM", "Bob");

        Assert.Equal("Bob", await joined.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_client_without_a_protocol_version_is_told_to_update_and_a_current_one_is_not()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<RoomService>();
        builder.Services.AddSingleton<ServerStats>();
        builder.Services.AddSingleton<PresenceService>();
        await using var app = builder.Build();
        app.MapHub<ProximityHub>("/proximity");
        await app.StartAsync();
        var url = app.Urls.First();

        // a build from before the version check: no ?v=
        await using var old = new HubConnectionBuilder().WithUrl($"{url}/proximity").Build();
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.On("UpdateRequired", () => told.TrySetResult());
        await old.StartAsync();
        await told.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // protocol 5: never says which enemies it sees, it would hear none of them (#69)
        await using var v2 = new HubConnectionBuilder().WithUrl($"{url}/proximity?v=5").Build();
        var toldV2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        v2.On("UpdateRequired", () => toldV2.TrySetResult());
        await v2.StartAsync();
        await toldV2.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using var current = new SignalRClient(url);
        await current.ConnectAsync();
        await current.JoinGameAsync("ROOM", "Alice"); // throws if the server dropped us
        await current.SetChampionAsync("Zed", 29, "ORDER");
        Assert.False(current.UpdateRequired);
        var alice = app.Services.GetRequiredService<RoomService>().GetRoom("ROOM")!.Players.Single();
        Assert.Equal(("Zed", 29, "ORDER"), (alice.Champion, alice.Skin, alice.Team));
    }

    [Fact]
    public async Task Same_name_in_another_room_does_not_affect_the_player()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<RoomService>();
        builder.Services.AddSingleton<ServerStats>();
        builder.Services.AddSingleton<PresenceService>();
        await using var app = builder.Build();
        app.MapHub<ProximityHub>("/proximity");
        await app.StartAsync();
        var url = app.Urls.First();

        await using var alice   = new SignalRClient(url);
        await using var bob     = new SignalRClient(url);
        await using var mallory = new SignalRClient(url);
        foreach (var c in new[] { alice, bob, mallory }) await c.ConnectAsync();
        var aliceHearsBob = new TaskCompletionSource<float>(TaskCreationOptions.RunContinuationsAsynchronously); // ignore le 0 envoyé avant que Bob ait une position
        alice.OnVolumesUpdated += v => { if (v.TryGetValue("Bob", out var vol) && vol > 0) aliceHearsBob.TrySetResult(vol); };
        var malloryLeft = false;
        alice.OnPlayerLeft += _ => malloryLeft = true;

        await alice.JoinGameAsync("ROOM", "Alice");
        await bob.JoinGameAsync("ROOM", "Bob");
        await mallory.JoinGameAsync("OTHER", "Alice"); // même pseudo, autre room
        foreach (var c in new[] { alice, bob }) await c.SetChampionAsync("Zed", 0, "ORDER"); // allies: no fog of war between them
        await mallory.UpdatePositionAsync(0, 0);
        await mallory.LeaveGameAsync();
        await alice.UpdatePositionAsync(7400, 7400);
        await bob.UpdatePositionAsync(7400, 7400);

        Assert.Equal(1f, await aliceHearsBob.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(malloryLeft);
    }

    [Fact]
    public async Task Each_player_is_told_who_hears_it()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<RoomService>();
        builder.Services.AddSingleton<ServerStats>();
        builder.Services.AddSingleton<PresenceService>();
        await using var app = builder.Build();
        app.MapHub<ProximityHub>("/proximity");
        await app.StartAsync();
        var url = app.Urls.First();

        await using var alice = new SignalRClient(url);
        await using var bob   = new SignalRClient(url);
        await alice.ConnectAsync();
        await bob.ConnectAsync();
        var heardBy = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.OnListenersUpdated += l => { if (l.Count > 0) heardBy.TrySetResult(l); };

        await alice.JoinGameAsync("ROOM", "Alice");
        await bob.JoinGameAsync("ROOM", "Bob");
        foreach (var c in new[] { alice, bob }) await c.SetChampionAsync("Zed", 0, "ORDER"); // allies: no fog of war between them
        await alice.UpdatePositionAsync(7400, 7400);
        await bob.UpdatePositionAsync(7400, 7400);

        Assert.Equal(["Bob"], await heardBy.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task An_enemy_is_heard_once_the_listener_sent_its_icon()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<RoomService>();
        builder.Services.AddSingleton<ServerStats>();
        builder.Services.AddSingleton<PresenceService>();
        await using var app = builder.Build();
        app.MapHub<ProximityHub>("/proximity");
        await app.StartAsync();
        var url = app.Urls.First();

        await using var enemy = new SignalRClient(url);
        await using var me = new HubConnectionBuilder().WithUrl($"{url}/proximity?v=6").Build(); // raw: the wire format is the contract
        var heard = new TaskCompletionSource<float>(TaskCreationOptions.RunContinuationsAsynchronously);
        me.On<Dictionary<string, float>>("VolumesUpdated", v => { if (v.GetValueOrDefault("Enemy") > 0) heard.TrySetResult(v["Enemy"]); });
        await enemy.ConnectAsync();
        await me.StartAsync();

        await enemy.JoinGameAsync("ROOM", "Enemy");
        await enemy.SetChampionAsync("Zed", 0, "CHAOS");
        await enemy.UpdatePositionAsync(7400, 7400);
        await me.InvokeAsync("JoinGame", "ROOM", "Me");
        await me.InvokeAsync("SetChampion", "Ahri", 0, "ORDER");
        await me.InvokeAsync("UpdateVisibleEnemies", new[] { new { x = 7300f, y = 7400f } });
        await me.InvokeAsync("UpdatePosition", 7400f, 7400f);

        Assert.Equal(1f, await heard.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // App and server together: what TrackerLoop sends, through the real hub (#71)
    [Fact]
    public async Task An_enemy_is_heard_while_the_app_sends_its_icon_and_silent_after_empty_lists()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<RoomService>();
        builder.Services.AddSingleton<ServerStats>();
        builder.Services.AddSingleton<PresenceService>();
        await using var app = builder.Build();
        app.MapHub<ProximityHub>("/proximity");
        await app.StartAsync();
        var url = app.Urls.First();

        await using var enemy = new SignalRClient(url);
        await using var me    = new SignalRClient(url);
        var volume = -1f;
        me.OnVolumesUpdated += v => volume = v.GetValueOrDefault("Enemy");
        await me.UpdateVisibleEnemiesAsync([(7300f, 7400f)]); // not connected yet: nothing sent, no error
        await enemy.ConnectAsync();
        await me.ConnectAsync();
        await enemy.JoinGameAsync("ROOM", "Enemy");
        await enemy.SetChampionAsync("Zed", 0, "CHAOS");
        await me.JoinGameAsync("ROOM", "Me");
        await me.SetChampionAsync("Ahri", 0, "ORDER");

        async Task SendUntil(float expected, List<(float x, float y)> icons)
        {
            var end = DateTime.UtcNow.AddSeconds(5);
            while (volume != expected && DateTime.UtcNow < end)
            {
                await enemy.UpdatePositionAsync(7400, 7400);
                await me.UpdateVisibleEnemiesAsync(icons);
                await me.UpdatePositionAsync(7400, 7400);
                await Task.Delay(50);
            }
            Assert.Equal(expected, volume);
        }
        await SendUntil(1f, [(1000f, 1000f), (7300f, 7400f)]);
        var hidden = System.Diagnostics.Stopwatch.StartNew();
        await SendUntil(0f, []);
        Assert.InRange(hidden.Elapsed.TotalSeconds, 0.8, 1.9); // the 1 s grace, not the 2 s after which a list is stale
    }
}
