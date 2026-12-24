using LoLProximityChat.Core.Services;

namespace LoLProximityChat.Tests.Cv;

// The enemy icons the minimap shows, sent to the server for the fog of war rule (#71)
public class VisibleEnemiesTests
{
    private const int TickMs = 220; // TrackerLoop's rate
    private readonly MinimapDetector _d = new();
    private double _now;

    private List<(float x, float y)>? See(MinimapScene s)
    {
        _d.Process(s.Rgba, MinimapScene.Size, MinimapScene.Size, _now += TickMs);
        return _d.Enemies;
    }

    // An icon was sent within `px` minimap pixels of (x, y). The server accepts half an icon (640 units, 11.6 px);
    // a quarter leaves room for the error of the enemy's own tracker.
    private static void AssertCovers(List<(float x, float y)>? sent, double x, double y, double px = MinimapScene.IconDiam / 4.0)
    {
        Assert.NotNull(sent);
        Assert.Contains(sent, p => { var (sx, sy) = MinimapScene.ToPixel(p); return Math.Sqrt((sx - x) * (sx - x) + (sy - y) * (sy - y)) <= px; });
    }

    [Fact]
    public void Enemy_icons_are_given_in_game_units_and_allies_are_not()
    {
        var sent = See(new MinimapScene().Ally(60, 60).Enemy(100, 120).Enemy(200, 50));

        Assert.Equal(2, sent!.Count);
        AssertCovers(sent, 100, 120, px: 1.5);
        AssertCovers(sent, 200, 50, px: 1.5);
    }

    [Fact]
    public void Nobody_in_sight_is_an_empty_list() => Assert.Empty(See(new MinimapScene().Ally(60, 60))!);

    // PrintWindow can hand back a black picture: that is not "I see nobody"
    [Fact]
    public void A_blank_frame_gives_no_list()
    {
        See(new MinimapScene().Enemy(100, 120));
        Assert.Null(See(new MinimapScene()));
    }

    [Fact]
    public void Enemies_are_given_while_our_own_icon_is_lost()
    {
        for (int i = 0; i < 10; i++) See(new MinimapScene().Self(60, 60, (-1, 0)).Enemy(150, 150));
        Assert.Equal(TrackingState.Locked, _d.State);

        for (int i = 0; i < 40; i++) AssertCovers(See(new MinimapScene().Enemy(150, 150)), 150, 150);
        Assert.False(_d.Seen);
    }

    [Fact]
    public void Enemies_are_given_while_dead_and_our_icon_still_counts_as_unseen()
    {
        for (int i = 0; i < 10; i++) See(new MinimapScene().Self(60, 60, (-1, 0)));
        _d.Dead = true;

        var sent = See(new MinimapScene().Ally(60, 60).Enemy(150, 150));

        AssertCovers(sent, 150, 150);
        Assert.False(_d.Seen); // MinimapTracker stops sending our position on this
        Assert.Empty(See(new MinimapScene().Ally(60, 60))!);
    }

    // ── Shapes ──────────────────────────────────────────────────────────────
    public static TheoryData<int, int> Offsets => new()
    {
        { 4, 0 }, { 6, 0 }, { 9, 0 }, { 12, 0 }, { 17, 0 }, { 22, 0 }, { 0, 6 }, { 0, 12 }, { 0, 22 },
        { 5, 5 }, { 8, 8 }, { 12, 12 }, { 15, 15 }, { 8, -8 }, { 15, -15 }, { -12, 6 },
    };

    [Theory, MemberData(nameof(Offsets))]
    public void Two_overlapping_enemies_are_both_covered(int dx, int dy)
    {
        var sent = See(new MinimapScene().Ally(30, 30).Enemy(130, 130).EnemyOnTop(130 + dx, 130 + dy));

        AssertCovers(sent, 130, 130);
        AssertCovers(sent, 130 + dx, 130 + dy);
        Assert.True(sent!.Count <= 3, $"{sent.Count} icons for 2 enemies");
    }

