namespace LoLProximityChat.Tests.Cv;

// Synthetic minimap frames, ported from LoLProxChat tests/cv/harness/frames.ts and scenes.ts (commit f78993a):
// the colours are the ones the detector's colour test looks for, so frames go through the real mask, blobs and filters.
public sealed class MinimapScene
{
    public const int Size = 273;     // a 1.0-scale minimap on a 1080p screen, as in his harness
    public const int IconDiam = 23;  // what MinimapDetector expects at that size (8.7 %)

    public static readonly (byte r, byte g, byte b) Background = (30, 40, 45);
    public static readonly (byte r, byte g, byte b) Teal = (40, 200, 190);
    public static readonly (byte r, byte g, byte b) Red = (220, 60, 60);
    public static readonly (byte r, byte g, byte b) White = (235, 235, 235);

    public readonly byte[] Rgba;
    private readonly int _side, _diam;

    public MinimapScene(int side = Size)
    {
        (_side, _diam) = (side, (int)(side * 0.087));
        Rgba = new byte[side * side * 4];
        for (int i = 0; i < side * side; i++) Put(i, Background);
    }

    private void Put(int i, (byte r, byte g, byte b) c)
    {
        Rgba[i * 4] = c.r; Rgba[i * 4 + 1] = c.g; Rgba[i * 4 + 2] = c.b; Rgba[i * 4 + 3] = 255;
    }

    public MinimapScene Pixel(double x, double y, (byte, byte, byte) c)
    {
        int px = (int)Math.Round(x), py = (int)Math.Round(y);
        if (px >= 0 && py >= 0 && px < _side && py < _side) Put(py * _side + px, c);
        return this;
    }

    // A champion icon as the detector sees it: the coloured ring round the portrait
    public MinimapScene Ring(double cx, double cy, (byte, byte, byte) c, int diam = IconDiam, int thickness = 1)
    {
        double outer = diam / 2.0, inner = outer - thickness;
        for (int dy = -diam; dy <= diam; dy++)
        for (int dx = -diam; dx <= diam; dx++)
        {
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d <= outer && d > inner) Pixel(cx + dx, cy + dy, c);
        }
        return this;
    }

    public MinimapScene Ally(double x, double y) => Ring(x, y, Teal, _diam);
    public MinimapScene Enemy(double x, double y) => Ring(x, y, Red, _diam);

    // An icon drawn over whatever is under it: its portrait hides that part of the other ring
    public MinimapScene EnemyOnTop(double x, double y) => Disc(x, y, _diam / 2, Background).Enemy(x, y);
    public MinimapScene AllyOnTop(double x, double y) => Disc(x, y, _diam / 2, Background).Ally(x, y);

    // Teal art touching the ring (Gwen's hair): everything but the face and the lower edge
    public MinimapScene TealArt(double cx, double cy, int diam = IconDiam)
    {
        double r = diam / 2.0 - 0.5;
        for (int dy = (int)-r; dy <= (int)Math.Ceiling(r); dy++)
        for (int dx = (int)-r; dx <= (int)Math.Ceiling(r); dx++)
        {
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d <= r && d > r * 0.5 && dy <= r * 0.5) Pixel(cx + dx, cy + dy, Teal);
        }
        return this;
    }

    public MinimapScene Disc(double cx, double cy, int radius, (byte, byte, byte) c)
    {
        for (int dy = -radius; dy <= radius; dy++)
        for (int dx = -radius; dx <= radius; dx++)
            if (dx * dx + dy * dy <= radius * radius) Pixel(cx + dx, cy + dy, c);
        return this;
    }

    public MinimapScene Turret(double x, double y) => Disc(x, y, 8, Teal);

    // A minion wave: small dots that dilation merges into one dense blob
    public MinimapScene Minions(double cx, double cy, int count = 8, (byte, byte, byte)? color = null)
    {
        Disc(cx, cy, 2, color ?? Teal);
        for (int i = 0; i < count; i++)
        {
            double a = i * 2 * Math.PI / count;
            Disc(cx + Math.Cos(a) * 6, cy + Math.Sin(a) * 6, 2, color ?? Teal);
        }
        return this;
    }

    // League's camera viewport: a white rectangle outline
    public MinimapScene Camera(int x, int y, int w, int h)
    {
        for (int i = 0; i < w; i++) { Pixel(x + i, y, White); Pixel(x + i, y + h - 1, White); }
        for (int i = 0; i < h; i++) { Pixel(x, y + i, White); Pixel(x + w - 1, y + i, White); }
        return this;
    }

    // The white trail League draws behind the local champion, starting outside the icon, pointing where it came from
    public MinimapScene Trail(double cx, double cy, double dirX, double dirY, int len = 8)
    {
        double mag = Math.Sqrt(dirX * dirX + dirY * dirY);
        double ux = dirX / mag, uy = dirY / mag, start = IconDiam / 2.0 + 2;
        for (int t = 0; t < len; t++)
        {
            double r = start + t;
            Pixel(cx + ux * r, cy + uy * r, White);
            Pixel(cx + ux * r - uy, cy + uy * r + ux, White);
        }
        return this;
    }

    // The local champion: ring drawn after its trail so the trail cannot erase the border
    public MinimapScene Self(double x, double y, (double x, double y)? trail = null)
    {
        if (trail is { } t) Trail(x, y, t.x, t.y);
        return Ally(x, y);
    }

    // Region pixel -> game units, derived independently of the detector
    public static (float x, float y) ToGame(double px, double py)
        => ((float)(px / Size * 15000), (float)(15000 - py / Size * 15000));

    public static (double x, double y) ToPixel((float x, float y) game, int side = Size)
        => (game.x / 15000.0 * side, (15000 - game.y) / 15000.0 * side);
}
