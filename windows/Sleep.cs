using System;

namespace Bassment;

/// Procedural sleep sounds, all made from noise and oscillators (no audio files). The generators are in
/// the shared core (core\src\sounds.c); this is the handle to one.
public sealed class NoiseGen
{
    readonly IntPtr handle;

    public NoiseGen(float sampleRate)
    {
        handle = Core.bm_sound_new(sampleRate);
        if (handle == IntPtr.Zero) throw new OutOfMemoryException();
    }

    ~NoiseGen() => Core.bm_sound_free(handle);

    /// Both are written by the UI while the audio thread renders; the volume is followed smoothly.
    public SleepSound Sound
    {
        get => (SleepSound)Core.bm_sound_kind(handle);
        set => Core.bm_sound_set_kind(handle, (int)value);
    }

    public float Target
    {
        get => Core.bm_sound_volume(handle);
        set => Core.bm_sound_set_volume(handle, value);
    }

    public void Render(float[] outL, float[] outR, int frames)
    {
        Core.bm_sound_render(handle, outL, outR, frames);
        GC.KeepAlive(this); // the finalizer frees the generator
    }

    /// Seconds per breath of the "Slow breathing" sound after it has played for so long.
    public static float BreathPeriod(float seconds) => Core.bm_breath_period(seconds);
}
