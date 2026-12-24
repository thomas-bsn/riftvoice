using LoLProximityChat.Server.Services;

namespace LoLProximityChat.Tests;

// #69: an enemy is heard only while the listener's minimap shows its icon
public class FogOfWarTests
{
    private readonly ManualTime _time = new();
    private readonly RoomService _rooms;

    public FogOfWarTests() => _rooms = new RoomService(_time);

    private void Join(string name, string team, float x = 0, string room = "ROOM")
    {
        _rooms.AddPlayer(name, name, room); // connection id = name
        _rooms.SetChampion(name, "Zed", 0, team);
        _rooms.UpdatePosition(name, x, 0);
    }

    private void Wait(double seconds)
    {
        _time.Advance(TimeSpan.FromSeconds(seconds));
        foreach (var p in _rooms.GetRoom("ROOM")!.Players) _rooms.UpdatePosition(p.Riot, 0, 0);
    }

    private void Sees(string listener, params float[] icons) =>
        _rooms.UpdateVisibleEnemies(listener, icons.Select(x => new RoomService.MapPoint(x, 0)).ToList());

    // The volume, checked against the other half of the rule: who the speaker's voice is sent to
    private float Volume(string listener, string speaker, string room = "ROOM")
    {
        var volume = _rooms.ComputeVolumes(room, out var listeners)[listener].volumes[speaker];
        Assert.Equal(volume > 0, listeners[speaker].listeners.Contains(listener));
        return volume;
    }

    [Fact]
    public void An_enemy_is_silent_to_a_listener_that_sent_no_icons_and_an_ally_is_not()
    {
        Join("Me", "ORDER");
        Join("Ally", "ORDER");
        Join("Enemy", "CHAOS");

        Assert.Equal(0f, Volume("Me", "Enemy"));
        Assert.Equal(1f, Volume("Me", "Ally"));
    }

    [Fact]
    public void An_enemy_is_heard_while_an_icon_is_drawn_near_where_it_says_it_is()
    {
        Join("Me", "ORDER");
        Join("Enemy", "CHAOS");

        Sees("Me", 5000, 600); // 600 units off: about half a minimap icon, the two trackers never agree exactly
        Assert.Equal(1f, Volume("Me", "Enemy"));
        Assert.Equal(0f, Volume("Enemy", "Me")); // its own list decides for it

        Sees("Enemy", 700); // someone else's icon
        Assert.Equal(0f, Volume("Enemy", "Me"));
    }

    [Fact]
    public void An_enemy_that_vanishes_is_heard_one_more_second()
    {
        Join("Me", "ORDER");
        Join("Other", "ORDER");
        Join("Enemy", "CHAOS");
        Sees("Me", 0);
        Sees("Other"); // the second is counted per pair: never seen by Other
        Assert.Equal(1f, Volume("Me", "Enemy"));

        Wait(1);
        Sees("Me");
        Sees("Other");
        Assert.Equal(1f, Volume("Me", "Enemy"));
        Assert.Equal(0f, Volume("Other", "Enemy"));

        Wait(0.1);
        Assert.Equal(0f, Volume("Me", "Enemy"));
    }

    [Fact]
    public void A_flickering_icon_does_not_cut_the_voice()
    {
        Join("Me", "ORDER");
        Join("Enemy", "CHAOS");
        for (var i = 0; i < 10; i++)
        {
            if (i % 3 == 0) Sees("Me", 0); else Sees("Me"); // drawn one pass in three
            Assert.Equal(1f, Volume("Me", "Enemy"));
            Wait(0.22);
        }
    }

    [Fact]
    public void The_grace_second_runs_from_the_last_list_that_showed_the_enemy()
    {
        Join("Me", "ORDER");
        Join("Enemy", "CHAOS");
        Sees("Me", 0);

        var heardAt = new List<int>(); // ms, a recompute every 200 ms
        for (var ms = 0; ms <= 4000; ms += 200)
        {
            if (ms >= 2400) Sees("Me"); // lists stopped after the first one, then resume, empty
            if (Volume("Me", "Enemy") > 0) heardAt.Add(ms);
            Wait(0.2);
        }

        Assert.Equal([0, 200, 400, 600, 800, 1000], heardAt);
    }