    [Fact]
    public void Three_overlapping_enemies_are_all_covered()
    {
        var sent = See(new MinimapScene().Ally(30, 30).Enemy(130, 130).EnemyOnTop(146, 134).EnemyOnTop(138, 148));

        AssertCovers(sent, 130, 130);
        AssertCovers(sent, 146, 134);
        AssertCovers(sent, 138, 148);
    }

    [Fact]
    public void Red_turrets_and_minions_are_not_champions()
    {
        var red = MinimapScene.Red;
        var s = new MinimapScene().Ally(30, 30)
            .Disc(80, 60, 8, red)                                     // a turret
            .Ring(120, 60, red, diam: 12, thickness: 2)               // a turret marker, hollow
            .Minions(160, 60, color: red)                             // a wave, bunched
            .Disc(80, 150, 8, red).Minions(94, 150, color: red);      // a wave under its turret
        for (int i = 0; i < 7; i++) s.Disc(140 + i * 5, 150 + i * 5, 2, red); // a wave in line

        Assert.Empty(See(s)!);
    }

    [Fact]
    public void An_enemy_in_its_minion_wave_is_one_icon()
    {
        var sent = See(new MinimapScene().Ally(30, 30).Minions(146, 130, color: MinimapScene.Red).EnemyOnTop(130, 130));

        AssertCovers(sent, 130, 130);
        Assert.Single(sent!);
    }

    // ── Covered by an ally's icon: kept 3 s at most ─────────────────────────
    // The enemy walks right under the ally's icon, which hides it
    private void WalkUnderAlly()
    {
        for (int x = 160; x >= 136; x -= 4) See(new MinimapScene().Enemy(x, 130).AllyOnTop(130, 130));
        AssertCovers(See(new MinimapScene().Ally(130, 130)), 130, 130);
    }

    [Fact]
    public void An_enemy_gone_under_an_allys_icon_stays_there_three_seconds_at_most()
    {
        WalkUnderAlly();
        double firstMissing = _now;
        while (_now + TickMs - firstMissing < 2500) AssertCovers(See(new MinimapScene().Ally(130, 130)), 130, 130);
        while (_now - firstMissing < 3000) See(new MinimapScene().Ally(130, 130));

        for (int i = 0; i < 10; i++) Assert.Empty(See(new MinimapScene().Ally(130, 130))!);
    }

    [Fact]
    public void A_covered_enemy_goes_where_the_ally_goes()
    {
        WalkUnderAlly();
        for (int x = 131; x <= 138; x++) AssertCovers(See(new MinimapScene().Ally(x, 130)), x, 130, px: 2);
    }

    [Fact]
    public void A_covered_enemy_is_dropped_with_the_ally_that_hid_it()
    {
        WalkUnderAlly();
        Assert.Empty(See(new MinimapScene().Ally(30, 30))!);
    }

    [Fact]
    public void An_enemy_under_two_merged_allies_is_kept()
    {
        for (int x = 166; x >= 142; x -= 4) See(new MinimapScene().Enemy(x, 130).Ally(116, 130).AllyOnTop(136, 130));
        AssertCovers(See(new MinimapScene().Ally(116, 130).AllyOnTop(136, 130)), 136, 130);
    }

    [Fact]
    public void An_enemy_that_vanishes_away_from_allies_is_gone_at_once()
    {
        See(new MinimapScene().Ally(130, 130).Enemy(170, 130));
        Assert.Empty(See(new MinimapScene().Ally(130, 130))!);
    }

    [Fact]
    public void An_enemy_that_vanishes_beside_allied_minions_is_gone_at_once()
    {
        MinimapScene Wave() // an allied wave in line, as big as two merged icons
        {
            var s = new MinimapScene().Ally(30, 30);
            for (int i = 0; i < 11; i++) s.Disc(130 + i * 4, 130 + i * 2, 2, MinimapScene.Teal);
            return s;
        }
        AssertCovers(See(Wave().EnemyOnTop(136, 126)), 136, 126);
        Assert.Empty(See(Wave())!);
    }

    [Fact]
    public void A_covered_enemy_is_kept_while_dead()
    {
        _d.Dead = true;
        WalkUnderAlly();
    }

    [Fact]
    public void A_covered_enemy_seen_again_is_one_icon()
    {
        WalkUnderAlly();
        var sent = See(new MinimapScene().Enemy(142, 130).AllyOnTop(130, 130));

        AssertCovers(sent, 142, 130);
        Assert.Single(sent!);
    }

