using System;
using System.Runtime.InteropServices;

namespace Bassment;

/// The shared C core (..\core, built into bassment_core.dll): the arithmetic that is the same in the
/// macOS and Windows apps. See core\include\bassment_core.h for what each function does.
static class Core
{
    const string Lib = "bassment_core";

    [StructLayout(LayoutKind.Sequential)]
    public struct BmBand
    {
        public int Kind;
        public float Freq, Gain, Q;
        public int On;

        public BmBand(Band b) { Kind = (int)b.Kind; Freq = b.Freq; Gain = b.Gain; Q = b.Q; On = b.On ? 1 : 0; }
        public Band ToBand() => new((FilterKind)Kind, Freq, Gain, Q) { On = On != 0 };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BmAuto
    {
        public float ShortLow, ShortHigh, ReferenceLow, ReferenceHigh;
        public int HasShort, HasReference, Samples;
        public float Bass, Treble;
    }

    public const float AutoLimit = 6; // BM_AUTO_LIMIT

    [DllImport(Lib)] public static extern void bm_biquad(in BmBand band, double fs, [Out] double[] out5);
    [DllImport(Lib)] public static extern double bm_response_db(BmBand[] bands, int n, float preamp, double f, double fs);
    [DllImport(Lib)] public static extern float bm_auto_preamp(BmBand[] bands, int n);

    [DllImport(Lib)] public static extern IntPtr bm_eq_new(double fs);
    [DllImport(Lib)] public static extern void bm_eq_free(IntPtr eq);
    [DllImport(Lib)] public static extern void bm_eq_set(IntPtr eq, BmBand[] bands, int n, float preamp);
    [DllImport(Lib)] public static extern void bm_eq_process(IntPtr eq, [In, Out] float[] left, [In, Out] float[] right, int frames);
    [DllImport(Lib)] public static extern IntPtr bm_adaptive_bass_new(double fs);
    [DllImport(Lib)] public static extern void bm_adaptive_bass_free(IntPtr bass);
    [DllImport(Lib)] public static extern void bm_adaptive_bass_set(IntPtr bass, int on);
    [DllImport(Lib)] public static extern void bm_adaptive_bass_process(IntPtr bass, [In, Out] float[] left, [In, Out] float[] right, int frames);

    [DllImport(Lib)] public static extern int bm_parse_autoeq([MarshalAs(UnmanagedType.LPUTF8Str)] string text, [Out] BmBand[] bands, int max);
    [DllImport(Lib)] public static extern int bm_balance(float[] mags, int bins, double fs, out float low, out float high);
    [DllImport(Lib)] public static extern void bm_auto_update(ref BmAuto state, float low, float high, float dt);

    [DllImport(Lib)] public static extern IntPtr bm_sound_new(float sampleRate);
    [DllImport(Lib)] public static extern void bm_sound_free(IntPtr sound);
    [DllImport(Lib)] public static extern void bm_sound_set_kind(IntPtr sound, int kind);
    [DllImport(Lib)] public static extern void bm_sound_set_volume(IntPtr sound, float volume);
    [DllImport(Lib)] public static extern int bm_sound_kind(IntPtr sound);
    [DllImport(Lib)] public static extern float bm_sound_volume(IntPtr sound);
    [DllImport(Lib)] public static extern void bm_sound_render(IntPtr sound, [Out] float[] left, [Out] float[] right, int frames);
    [DllImport(Lib)] public static extern float bm_breath_period(float seconds);

    [StructLayout(LayoutKind.Sequential)]
    public struct Bass { public float Env, Gain, Phase, Inc; }
    [DllImport(Lib)] public static extern void bm_bass_hit(ref Bass voice, float level, float inc);
    [DllImport(Lib)] public static extern float bm_bass_next(ref Bass voice, float decay, float attack);

    public static BmBand[] Pack(System.Collections.Generic.IReadOnlyList<Band> bands)
    {
        var packed = new BmBand[bands.Count];
        for (int i = 0; i < packed.Length; i++) packed[i] = new BmBand(bands[i]);
        return packed;
    }
}
