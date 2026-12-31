namespace LyricsStatus.Services;

public enum Particle { Snow, Sakura, Stars, Leaves, Bats, Hearts, Flowers }

public static class Seasons
{
    public static Particle ParticleFor(DateTime d) => (d.Month, d.Day) switch
    {
        (10, >= 25) => Particle.Bats,
        (2, 14) => Particle.Hearts,
        (3, 8) => Particle.Flowers,
        (12 or 1 or 2, _) => Particle.Snow,
        (>= 3 and <= 5, _) => Particle.Sakura,
        (>= 6 and <= 8, _) => Particle.Stars,
        _ => Particle.Leaves,
    };

    // Three colors for the aurora, as 0xRRGGBB.
    public static int[] AuroraFor(DateTime d) => (d.Month, d.Day) switch
    {
        (12, >= 24) or (1, <= 7) => [0xE0455E, 0x1FBF75, 0xFFC857],
        (10, >= 25) => [0xFF7A18, 0x8B3FE0, 0x4CD964],
        (2, 14) or (3, 8) => [0xFF5C8A, 0xFF9EC4, 0xB86BFF],
        (12 or 1 or 2, _) => [0x6C8CFF, 0x4FD8E8, 0x9B6BFF],
        (>= 3 and <= 5, _) => [0xFF8FC1, 0x5FE0A8, 0xB99BFF],
        (>= 6 and <= 8, _) => [0x00C8BE, 0xFFC247, 0xFF6F61],
        _ => [0xF2994A, 0xC0503C, 0x8E5BA8],
    };

    public static string? Greeting(DateTime d) => (d.Month, d.Day) switch
    {
        (12, >= 24 and <= 26) => "Merry Christmas!",
        (12, 31) => "Almost New Year!",
        (1, <= 7) => "Happy New Year!",
        (10, >= 25) => "Boo! Happy Halloween",
        (2, 14) => "Happy Valentine's Day",
        (3, 8) => "Happy March 8th!",
        _ => null,
    };

    public static string PetSymbol(DateTime d) => ParticleFor(d) switch
    {
        Particle.Snow => "❄",
        Particle.Sakura or Particle.Flowers => "✿",
        Particle.Stars => "★",
        _ => "♥",
    };
}

public static class Karaoke
{
    // "Down Down Down (Down Down)" -> the lead voice and the one in brackets.
    public static (string Main, string Backing) Split(string line)
    {
        var main = new System.Text.StringBuilder();
        var backing = new System.Text.StringBuilder();
        var depth = 0;
        foreach (var c in line)
        {
            if (c is '(' or '（') { depth++; backing.Append(' '); }
            else if (c is ')' or '）') depth = Math.Max(0, depth - 1);
            else (depth > 0 ? backing : main).Append(c);
        }
        static string Tidy(System.Text.StringBuilder b) => string.Join(' ', b.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var (lead, second) = (Tidy(main), Tidy(backing));
        // A line that is all in brackets is just the line.
        return lead.Trim('-', '–', ',', ' ').Length == 0 ? (second.Length > 0 ? second : lead, "") : (lead, second);
    }

    // Which line is sung at this moment and how much of it, going by line times only.
    public static (int Index, double Fill) At(IReadOnlyList<LyricLine> lines, double position)
    {
        var i = -1;
        while (i + 1 < lines.Count && lines[i + 1].Time <= position) i++;
        if (i < 0) return (-1, 0);

        // A long gap after a short line is music, not very slow singing.
        var natural = Math.Clamp(lines[i].Text.Length * 0.09 + 1, 1.5, 12);
        var gap = i + 1 < lines.Count ? lines[i + 1].Time - lines[i].Time : natural;
        var length = Math.Max(0.3, Math.Min(gap * 0.95, natural));
        return (i, Math.Clamp((position - lines[i].Time) / length, 0, 1));
    }
}

public static class LyricsPicker
{
    static int Sung(IReadOnlyList<LyricLine> lines) => lines.Count(l => !Engine.IsInstrumental(l.Text));

    public static bool NeedsSecondOpinion(IReadOnlyList<LyricLine> lines, int durationMs) =>
        lines.Count == 0 || (durationMs > 90_000 && Sung(lines) < 8);

    public static bool PreferSecond(IReadOnlyList<LyricLine> first, IReadOnlyList<LyricLine> second) =>
        second.Count > 0 && Sung(second) > Sung(first) * 1.5;
}
