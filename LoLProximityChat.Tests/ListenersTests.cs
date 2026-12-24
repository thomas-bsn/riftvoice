using LoLProximityChat.Server.Services;

namespace LoLProximityChat.Tests;

// #63: the server tells each speaker who hears it; its voice goes to them only
public class ListenersTests
{
    private static (RoomService rooms, ManualTime time) Room(params (string name, float x)[] players)
    {
        var time = new ManualTime();
        var rooms = new RoomService(time);
        foreach (var (name, x) in players)
        {
            rooms.AddPlayer(name, name, "ROOM"); // connection id = name
            rooms.SetChampion(name, "Zed", 0, "ORDER"); // allies: enemies are in FogOfWarTests
            rooms.UpdatePosition(name, x, 0);
        }
        return (rooms, time);
    }

    private static List<string> Listeners(RoomService rooms, string speaker)
    {
        rooms.ComputeVolumes("ROOM", out var listeners);
        Assert.Equal(speaker, listeners[speaker].connectionId);
        return listeners[speaker].listeners.Order().ToList();
    }

    [Fact]
    public void A_speaker_is_heard_by_the_players_in_range_only()
    {
        var (rooms, _) = Room(("Alice", 0), ("Bob", 1000), ("Far", 5000));

        Assert.Equal(["Bob"], Listeners(rooms, "Alice"));
        Assert.Equal(["Alice"], Listeners(rooms, "Bob"));
        Assert.Empty(Listeners(rooms, "Far"));
    }

    [Fact]
    public void A_dead_speaker_is_heard_by_the_dead_only_and_a_dead_listener_hears_its_living_allies()
    {
        var (rooms, _) = Room(("Alive", 0), ("Ghost", 0), ("Dead", 0));
        rooms.SetDead("Ghost", true);
        rooms.SetDead("Dead", true);

        Assert.Equal(["Dead"], Listeners(rooms, "Ghost"));
        Assert.Equal(["Dead", "Ghost"], Listeners(rooms, "Alive"));
    }

    [Fact]
    public void A_player_without_a_fresh_position_is_listed_with_nobody_and_hears_nobody()
    {
        var (rooms, time) = Room(("Alice", 0), ("Bob", 0));
        rooms.AddPlayer("New", "New", "ROOM"); // no position yet
        time.Advance(TimeSpan.FromSeconds(6));
        rooms.UpdatePosition("Alice", 0, 0); // Bob's tracker went quiet

        Assert.Empty(Listeners(rooms, "Bob"));
        Assert.Empty(Listeners(rooms, "New"));
        Assert.Empty(Listeners(rooms, "Alice"));
    }
}
