using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Bassment;

/// Built-in one-click presets on a 10-band graphic EQ (peak bands, 0.5 octave wide).
public sealed record Genre(string Id, string Name, float[] Gains)
{
    public static readonly float[] Freqs = { 32, 64, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
    public const float GraphicQ = 2.87f; // = 0.5 octave

    public static List<Band> GraphicBands(IReadOnlyList<float> gains) =>
        Freqs.Select((f, i) => new Band(FilterKind.peak, f, gains[i], GraphicQ)).ToList();

    /// Bass/Mid/Treble map onto the 10 bands: 3 low, 4 mid, 3 high.
    public static float[] BasicOffsets(float bass, float mid, float treble) =>
        new[] { bass, bass, bass, mid, mid, mid, mid, treble, treble, treble };

    public static Genre? Find(string id) => All.FirstOrDefault(g => g.Id == id);

    // Third-party preset values: see NOTICE. Blues, Funk and Sleep are ours.
    public static readonly Genre[] All =
    {
        new("flat", "Flat", new float[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }),
        new("bassBooster", "Bass Booster", new[] { 11, 8.5f, 7, 5, 2.5f, 0, 0, 0, 0, 0 }),
        new("acoustic", "Acoustic", new[] { -8.3f, 9.8f, -15.68f, 2.1f, 18.22f, 3.5f, 7, 8.2f, 7.1f, 4.3f }),
        new("blues", "Blues", new float[] { 5, 4, 3, 3, 1, 1, 3, 3, 3, 2 }),
        new("classic", "Classical", new[] { 9.5f, 7.5f, 6, 5, -3, -3, 0, 4.5f, 6.5f, 7.5f }),
        new("dance", "Dance", new[] { 7.14f, 13.1f, 9.98f, 0, 3.84f, 7.3f, 10.3f, 9.08f, 7.18f, 0 }),
        new("deep", "Deep", new[] { 9.9f, 7.1f, 3.5f, 2, 5.7f, 5, 2.9f, -4.3f, -7.1f, -9.2f }),
        new("electronic", "Electronic", new[] { 8.5f, 7.6f, 2.4f, 0, -4.3f, 4.5f, 1.7f, 2.5f, 7.9f, 9.6f }),
        new("funk", "Funk", new float[] { 10, 9, 6, 2, -2, -1, 2, 3, 2, 1 }),
        new("hipHop", "Hip-Hop", new[] { 10, 8.5f, 3, 6, -2, -2, 3, -1, 4, 6 }),
        new("jazz", "Jazz", new[] { 8, 6, 3, 4.5f, -3, -3, 0, 3, 6, 7.5f }),
        new("latin", "Latin", new float[] { 9, 6, 0, 0, -3, -3, -3, 0, 6, 9 }),
        new("loudness", "Loudness", new float[] { 12, 8, 0, 0, -4, 0, -2, -10, 10, 2 }),
        new("lounge", "Lounge", new float[] { -6, -3, -1, 3, 8, 5, 0, -3, 4, 2 }),
        new("piano", "Piano", new float[] { 6, 4, 0, 5, 6, 3, 7, 9, 6, 7 }),
        new("pop", "Pop", new float[] { -3, -2, 0, 4, 8, 8, 4, 0, -2, -3 }),
        new("rnb", "R&B", new[] { 5.24f, 13.84f, 11.3f, 2.66f, -4.38f, -3, 4.64f, 5.3f, 6, 7.5f }),
        new("rock", "Rock", new float[] { 10, 8, 6, 3, -1, -2, 1, 5, 7, 9 }),
        new("smallSpeakers", "Small Speakers", new[] { 11, 8.5f, 7, 5, 2.5f, 0, -2.5f, -5, -7, -8.5f }),
        // Warm and soft for sleep audio: gentle low end, highs rolled off so hiss and sibilance fade back.
        new("sleep", "Sleep", new[] { 5, 4.5f, 3.5f, 1.5f, 0, -1, -3, -5, -7, -9 }),
        new("spokenWord", "Spoken Word", new[] { -6.92f, -0.94f, 0, 1.38f, 6.92f, 9.22f, 9.68f, 8.56f, 5.08f, 0 }),
        new("vocalBooster", "Vocal Booster", new[] { -3, -6, -6, 3, 7.5f, 7.5f, 6, 3, 0, -3 }),
        new("trebleBooster", "Treble Booster", new[] { 0, 0, 0, 0, 0, 2.5f, 5, 7, 8.5f, 11 }),
        new("bassReducer", "Bass Reducer", new[] { -11, -8.5f, -7, -5, -2.5f, 0, 0, 0, 0, 0 }),
        new("trebleReducer", "Treble Reducer", new[] { 0, 0, 0, 0, 0, -2.5f, -5, -7, -8.5f, -11 }),
    };
}

public sealed record KnownCorrection(string Match, string Source, string Text);

/// Headphone correction (AutoEQ).
public static class AutoEqFile
{
    /// Parses an AutoEQ "ParametricEQ.txt". The file's own preamp is ignored.
    public static List<Band> Parse(string text)
    {
        var bands = new List<Band>();
        foreach (var line in text.Split('\n', '\r'))
        {
            var t = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int on = Array.IndexOf(t, "ON");
            if (t.Length == 0 || t[0] != "Filter" || on < 0 || on + 1 >= t.Length) continue;
            float? Num(string key)
            {
                int i = Array.IndexOf(t, key);
                return i >= 0 && i + 1 < t.Length
                       && float.TryParse(t[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
            }
            FilterKind? kind = t[on + 1] switch
            {
                "PK" => FilterKind.peak,
                "LS" or "LSC" => FilterKind.lowShelf,
                "HS" or "HSC" => FilterKind.highShelf,
                "LP" or "LPQ" => FilterKind.lowPass,
                "HP" or "HPQ" => FilterKind.highPass,
                "NO" => FilterKind.notch,
                "BP" => FilterKind.bandPass,
                _ => null,
            };
            if (kind is not { } k || Num("Fc") is not { } fc) continue;
            bands.Add(new Band(k, fc, Num("Gain") ?? 0, Num("Q") ?? 0.71f));
        }
        return bands;
    }

    /// Applied the first time an output whose name contains `Match` shows up.
    public static readonly KnownCorrection[] Known =
    {
        // Source: AutoEq results/DHRME/in-ear.
        new("Powerbeats Pro", "AutoEQ · Powerbeats Pro 2 (DHRME)", @"
Filter 1: ON LSC Fc 105 Hz Gain 0.0 dB Q 0.70
Filter 2: ON PK Fc 9465 Hz Gain 5.8 dB Q 3.34
Filter 3: ON PK Fc 329 Hz Gain 2.0 dB Q 0.40
Filter 4: ON PK Fc 2539 Hz Gain -3.3 dB Q 2.64
Filter 5: ON PK Fc 1146 Hz Gain -2.0 dB Q 0.87
Filter 6: ON HSC Fc 10000 Hz Gain 2.8 dB Q 0.70
Filter 7: ON PK Fc 5858 Hz Gain -2.4 dB Q 2.73
Filter 8: ON PK Fc 4226 Hz Gain 1.9 dB Q 3.69
Filter 9: ON PK Fc 50 Hz Gain -0.7 dB Q 2.29
Filter 10: ON PK Fc 85 Hz Gain 0.4 dB Q 1.88
"),
    };
}
