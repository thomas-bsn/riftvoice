using LoLProximityChat.Core.Models;
using LoLProximityChat.Core.Services;

public class CaptureBundleTests
{
    [Fact]
    public void Folder_is_room_and_local_start_time_with_unsafe_characters_replaced()
    {
        Assert.Equal("ab_c_d_2026-12-18_21-05-09", CaptureBundle.FolderName("ab/c:d", new DateTime(2026, 12, 18, 21, 5, 9)));
    }
}

public class CaptureBundleTagTests
{
    [Theory]
    [InlineData(187.44, "03-07.4")]
    [InlineData(0, "00-00.0")]
    [InlineData(-3, "00-00.0")]
    [InlineData(3725.0, "62-05.0")]
    public void Elapsed_tag_is_minutes_and_tenths_of_seconds_sortable(double seconds, string tag)
        => Assert.Equal(tag, CaptureBundle.ElapsedTag(seconds));
}

public class CaptureBundleRosterTests
{
    private static PlayerInfo P(string name, string raw, int skin, string team, bool local = false) =>
        new() { RiotId = name, ChampionName = "display", RawChampionName = raw, SkinId = skin, Team = team, IsLocalPlayer = local };

    private static readonly List<PlayerInfo> Players =
    [
        P("Me#EUW", "game_character_displayname_MonkeyKing", 3, "ORDER", local: true),
        P("Mate#EUW", "game_character_displayname_Ahri", 0, "ORDER"),
        P("Foe#EUW", "game_character_displayname_Garen", 7, "CHAOS"),
    ];

    // The regexes of LoLProxChat's scripts/make-game-fixtures.py (roster()), commit f78993a
    [Fact]
    public void Log_lines_give_lolproxchat_fixture_script_the_own_team_and_skins()
    {
        var log = string.Join("\n", CaptureBundle.RosterLog(Players));

        Assert.Equal("MonkeyKing", System.Text.RegularExpressions.Regex.Match(log, "Local champion: (.+?) →").Groups[1].Value);
        Assert.Equal(["Ahri"], System.Text.RegularExpressions.Regex.Matches(log, @"Peer joined: .+? \(ALLY, (.+?)\)").Select(m => m.Groups[1].Value));
        var skins = System.Text.RegularExpressions.Regex.Match(log, @"\[Skins\] Teammate icons: (.*)").Groups[1].Value.Split("; ");
        Assert.Equal(["MonkeyKing skin 3 (Me#EUW)", "Ahri skin 0 (Mate#EUW)"], skins);
    }

    [Fact]
    public void Champion_key_falls_back_to_the_display_name_without_a_raw_name()
        => Assert.Equal("Wukong", CaptureBundle.ChampionKey(new PlayerInfo { ChampionName = "Wukong" }));
}

public class CaptureBudgetTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 21, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_frame_is_due_once_per_interval()
    {
        var budget = new CaptureBudget(TimeSpan.FromSeconds(1), maxBytes: 1000);

        Assert.True(budget.Due(T0, stateChanged: false));
        Assert.False(budget.Due(T0.AddMilliseconds(500), stateChanged: false));
        Assert.True(budget.Due(T0.AddMilliseconds(1000), stateChanged: false));
    }

    [Fact]
    public void A_tracker_state_change_is_due_at_once()
    {
        var budget = new CaptureBudget(TimeSpan.FromSeconds(1), maxBytes: 1000);
        budget.Due(T0, false);

        Assert.True(budget.Due(T0.AddMilliseconds(200), stateChanged: true));
    }

    [Fact]
    public void Nothing_is_due_past_the_size_cap()
    {
        var budget = new CaptureBudget(TimeSpan.FromSeconds(1), maxBytes: 1000);
        budget.Add(600);
        Assert.True(budget.Due(T0, true));
        budget.Add(400);

        Assert.True(budget.Full);
        Assert.False(budget.Due(T0.AddSeconds(5), true));
    }
}

