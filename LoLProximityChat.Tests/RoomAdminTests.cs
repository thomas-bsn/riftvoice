using LoLProximityChat.Server.Services;

namespace LoLProximityChat.Tests;

public class ManualTime : TimeProvider
{
    public DateTimeOffset Now = new(2026, 12, 16, 20, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

public class RoomAdminTests
{
    [Fact]
    public void Snapshot_shows_dead_and_unpositioned_players_without_coordinates()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("a", "Alice#EUW", "ROOM");
        rooms.AddPlayer("b", "Bob#EUW", "ROOM");
        rooms.UpdatePosition("a", 1234, 5678);
        rooms.SetDead("a", true);
        rooms.SetChampion("a", "Zed", 29, "ORDER");

        var room = Assert.Single(rooms.Snapshot());
        var alice = room.Players.Single(p => p.Riot == "Alice#EUW");
        var bob = room.Players.Single(p => p.Riot == "Bob#EUW");
        Assert.True(alice.Dead);
        Assert.True(alice.Positioned);
        Assert.Equal(("Zed", 29, "ORDER"), (alice.Champion, alice.Skin, alice.Team));
        Assert.False(bob.Positioned);
        Assert.False(room.Test);
        Assert.DoesNotContain("1234", System.Text.Json.JsonSerializer.Serialize(room));
    }

    [Fact]
    public void Snapshot_lists_newest_room_first_and_flags_the_test_room()
    {
        var time = new ManualTime();
        var rooms = new RoomService(time);
        rooms.AddPlayer("a", "A", "OLD");
        time.Advance(TimeSpan.FromMinutes(1));
        rooms.AddPlayer("b", "B", RoomService.TestRoom);
        Assert.Equal([RoomService.TestRoom, "OLD"], rooms.Snapshot().Select(r => r.Code));
        Assert.True(rooms.GetRoom(RoomService.TestRoom)!.Test);
    }

    [Fact]
    public void Champion_survives_a_reconnection()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("a", "A", "ROOM");
        rooms.AddPlayer("b", "B", "ROOM");
        rooms.SetChampion("a", "Ahri", 0, "CHAOS");
        rooms.RemovePlayer("a", "lost");
        rooms.AddPlayer("a2", "A", "ROOM");
        Assert.Equal("Ahri", rooms.GetRoom("ROOM")!.Players.Single(p => p.Riot == "A").Champion);
    }

    [Fact]
    public void Log_records_joins_deaths_and_leaves_after_an_id()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("a", "A", "ROOM");
        rooms.AddPlayer("b", "B", "ROOM");
        rooms.SetDead("a", true);
        rooms.SetDead("a", true); // unchanged: no second line
        rooms.RemovePlayer("b", "lost");

