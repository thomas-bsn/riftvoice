using LoLProximityChat.Server.Services;

namespace LoLProximityChat.Tests;

// #54: a position the tracker stopped refreshing no longer places its player on the map.
public class StalePositionTests
{
    private static (RoomService rooms, ManualTime time) TwoPlayersSideBySide()
    {
        var time = new ManualTime();
        var rooms = new RoomService(time);
        rooms.AddPlayer("a", "A", "ROOM");
        rooms.AddPlayer("b", "B", "ROOM");
        rooms.SetChampion("a", "Zed", 0, "ORDER"); // allies: enemies are in FogOfWarTests
        rooms.SetChampion("b", "Zed", 0, "ORDER");
        rooms.UpdatePosition("a", 1000, 1000);
        rooms.UpdatePosition("b", 1000, 1000);
        return (rooms, time);
    }

    [Fact]
    public void A_position_up_to_5_seconds_old_is_still_heard()
    {
        var (rooms, time) = TwoPlayersSideBySide();
        time.Advance(TimeSpan.FromSeconds(5));
        rooms.UpdatePosition("a", 1000, 1000);

        Assert.Equal(1f, rooms.ComputeVolumes("ROOM")["A"].volumes["B"]);
    }

    [Fact]
    public void A_position_older_than_5_seconds_is_silent_to_the_others()
    {
        var (rooms, time) = TwoPlayersSideBySide();
        time.Advance(TimeSpan.FromSeconds(6));
        rooms.UpdatePosition("a", 1000, 1000); // A is still tracked, B's tracker went quiet

        var volumes = rooms.ComputeVolumes("ROOM");
        Assert.Equal(0f, volumes["A"].volumes["B"]);
        Assert.False(volumes.ContainsKey("B")); // like a player without a position: not a listener either
    }

    [Fact]
    public void A_fresh_position_makes_the_player_heard_again()
    {
        var (rooms, time) = TwoPlayersSideBySide();
        time.Advance(TimeSpan.FromSeconds(6));
        rooms.UpdatePosition("a", 1000, 1000);
        rooms.UpdatePosition("b", 1000, 1000);

        Assert.Equal(1f, rooms.ComputeVolumes("ROOM")["A"].volumes["B"]);
    }
}