public class CaptureSampleTests
{
    [Fact]
    public void Sample_is_one_json_line_with_camel_case_fields()
    {
        var line = CaptureBundle.SampleLine(new CaptureSample(
            File: "minimap/03-07.4_periodic.png", Utc: new DateTime(2026, 12, 18, 21, 0, 0, DateTimeKind.Utc), GameTime: 187.4,
            RegionX: 1700, RegionY: 860, RegionSize: 210, State: "Locked", Pixel: [12.5f, 30f], GamePos: [893f, 12857f],
            Scores: new() { ["12,30"] = 0.8f }, Debug: "d", Champion: "Ahri", RawChampion: "game_character_displayname_Ahri",
            Skin: 3, Team: "ORDER", Dead: false));

        Assert.Equal("""{"file":"minimap/03-07.4_periodic.png","utc":"2026-12-18T21:00:00Z","gameTime":187.4,"regionX":1700,"regionY":860,"regionSize":210,"state":"Locked","pixel":[12.5,30],"gamePos":[893,12857],"scores":{"12,30":0.8},"debug":"d","champion":"Ahri","rawChampion":"game_character_displayname_Ahri","skin":3,"team":"ORDER","dead":false}""", line);
    }
}

public class CaptureEnemiesTests
{
    [Fact]
    public void Each_list_is_one_json_line_with_its_time_and_whether_it_was_sent()
        => Assert.Equal("""{"utc":"2026-12-18T21:00:00Z","gameTime":187.4,"sent":false,"enemies":[[1000,2000],[3,4]]}""",
            CaptureBundle.EnemiesLine(new DateTime(2026, 12, 18, 21, 0, 0, DateTimeKind.Utc), 187.4, sent: false, [(1000f, 2000f), (3f, 4f)]));
}

public class CaptureFolderCapTests
{
    [Fact]
    public void Oldest_zips_go_once_the_folder_is_over_the_cap_and_the_newest_always_stays()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            void Zip(string name, int bytes, int daysAgo)
            {
                var path = Path.Combine(root, name);
                File.WriteAllBytes(path, new byte[bytes]);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysAgo));
            }
            Zip("TEST_old.zip", 400, 3);
            Zip("B_mid.zip", 400, 2);
            Zip("A_new.zip", 400, 1);           // newest, whatever its name
            Zip("huge_today.zip", 2000, 0);     // newest of all, over the cap alone: still kept
            Directory.CreateDirectory(Path.Combine(root, "TEST_recording"));   // a game being recorded: not a zip, untouched

            CaptureBundle.CapFolder(root, maxBytes: 1000, recording: Path.Combine(root, "TEST_recording"));

            Assert.Equal(["huge_today.zip"], Directory.GetFiles(root).Select(Path.GetFileName).ToArray());
            Assert.True(Directory.Exists(Path.Combine(root, "TEST_recording")));

            Zip("next.zip", 10, -1);
            Zip("older.zip", 10, 5);
            CaptureBundle.CapFolder(root, maxBytes: 5000);
            Assert.Equal(3, Directory.GetFiles(root).Length);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
    [Fact]
    public void Leftover_unzipped_games_count_and_go_too_but_never_the_one_being_recorded()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            void Game(string name, int bytes, int daysAgo)
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, name, "minimap")).FullName;
                var path = Path.Combine(dir, "00-01.0_periodic.png");
                File.WriteAllBytes(path, new byte[bytes]);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysAgo));
            }
            Game("TEST_crashed", 600, 2);       // app crashed mid-game: never zipped
            File.WriteAllBytes(Path.Combine(root, "TEST_new.zip"), new byte[600]);
            File.SetLastWriteTimeUtc(Path.Combine(root, "TEST_new.zip"), DateTime.UtcNow.AddDays(-1));
            Game("TEST_recording", 5000, 0);    // the game being recorded: never counted, never deleted

            CaptureBundle.CapFolder(root, maxBytes: 1000, recording: Path.Combine(root, "TEST_recording"));

            Assert.False(Directory.Exists(Path.Combine(root, "TEST_crashed")));
            Assert.True(File.Exists(Path.Combine(root, "TEST_new.zip")));
            Assert.True(Directory.Exists(Path.Combine(root, "TEST_recording")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