        var log = rooms.GetLog("ROOM", 0)!;
        Assert.Equal(["JOIN", "JOIN", "DEAD", "LEAVE"], log.Select(l => l.Kind));
        Assert.Contains("connection lost", log[^1].Text);
        Assert.Equal(["DEAD", "LEAVE"], rooms.GetLog("ROOM", log[1].Id)!.Select(l => l.Kind));
    }

    [Fact]
    public void Volume_lines_are_sampled_once_per_pair_and_second()
    {
        var time = new ManualTime();
        var rooms = new RoomService(time);
        rooms.AddPlayer("a", "A", "ROOM");
        rooms.AddPlayer("b", "B", "ROOM");
        rooms.SetChampion("a", "Zed", 0, "ORDER"); // allies: enemies are in FogOfWarTests
        rooms.SetChampion("b", "Zed", 0, "ORDER");
        rooms.UpdatePosition("a", 0, 0);
        rooms.UpdatePosition("b", 1125, 0);
        rooms.SetDead("b", true);

        rooms.ComputeVolumes("ROOM");
        rooms.ComputeVolumes("ROOM");
        time.Advance(TimeSpan.FromSeconds(1));
        rooms.ComputeVolumes("ROOM");

        var volumes = rooms.GetLog("ROOM", 0)!.Where(l => l.Kind == "VOLUME").Select(l => l.Text).ToList();
        Assert.Equal(4, volumes.Count); // 2 pairs × 2 seconds
        Assert.Contains("B hears A: 1125 units → 75 %", volumes);
        Assert.Contains("A hears B: 1125 units → 0 % (speaker dead)", volumes);
    }

    [Theory]
    [InlineData(0, 1f)]
    [InlineData(900, 1f)]     // a ranged trade in lane, even with the tracker a little off
    [InlineData(1125, 0.75f)] // halfway through the fade: 1 - 0.5²
    [InlineData(1350, 0f)]    // a champion's sight range
    [InlineData(3500, 0f)]
    public void Volume_is_full_up_close_and_fades_out_at_1350_units(float distance, float expected) =>
        Assert.Equal(expected, RoomService.CalculateVolume(distance), 3);

    [Fact]
    public void Log_keeps_the_last_500_lines()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("keep", "Keeper", "ROOM");
        for (var i = 0; i < 300; i++) { rooms.AddPlayer($"c{i}", "P" + i, "ROOM"); rooms.RemovePlayer($"c{i}"); }
        var log = rooms.GetLog("ROOM", 0)!;
        Assert.Equal(RoomService.LogCapacity, log.Count);
        Assert.Equal("P299 left", log[^1].Text);
    }

    [Fact]
    public void Volume_lines_never_push_out_joins_and_deaths()
    {
        var time = new ManualTime();
        var rooms = new RoomService(time);
        for (var i = 0; i < 10; i++) { rooms.AddPlayer($"c{i}", $"P{i}", "ROOM"); rooms.UpdatePosition($"c{i}", i * 100, 0); }
        rooms.SetDead("c0", true);
        for (var s = 0; s < 20; s++) { rooms.ComputeVolumes("ROOM"); time.Advance(TimeSpan.FromSeconds(1)); } // 90 lines a second

        var log = rooms.GetLog("ROOM", 0)!;
        Assert.Equal(RoomService.LogCapacity, log.Count(l => l.Kind == "VOLUME"));
        Assert.Equal(10, log.Count(l => l.Kind == "JOIN"));
        Assert.Single(log, l => l.Kind == "DEAD");
        Assert.Equal(log.Select(l => l.Id).Order(), log.Select(l => l.Id)); // in order
    }

    [Fact]
    public void Last_player_leaving_closes_the_room_with_everyone_who_played()
    {
        var time = new ManualTime();
        var rooms = new RoomService(time);
        var closed = new List<ClosedRoom>();
        rooms.RoomClosed += closed.Add;
        rooms.AddPlayer("a", "A", "ROOM");
        rooms.AddPlayer("b", "B", "ROOM");
        time.Advance(TimeSpan.FromMinutes(30));
        rooms.RemovePlayer("a");
        Assert.Empty(closed);
        rooms.RemovePlayer("b", "lost");

        var room = Assert.Single(closed);
        Assert.Equal(("ROOM", "lost", TimeSpan.FromMinutes(30)), (room.Code, room.Reason, room.Ended - room.Started));
        Assert.Equal(["A", "B"], room.Players.Select(p => p.Riot).Order());
        Assert.Null(rooms.GetLog("ROOM", 0)); // the log goes with the room
    }

    [Fact]
    public void CloseAll_ends_every_room()
    {
        var rooms = new RoomService();
        var closed = new List<ClosedRoom>();
        rooms.RoomClosed += closed.Add;
        rooms.AddPlayer("a", "A", "R1");
        rooms.AddPlayer("b", "B", "R2");
        rooms.CloseAll("restart");
        Assert.Equal(["R1", "R2"], closed.Select(r => r.Code).Order());
        Assert.All(closed, r => Assert.Equal("restart", r.Reason));
        Assert.Empty(rooms.Snapshot());
    }
}