    [Fact]
    public void Nothing_is_kept_from_one_game_to_the_next()
    {
        WalkUnderAlly();
        _d.Reset();

        Assert.Null(_d.Enemies);
        Assert.Empty(See(new MinimapScene().Ally(130, 130))!);
    }

    // ── Melee: under our icon, a sliver of the red ring still showing ───────
    // 125 and 175 units, a melee champion's reach, on minimaps from small to large
    [Theory]
    [InlineData(210, 125)] [InlineData(210, 175)]
    [InlineData(273, 125)] [InlineData(273, 175)]
    [InlineData(340, 125)] [InlineData(340, 175)]
    [InlineData(420, 125)] [InlineData(420, 175)]
    public void An_enemy_in_melee_under_our_icon_is_given_for_as_long_as_the_fight_lasts(int side, int units)
    {
        double off = units / 15000.0 * side;
        for (int k = 0; k < 8; k += 3) // from the right, bottom left and top
        {
            var d = new MinimapDetector();
            double dx = off * Math.Cos(k * Math.PI / 4), dy = off * Math.Sin(k * Math.PI / 4);
            for (int t = 0; t < 20_000; t += TickMs)
            {
                double x = side / 2 + t / 2000, y = side / 2; // the fight drifts
                d.Process(new MinimapScene(side).Enemy(x + dx, y + dy).AllyOnTop(x, y).Rgba, side, side, t);
                Assert.Contains(d.Enemies!, p =>
                {
                    var (sx, sy) = MinimapScene.ToPixel(p, side);
                    return Math.Sqrt(Math.Pow(sx - x - dx, 2) + Math.Pow(sy - y - dy, 2)) <= side * 0.087 / 4;
                });
                Assert.Single(d.Enemies!);
            }
        }
    }

    // A teamfight: five allies in one blob, an enemy under each
    [Fact]
    public void Enemies_under_a_pile_of_five_allies_are_all_covered()
    {
        var s = new MinimapScene();
        (int x, int y) At(int i) => (100 + i * 14, 130 + i % 2 * 9);
        for (int i = 0; i < 5; i++) s.EnemyOnTop(At(i).x + 2, At(i).y + (i % 2 == 0 ? -3 : 3));
        for (int i = 0; i < 5; i++) s.AllyOnTop(At(i).x, At(i).y);

        var sent = See(s);

        for (int i = 0; i < 5; i++) AssertCovers(sent, At(i).x + 2, At(i).y + (i % 2 == 0 ? -3 : 3), px: 11.6); // the server's 640 units
    }

    // Red things beside the ally the enemy vanished against, that must not pass for a sliver of its ring
    public static TheoryData<string> RedNeighbours => new() { "nothing", "minions", "a wave", "a turret", "a turret under the icon" };

    [Theory, MemberData(nameof(RedNeighbours))]
    public void An_enemy_that_vanished_in_melee_is_dropped_after_three_seconds(string beside)
    {
        MinimapScene Red()
        {
            var s = new MinimapScene();
            if (beside == "minions") s.Disc(143, 128, 2, MinimapScene.Red).Disc(142, 135, 2, MinimapScene.Red).Disc(138, 141, 2, MinimapScene.Red);
            if (beside == "a wave") for (int i = 0; i < 7; i++) s.Disc(143, 115 + i * 5, 2, MinimapScene.Red);
            if (beside == "a turret") s.Disc(148, 130, 7, MinimapScene.Red);
            if (beside == "a turret under the icon") s.Disc(137, 130, 7, MinimapScene.Red);
            return s;
        }
        for (int i = 0; i < 10; i++) AssertCovers(See(new MinimapScene().Enemy(132, 130).AllyOnTop(130, 130)), 132, 130);

        double lastSeen = _now;
        while (_now + TickMs - lastSeen <= 3000) AssertCovers(See(Red().AllyOnTop(130, 130)), 130, 130);
        for (int i = 0; i < 80; i++) Assert.Empty(See(Red().AllyOnTop(130, 130))!);
    }
}
