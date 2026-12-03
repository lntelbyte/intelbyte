using System;
using System.Drawing;
using System.IO;
using System.Text;

internal sealed class GlassThemeDef
{
    public readonly string Id;
    public readonly string Name;
    public readonly Color BgRgb;
    public readonly Color BgBottomRgb;
    public readonly Color GroupRgb;
    public readonly Color Accent;
    public readonly Color Swatch;

    public GlassThemeDef(string id, string name, Color bgRgb, Color bgBottomRgb, Color groupRgb, Color accent, Color swatch)
    {
        Id = id;
        Name = name;
        BgRgb = bgRgb;
        BgBottomRgb = bgBottomRgb;
        GroupRgb = groupRgb;
        Accent = accent;
        Swatch = swatch;
    }
}

internal static class ThemePrefs
{
    public static readonly GlassThemeDef[] Themes = new[]
    {
        new GlassThemeDef("obsidian", "Obsidian", Color.FromArgb(10, 10, 14),  Color.FromArgb(14, 14, 20),  Color.FromArgb(22, 22, 30),  Color.FromArgb(244, 244, 247), Color.FromArgb(228, 228, 236)),
        new GlassThemeDef("midnight", "Midnight", Color.FromArgb(10, 20, 44),  Color.FromArgb(7, 13, 30),   Color.FromArgb(20, 36, 72),  Color.FromArgb(96, 165, 250),  Color.FromArgb(59, 130, 246)),
        new GlassThemeDef("emerald",  "Emerald",  Color.FromArgb(8, 30, 24),   Color.FromArgb(6, 18, 15),   Color.FromArgb(16, 48, 38),  Color.FromArgb(52, 211, 153),  Color.FromArgb(16, 185, 129)),
        new GlassThemeDef("crimson",  "Crimson",  Color.FromArgb(36, 10, 16),  Color.FromArgb(20, 7, 11),   Color.FromArgb(58, 18, 28),  Color.FromArgb(248, 113, 113), Color.FromArgb(239, 68, 68)),
        new GlassThemeDef("violet",   "Violet",   Color.FromArgb(24, 12, 44),  Color.FromArgb(14, 8, 28),   Color.FromArgb(42, 24, 72),  Color.FromArgb(192, 132, 252), Color.FromArgb(168, 85, 247)),
        new GlassThemeDef("amber",    "Amber",    Color.FromArgb(34, 22, 8),   Color.FromArgb(20, 13, 6),   Color.FromArgb(56, 36, 14),  Color.FromArgb(251, 191, 36),  Color.FromArgb(245, 158, 11)),
        new GlassThemeDef("ocean",    "Ocean",    Color.FromArgb(8, 28, 38),   Color.FromArgb(6, 18, 26),   Color.FromArgb(14, 46, 62),  Color.FromArgb(34, 211, 238),  Color.FromArgb(6, 182, 212)),
        new GlassThemeDef("rose",     "Rose",     Color.FromArgb(38, 12, 26),  Color.FromArgb(22, 8, 16),   Color.FromArgb(60, 20, 42),  Color.FromArgb(251, 113, 133), Color.FromArgb(244, 63, 94)),
    };

    private static bool _loaded;
    private static int _themeIndex;
    private static int _opacityPct = 56; // 15..100

    public static int ThemeIndex
    {
        get { EnsureLoaded(); return _themeIndex; }
    }

    public static GlassThemeDef Current
    {
        get { EnsureLoaded(); return Themes[_themeIndex]; }
    }

    public static int OpacityPercent
    {
        get { EnsureLoaded(); return _opacityPct; }
    }

    public static int WindowAlpha(bool active)
    {
        EnsureLoaded();
        var pct = Math.Max(15, Math.Min(100, _opacityPct));
        if (pct >= 100) return 255;
        var a = (int)Math.Round(pct * 2.55);
        if (!active) a = Math.Min(255, a + 12);
        return Math.Max(36, Math.Min(255, a));
    }

    public static Color WindowTint(bool active)
    {
        EnsureLoaded();
        var t = Themes[_themeIndex];
        return Color.FromArgb(WindowAlpha(active), t.BgRgb.R, t.BgRgb.G, t.BgRgb.B);
    }

    public static Color WindowBottomTint(bool active)
    {
        EnsureLoaded();
        var t = Themes[_themeIndex];
        return Color.FromArgb(WindowAlpha(active), t.BgBottomRgb.R, t.BgBottomRgb.G, t.BgBottomRgb.B);
    }

    public static Color GroupFill(bool hot)
    {
        EnsureLoaded();
        var t = Themes[_themeIndex];
        var baseA = hot ? 104 : 68;
        if (_opacityPct >= 90) baseA = hot ? 150 : 110;
        return Color.FromArgb(baseA, t.GroupRgb.R, t.GroupRgb.G, t.GroupRgb.B);
    }

    public static Color AccentColor
    {
        get { EnsureLoaded(); return Themes[_themeIndex].Accent; }
    }

    public static Color BorderTint(int alpha)
    {
        EnsureLoaded();
        if (_themeIndex == 0) return Color.FromArgb(alpha, 255, 255, 255);
        var ac = Themes[_themeIndex].Accent;
        return Color.FromArgb(alpha, ac.R, ac.G, ac.B);
    }

    public static void SetTheme(int index)
    {
        EnsureLoaded();
        if (index < 0 || index >= Themes.Length) index = 0;
        if (_themeIndex == index) return;
        _themeIndex = index;
        Save();
    }

    public static void SetOpacity(int pct)
    {
        EnsureLoaded();
        var clamped = Math.Max(15, Math.Min(100, pct));
        if (_opacityPct == clamped) return;
        _opacityPct = clamped;
        Save();
    }

    private static string PrefsPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(Path.Combine(appData, "intelbyte"), "theme.txt");
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var path = PrefsPath();
            if (!File.Exists(path)) return;
            var lines = File.ReadAllLines(path, Encoding.UTF8);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.StartsWith("theme=", StringComparison.OrdinalIgnoreCase))
                {
                    var id = line.Substring(6).Trim();
                    for (var j = 0; j < Themes.Length; j++)
                        if (string.Equals(Themes[j].Id, id, StringComparison.OrdinalIgnoreCase))
                            _themeIndex = j;
                }
                else if (line.StartsWith("opacity=", StringComparison.OrdinalIgnoreCase))
                {
                    int val;
                    if (int.TryParse(line.Substring(8).Trim(), out val))
                        _opacityPct = Math.Max(15, Math.Min(100, val));
                }
            }
        }
        catch { }
    }

    private static void Save()
    {
        try
        {
            var path = PrefsPath();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            var content = "theme=" + Themes[_themeIndex].Id + "\nopacity=" + _opacityPct + "\n";
            File.WriteAllText(path, content, Encoding.UTF8);
        }
        catch { }
    }
}