    // Without a recent position of the listener, no position update recomputes its volumes: its list has to
    [Fact]
    public void A_list_asks_for_a_recompute_only_when_its_sender_has_no_recent_position()
    {
        Join("Me", "ORDER");

        Assert.Null(_rooms.UpdateVisibleEnemies("Me", []));
        _time.Advance(TimeSpan.FromSeconds(1.1));
        Assert.Equal("ROOM", _rooms.UpdateVisibleEnemies("Me", []));
        Assert.Null(_rooms.UpdateVisibleEnemies("nobody", []));
    }

    [Fact]
    public void A_dead_listener_hears_its_allies_and_the_dead_but_no_living_enemy()
    {
        Join("Me", "ORDER");
        Join("Ally", "ORDER");
        Join("Enemy", "CHAOS");
        Join("DeadEnemy", "CHAOS");
        Sees("Me", 0);
        _rooms.SetDead("Me", true);
        _rooms.SetDead("DeadEnemy", true);

        Assert.Equal(0f, Volume("Me", "Enemy"));
        Assert.Equal(1f, Volume("Me", "Ally"));
        Assert.Equal(1f, Volume("Me", "DeadEnemy"));
    }

    [Theory]
    [InlineData("", "CHAOS")]
    [InlineData("ORDER", "")]
    [InlineData("", "")]
    public void An_unknown_team_is_treated_as_an_enemy(string mine, string theirs)
    {
        Join("Me", mine);
        Join("Unknown", theirs);

        Sees("Me");
        Assert.Equal(0f, Volume("Me", "Unknown"));
        Sees("Me", 0);
        Assert.Equal(1f, Volume("Me", "Unknown"));
    }

    [Fact]
    public void The_test_room_ignores_the_fog_of_war()
    {
        Join("Me", "ORDER", room: RoomService.TestRoom);
        Join("Fake", "CHAOS", room: RoomService.TestRoom);

        Assert.Equal(1f, Volume("Me", "Fake", RoomService.TestRoom));
        _rooms.SetDead("Me", true);
        Assert.Equal(1f, Volume("Me", "Fake", RoomService.TestRoom));
    }

    [Fact]
    public void Only_the_first_10_icons_count_and_unusable_ones_are_ignored()
    {
        Join("Me", "ORDER");
        Join("Enemy", "CHAOS");
        var far = Enumerable.Repeat(9000f, 9).ToArray();

        Sees("Me", [.. far, 9000, 0]); // 11th
        Assert.Equal(0f, Volume("Me", "Enemy"));

        _rooms.UpdateVisibleEnemies("Me", [null!, new(float.NaN, 0), new(0, float.PositiveInfinity)]);
        Assert.Equal(0f, Volume("Me", "Enemy"));
        _rooms.UpdateVisibleEnemies("Me", null!);
        Assert.Equal(0f, Volume("Me", "Enemy"));

        Sees("Me", [.. far, 0]); // 10th
        Assert.Equal(1f, Volume("Me", "Enemy"));
    }

    [Fact]
    public void The_log_says_why_a_nearby_player_is_silent()
    {
        Join("Me", "ORDER");
        Join("Enemy", "CHAOS");
        string Line()
        {
            _rooms.ComputeVolumes("ROOM");
            return _rooms.GetLog("ROOM", 0)!.Last(l => l.Text.StartsWith("Me hears Enemy")).Text;
        }

        Assert.Equal("Me hears Enemy: 0 units → 0 % (no recent enemy icons from the listener)", Line());
        Wait(1);
        Sees("Me");
        Assert.Equal("Me hears Enemy: 0 units → 0 % (not on the listener's minimap)", Line());
        Wait(1);
        _rooms.SetDead("Me", true);
        Assert.Equal("Me hears Enemy: 0 units → 0 % (listener dead)", Line());
    }
}
