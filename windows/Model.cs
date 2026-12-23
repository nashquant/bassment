using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bassment;

// Enum members are spelled like the Swift raw values: settings.json is the same format on both platforms.
public enum FilterKind { peak, lowShelf, highShelf, lowPass, highPass, bandPass, notch }
public enum Room { off, smallRoom, mediumRoom, largeRoom, mediumChamber, mediumHall, largeHall, plate, cathedral }
public enum OutputKind { headphones, speakers }
public enum SleepSound { pink, brown, rain, ocean, breathe, ambient432, lofi }

public static class Labels
{
    public static string Label(this FilterKind k) => k switch
    {
        FilterKind.peak => "Peak", FilterKind.lowShelf => "Low shelf", FilterKind.highShelf => "High shelf",
        FilterKind.lowPass => "Low pass", FilterKind.highPass => "High pass", FilterKind.bandPass => "Band pass",
        _ => "Notch",
    };
    public static bool HasGain(this FilterKind k) => k is FilterKind.peak or FilterKind.lowShelf or FilterKind.highShelf;
    public static bool HasQ(this FilterKind k) => k is FilterKind.peak or FilterKind.bandPass or FilterKind.notch;

    public static string Label(this Room r) => r switch
    {
        Room.off => "Off", Room.smallRoom => "Small room", Room.mediumRoom => "Medium room", Room.largeRoom => "Large room",
        Room.mediumChamber => "Chamber", Room.mediumHall => "Medium hall", Room.largeHall => "Large hall",
        Room.plate => "Plate", _ => "Cathedral",
    };

    public static string Label(this OutputKind k) => k == OutputKind.headphones ? "Headphones" : "Speakers";

    public static string Label(this SleepSound s) => s switch
    {
        SleepSound.pink => "Pink noise", SleepSound.brown => "Brown noise", SleepSound.rain => "Rain",
        SleepSound.ocean => "Ocean", SleepSound.breathe => "Slow breathing", SleepSound.ambient432 => "432 Hz ambient",
        _ => "Lo-fi",
    };
}

public sealed class Band
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public FilterKind Kind { get; set; } = FilterKind.peak;
    public float Freq { get; set; } = 1000;
    public float Gain { get; set; }
    public float Q { get; set; } = 1;
    public bool On { get; set; } = true;

    public Band() { }
    public Band(FilterKind kind, float freq, float gain = 0, float q = 1) { Kind = kind; Freq = freq; Gain = gain; Q = q; }
    public Band Clone() => new() { Id = Id, Kind = Kind, Freq = Freq, Gain = Gain, Q = Q, On = On };
}

/// A user preset. Built-in presets live in Genres.cs. (Audio Unit plugins saved by the Mac app are ignored here.)
public sealed class Preset
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public float Preamp { get; set; }
    public List<Band> Bands { get; set; } = new();
    public Room Room { get; set; } = Room.off;
    public float RoomMix { get; set; } = 20;
    public bool? AdaptiveBass { get; set; } // lifts lean bass, backs off on loud bass; see bm_adaptive_bass

    public Preset Clone() => new()
    {
        Id = Id, Name = Name, Preamp = Preamp, Bands = Bands.Select(b => b.Clone()).ToList(), Room = Room, RoomMix = RoomMix,
        AdaptiveBass = AdaptiveBass,
    };
}

/// Automatic per-device optimization. The preset and sliders are global (Settings).
public sealed class DeviceProfile
{
    public OutputKind Kind { get; set; } = OutputKind.speakers;
    public List<Band> Correction { get; set; } = new();
    public string CorrectionSource { get; set; } = "";
    public bool CorrectionOn { get; set; }
}

public sealed class Settings
{
    public bool Enabled { get; set; } = true;
    public bool AvoidClipping { get; set; }                 // off: boosts are not compensated
    public string Style { get; set; } = "flat";             // built-in preset id, or "custom:<uuid>"
    public List<string> Favorites { get; set; } = new() { "superBass", "rnb", "dance2", "club", "rock", "rnb2", "vocalBooster" };
    public bool Auto { get; set; }
    public float[]? AutoReference { get; set; }             // learned average balance, see AutoEq
    public int AutoSamples { get; set; }
    public float Bass { get; set; }
    public float Mid { get; set; }
    public float Treble { get; set; }
    public List<Preset> Presets { get; set; } = new();
    public Dictionary<string, DeviceProfile> Devices { get; set; } = new();  // output device id → profile
    public Dictionary<string, float> AppVolumes { get; set; } = new();       // process name → gain 0…1
    public string SleepSound { get; set; } = "brown";
    public float SleepLevel { get; set; } = 0.5f;
    public int SleepMinutes { get; set; } = 60;             // 0 = no timer
    public bool KeepOnTop { get; set; }                     // the main window stays above other windows

    // Windows only.
    public string Theme { get; set; } = "system";           // "system" (follow Windows), "dark" or "light"
    public bool SoundsThroughEq { get; set; }               // the built-in sounds pass the equalizer like any other sound
    public bool LowDelay { get; set; }                      // take the output for Bassment alone (WASAPI exclusive mode)
    public double BufferMs { get; set; }                    // buffer length this machine turned out to need; 0 = not learned yet
    public string Sink { get; set; } = "";                  // pass-through device id; "" = pick automatically
    public string Output { get; set; } = "";                // last real output: recovers the default after a crash

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Bassment");
    public static string FilePath => Path.Combine(Dir, "settings.json");

    public static Settings Parse(string json) => JsonSerializer.Deserialize<Settings>(json, Json) ?? new Settings();
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    // Missing keys keep their defaults, so adding a field never wipes saved settings.
    public static Settings Load()
    {
        try { return Parse(File.ReadAllText(FilePath)); }
        catch { return new Settings(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, ToJson());
        File.Move(tmp, FilePath, true);
    }
}

public static class Log
{
    public static readonly bool Debug = Environment.GetEnvironmentVariable("BASSMENT_DEBUG") != null;
    static readonly object Gate = new();

    public static void Write(string msg)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Settings.Dir);
                var path = Path.Combine(Settings.Dir, "bassment.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}");
            }
        }
        catch { /* logging never breaks audio */ }
    }
}
