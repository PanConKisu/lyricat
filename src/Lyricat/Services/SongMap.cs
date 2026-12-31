using System.Text.Json;

namespace LyricsStatus.Services;

// How loud each half second of a song was. The next time it plays, the mascot can look ahead.
public static class SongMap
{
    const int Songs = 150, Slots = 1200;
    static Dictionary<string, byte[]>? _all;
    static bool _changed;
    static string Store => Path.Combine(Paths.Data, "songmaps.json");

    static Dictionary<string, byte[]> All()
    {
        if (_all is not null) return _all;
        try { _all = JsonSerializer.Deserialize<Dictionary<string, byte[]>>(File.ReadAllText(Store)); }
        catch (Exception) { }
        return _all ??= [];
    }

    public static void Record(string song, double position, double level)
    {
        var slot = (int)(position * 2);
        if (slot < 0 || slot >= Slots) return;
        var all = All();
        if (!all.TryGetValue(song, out var map))
        {
            while (all.Count >= Songs) all.Remove(all.Keys.First());
            all[song] = map = new byte[Slots];
        }
        var value = (byte)Math.Clamp(level * 255, 1, 255);
        if (map[slot] == value) return;
        map[slot] = value;
        _changed = true;
    }

    // The loudest part in the next moment, or null if this place was never heard.
    public static double? Ahead(string song, double position, double seconds)
    {
        if (!All().TryGetValue(song, out var map)) return null;
        var from = Math.Max(0, (int)((position + 0.25) * 2));
        var to = Math.Min(Slots - 1, (int)((position + seconds) * 2));
        var loudest = 0;
        for (var i = from; i <= to; i++) loudest = Math.Max(loudest, map[i]);
        return loudest == 0 ? null : loudest / 255.0;
    }

    public static void Save()
    {
        if (!_changed || _all is null) return;
        _changed = false;
        try { File.WriteAllText(Store, JsonSerializer.Serialize(_all)); } catch (Exception) { }
    }
}
