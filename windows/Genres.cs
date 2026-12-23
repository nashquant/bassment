using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Bassment;

/// The built-in presets: data shared with the macOS app (core\presets.json, packed into the exe).
public sealed class PresetData
{
    public sealed class GraphicEq
    {
        public float[] Freqs { get; set; } = Array.Empty<float>();
        public float Q { get; set; }
    }

    public sealed class Correction
    {
        public string Match { get; set; } = "";   // part of the output device's name
        public string Source { get; set; } = "";
        public string[] Filters { get; set; } = Array.Empty<string>(); // lines of an AutoEQ ParametricEQ.txt
    }

    public GraphicEq Graphic { get; set; } = new();
    public Genre[] Genres { get; set; } = Array.Empty<Genre>();
    public Correction[] Corrections { get; set; } = Array.Empty<Correction>();

    public static readonly PresetData Shared = Load();

    static PresetData Load()
    {
        using var stream = typeof(PresetData).Assembly.GetManifestResourceStream("presets.json")
                           ?? throw new InvalidOperationException("presets.json is missing from the build");
        return JsonSerializer.Deserialize<PresetData>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new InvalidDataException("presets.json is empty");
    }
}

/// Built-in one-click presets: Gains on a 10-band graphic EQ (peak bands, 0.5 octave wide), or Filters (AutoEQ lines).
/// Hidden: left out of the preset grid, still works for whoever saved it.
/// Voice: needs the voice model, which only the Mac app runs, so these presets are left out of the grid here too.
public sealed record Genre(string Id, string Name, float[]? Gains = null, string[]? Filters = null, float Preamp = 0,
                           float? Voice = null, bool Hidden = false, bool AdaptiveBass = false)
{
    public static float[] Freqs => PresetData.Shared.Graphic.Freqs;
    public static float GraphicQ => PresetData.Shared.Graphic.Q;
    public static Genre[] All => PresetData.Shared.Genres;

    // On the Mac, Vocal Only took the place of Warm Vocals; here there is no voice split, so Warm Vocals stays.
    public bool Listed => Voice == null && (!Hidden || Id == "vocalBooster");

    public List<Band> Bands => Filters == null ? new() : AutoEqFile.Parse(string.Join("\n", Filters));

    public static List<Band> GraphicBands(IReadOnlyList<float> gains) =>
        Freqs.Select((f, i) => new Band(FilterKind.peak, f, gains[i], GraphicQ)).ToList();

    /// Bass/Mid/Treble map onto the 10 bands: 3 low, 4 mid, 3 high.
    public static float[] BasicOffsets(float bass, float mid, float treble) =>
        new[] { bass, bass, bass, mid, mid, mid, mid, treble, treble, treble };

    public static Genre? Find(string id) => All.FirstOrDefault(g => g.Id == id);
}

public sealed record KnownCorrection(string Match, string Source, string Text);

/// Headphone correction (AutoEQ).
public static class AutoEqFile
{
    /// Parses an AutoEQ "ParametricEQ.txt" (the shared core does it). The file's own preamp is ignored.
    public static List<Band> Parse(string text)
    {
        var raw = new Core.BmBand[Curve.MaxBands];
        int n = Core.bm_parse_autoeq(text, raw, raw.Length);
        return raw.Take(n).Select(b => b.ToBand()).ToList();
    }

    /// Applied the first time an output whose name contains `Match` shows up.
    public static readonly KnownCorrection[] Known =
        PresetData.Shared.Corrections.Select(c => new KnownCorrection(c.Match, c.Source, string.Join("\n", c.Filters))).ToArray();
}
