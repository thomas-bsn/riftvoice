using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using LoLProximityChat.Core.Models;

namespace LoLProximityChat.Core.Services
{
    // One saved minimap frame: what the tracker saw, what it made of it, and what the live API said then.
    // Pixel = icon centre in region pixels; GamePos = the position sent (null = nothing sent); Scores = classifier, "cx,cy" -> 0..1.
    public record CaptureSample(
        string File, DateTime Utc, double GameTime,
        int RegionX, int RegionY, int RegionSize,
        string State, float[]? Pixel, float[]? GamePos, Dictionary<string, float> Scores, string Debug,
        string Champion, string RawChampion, int Skin, string Team, bool Dead);

    // The Windows-free half of CaptureRecorder (#50, #39, #52). Layout ported from LoLProxChat's per-game
    // debug bundle (src/services/debug-bundle.ts, commit f78993a): minimap/<elapsed>_<tag>.png plus lolproxchat.log,
    // so its scripts/make-game-fixtures.py reads our zips as they are. samples.jsonl, enemies.jsonl and roster.json are ours.
    public static class CaptureBundle
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        // "<room>_2026-12-18_21-05-09", local time; only [A-Za-z0-9._-] so it is a safe folder name
        public static string FolderName(string room, DateTime localStart) =>
            Regex.Replace(room, "[^A-Za-z0-9._-]", "_") + "_" + localStart.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);

        // "03-07.4": game time as minutes and seconds, sortable (elapsedTag in debug-bundle.ts)
        public static string ElapsedTag(double seconds)
        {
            var tenths = (long)Math.Round(Math.Max(0, seconds) * 10);
            return FormattableString.Invariant($"{tenths / 600:00}-{(tenths % 600) / 10.0:00.0}");
        }

        // Data Dragon key ("MonkeyKing"), which is also Community Dragon's folder; the display name if League gave no raw name
        public static string ChampionKey(PlayerInfo p) =>
            p.RawChampionName != "" ? p.RawChampionName[(p.RawChampionName.LastIndexOf('_') + 1)..] : p.ChampionName;

        // The lines LoLProxChat's log holds and make-game-fixtures.py reads (roster()): local champion, ALLY peers, skins.
        // Here the whole roster comes from the live API, so every teammate is a "peer", with or without Rift Voice.
        public static IEnumerable<string> RosterLog(IReadOnlyList<PlayerInfo> players)
        {
            var me = players.FirstOrDefault(p => p.IsLocalPlayer);
            if (me != null) yield return $"Local champion: {ChampionKey(me)} → skin {me.SkinId}, {me.Team}";
            foreach (var p in players.Where(p => p != me))
                yield return $"Peer joined: {p.Name} ({(me != null && p.Team == me.Team ? "ALLY" : "ENEMY")}, {ChampionKey(p)})";
            var team = players.Where(p => me != null && p.Team == me.Team);
            yield return "[Skins] Teammate icons: " + string.Join("; ", team.Select(p => $"{ChampionKey(p)} skin {p.SkinId} ({p.Name})"));
        }

        public static string SampleLine(CaptureSample s) => JsonSerializer.Serialize(s, Json);

        // enemies.jsonl: the enemy icons of every tracker pass, [x, y] in game units, to measure voices cut by mistake (#72)
        public static string EnemiesLine(DateTime utc, double gameTime, bool sent, IEnumerable<(float x, float y)> icons) =>
            JsonSerializer.Serialize(new { utc, gameTime, sent, enemies = icons.Select(e => new[] { e.x, e.y }) }, Json);

        // Players leave recording on: past maxBytes of games in the folder, deletes the oldest. The newest always stays.
        // A game is a zip, or a folder left unzipped by a crash mid-game; `recording` (the game in progress) is never touched.
        public static void CapFolder(string root, long maxBytes, string? recording = null)
        {
            var dir = new DirectoryInfo(root);
            var skip = recording == null ? null : Path.GetFullPath(recording).TrimEnd(Path.DirectorySeparatorChar);
            var zips = dir.GetFiles("*.zip").Select(f => ((FileSystemInfo)f, f.Length, f.LastWriteTimeUtc));
            var folders = dir.GetDirectories().Where(d => Path.GetFullPath(d.FullName) != skip).Select(d =>
            {
                var files = d.GetFiles("*", SearchOption.AllDirectories);
                return ((FileSystemInfo)d, files.Sum(f => f.Length), files.Select(f => f.LastWriteTimeUtc).DefaultIfEmpty(d.LastWriteTimeUtc).Max());
            });
            long total = 0;
            foreach (var (game, bytes, _) in zips.Concat(folders).OrderByDescending(g => g.Item3))
                if ((total += bytes) > maxBytes && total != bytes)
                {
                    if (game is DirectoryInfo d) d.Delete(recursive: true); else game.Delete();
                }
        }
    }

    // When to save a frame: every `every`, at once when the tracker's state changes, never past `maxBytes` on disk
    public sealed class CaptureBudget(TimeSpan every, long maxBytes)
    {
        private DateTime _last = DateTime.MinValue;
        public long Bytes { get; private set; }
        public bool Full => Bytes >= maxBytes;

        public bool Due(DateTime now, bool stateChanged)
        {
            if (Full || (!stateChanged && now - _last < every)) return false;
            _last = now;
            return true;
        }

        public void Add(long bytes) => Bytes += bytes;
    }
}
