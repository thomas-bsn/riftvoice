using LoLProximityChat.Server.Services;

namespace LoLProximityChat.Tests;

public class RoomServiceTests
{
    [Fact]
    public void AddPlayer_lists_player_in_room()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("conn1", "Alice", "ROOM");
        Assert.Equal(["Alice"], rooms.GetPlayerNames("ROOM"));
    }

    [Fact]
    public void ComputeVolumes_sends_nothing_right_after_join()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("conn1", "Alice", "ROOM");
        rooms.AddPlayer("conn2", "Bob", "ROOM");
        Assert.Empty(rooms.ComputeVolumes("ROOM"));
    }

    [Fact]
    public void ComputeVolumes_mutes_player_without_position_for_listeners()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("conn1", "Alice", "ROOM");
        rooms.AddPlayer("conn2", "Bob", "ROOM");
        rooms.UpdatePosition("conn1", 1000, 1000);

        var result = rooms.ComputeVolumes("ROOM");

        Assert.False(result.ContainsKey("Bob")); // pas encore auditeur
        Assert.Equal(0f, result["Alice"].volumes["Bob"]); // absent, it would stay where it was
    }

    [Fact]
    public void ComputeVolumes_includes_players_once_both_positioned()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("conn1", "Alice", "ROOM");
        rooms.AddPlayer("conn2", "Bob", "ROOM");
        foreach (var c in new[] { "conn1", "conn2" }) rooms.SetChampion(c, "Zed", 0, "ORDER"); // allies: no fog of war between them
        rooms.UpdatePosition("conn1", 1000, 1000);
        rooms.UpdatePosition("conn2", 1000, 1000);

        var result = rooms.ComputeVolumes("ROOM");

        Assert.Equal(1f, result["Alice"].volumes["Bob"]);
        Assert.Equal(1f, result["Bob"].volumes["Alice"]);
    }

    [Fact]
    public void ComputeVolumes_gives_volumes_to_every_positioned_player()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("conn1", "Alice", "ROOM");
        rooms.AddPlayer("conn2", "Bob", "ROOM");
        rooms.AddPlayer("conn3", "Lurker", "ROOM");  // not positioned yet: silent
        foreach (var c in new[] { "conn1", "conn2" }) rooms.SetChampion(c, "Zed", 0, "ORDER"); // allies: no fog of war between them
        rooms.UpdatePosition("conn1", 1000, 1000);
        rooms.UpdatePosition("conn2", 1000, 1000);

        var result = rooms.ComputeVolumes("ROOM");

        Assert.Equal(1f, result["Alice"].volumes["Bob"]);
        Assert.Equal(0f, result["Alice"].volumes["Lurker"]);
        Assert.Equal(1f, result["Bob"].volumes["Alice"]);
    }

    [Fact]
    public void Same_names_in_two_rooms_stay_isolated()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("a1", "Alice", "R1");
        rooms.AddPlayer("b1", "Bob", "R1");
        rooms.AddPlayer("a2", "Alice", "R2");
        rooms.AddPlayer("b2", "Bob", "R2");
        foreach (var c in new[] { "a1", "b1", "a2", "b2" }) rooms.SetChampion(c, "Zed", 0, "ORDER");
        foreach (var c in new[] { "a1", "b1" }) rooms.UpdatePosition(c, 0, 0);
        foreach (var c in new[] { "a2", "b2" }) rooms.UpdatePosition(c, 0, 5000);

        Assert.Equal("a1", rooms.ComputeVolumes("R1")["Alice"].connectionId);
        Assert.Equal(1f, rooms.ComputeVolumes("R1")["Alice"].volumes["Bob"]);
        Assert.Equal("a2", rooms.ComputeVolumes("R2")["Alice"].connectionId);

        rooms.RemovePlayer("a1");
        Assert.Equal(["Bob"], rooms.GetPlayerNames("R1"));
        Assert.Equal(["Alice", "Bob"], rooms.GetPlayerNames("R2").Order());
    }

    [Fact]
    public void Rejoining_with_same_name_takes_over_and_old_connection_cannot_remove_it()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("old", "Alice", "ROOM");
        rooms.AddPlayer("new", "Alice", "ROOM"); // reconnexion avant le OnDisconnected de l'ancienne

        rooms.UpdatePosition("old", 0, 0); // ignoré : l'ancienne connexion ne possède plus Alice
        Assert.Null(rooms.RemovePlayer("old"));
        Assert.Equal(["Alice"], rooms.GetPlayerNames("ROOM"));
        Assert.Equal(("ROOM", "Alice"), rooms.RemovePlayer("new"));
    }
    private static RoomService TwoPlayersSideBySide()
    {
        var rooms = new RoomService();
        rooms.AddPlayer("a", "Alice", "ROOM");
        rooms.AddPlayer("b", "Bob", "ROOM");
        rooms.SetChampion("a", "Zed", 0, "ORDER"); // allies: enemies are in FogOfWarTests
        rooms.SetChampion("b", "Zed", 0, "ORDER");
        rooms.UpdatePosition("a", 1000, 1000);
        rooms.UpdatePosition("b", 1000, 1000);
        return rooms;
    }

    [Fact]
    public void The_living_dont_hear_the_dead_but_the_dead_hear_their_living_allies()
    {
        var rooms = TwoPlayersSideBySide();
        rooms.SetDead("a", true);
        var result = rooms.ComputeVolumes("ROOM");
        Assert.Equal(0f, result["Bob"].volumes["Alice"]);
        Assert.Equal(1f, result["Alice"].volumes["Bob"]);
    }

    [Fact]
    public void The_dead_hear_each_other_nearby()
    {
        var rooms = TwoPlayersSideBySide();
        rooms.SetDead("a", true);
        rooms.SetDead("b", true);
        Assert.Equal(1f, rooms.ComputeVolumes("ROOM")["Bob"].volumes["Alice"]);
    }

    [Fact]
    public void A_respawned_player_is_heard_again()
    {
        var rooms = TwoPlayersSideBySide();
        rooms.SetDead("a", true);
        rooms.SetDead("a", false);
        Assert.Equal(1f, rooms.ComputeVolumes("ROOM")["Bob"].volumes["Alice"]);
    }
}
