using System.Globalization;
using System.Text.Json;

namespace LoLProximityChat.Core.Services
{
    // League's minimap settings ([HUD] of Game.cfg): MinimapScale is 0–3 (slider 0–100), FlipMiniMap=1 puts it on the left
    public record MinimapLayout(float Scale, bool Flip)
    {
        public static readonly MinimapLayout Default = new(1f, false);

        // Linear fit of minimaps measured by other projects (see NOTES2 Findings, #22): ~0.19 h at scale 0, ~0.385 h at scale 3
        private const float SideAtZero = 0.19f, SidePerScale = 0.065f, Inset = 0.007f;

        public (int X, int Y, int Size) Region(int windowX, int windowY, int windowW, int windowH)
        {
            int size  = (int)Math.Round(windowH * (SideAtZero + SidePerScale * Math.Clamp(Scale, 0f, 3f)));
            int inset = (int)Math.Round(windowH * Inset);
            int x     = Flip ? inset : windowW - inset - size;
            return (windowX + x, windowY + windowH - inset - size, size);
        }

        // The "Minimap scale" slider value League's options show (0–100)
        public int SliderSize => (int)Math.Round(Scale / 0.03f);

        public static MinimapLayout? FromPersistedSettings(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var settings = doc.RootElement.GetProperty("files").EnumerateArray()
                    .Where(f => f.GetProperty("name").GetString() == "Game.cfg")
                    .SelectMany(f => f.GetProperty("sections").EnumerateArray())
                    .Where(s => s.GetProperty("name").GetString() == "HUD")
                    .SelectMany(s => s.GetProperty("settings").EnumerateArray())
                    .ToDictionary(s => s.GetProperty("name").GetString()!, s => s.GetProperty("value").GetString());

                var scale = settings.TryGetValue("MinimapScale", out var v)
                    && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : Default.Scale;
                return new MinimapLayout(scale, settings.TryGetValue("FlipMiniMap", out var f) && f == "1");
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
            {
                return null;
            }
        }

        // League's install folder as the client reports it (LobbyPoller), when no game runs to tell us
        public static string? InstallDirectory;

        // Config/ sits next to the Game/ folder holding "League of Legends.exe"
        public static MinimapLayout? Load()
        {
            try
            {
                var game = System.Diagnostics.Process.GetProcessesByName("League of Legends").FirstOrDefault();
                var exe = game != null ? ProcessPath.Of(game) : null;
                var root = exe != null ? Path.GetDirectoryName(Path.GetDirectoryName(exe))!
                         : InstallDirectory ?? @"C:\Riot Games\League of Legends";
                var path = Path.Combine(root, "Config", "PersistedSettings.json");
                return File.Exists(path) ? FromPersistedSettings(File.ReadAllText(path)) : null;
            }
            catch (Exception) { return null; } // process access denied or file locked: caller falls back
        }
    }
}
