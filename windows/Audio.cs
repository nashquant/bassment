using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Bassment;

/// Windows has no public call to change the default output device; this COM interface is the one
/// the Sound control panel itself uses (unchanged since Windows 7).
[ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPolicyConfig
{
    [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string dev, IntPtr format);
    [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string dev, int isDefault, IntPtr format);
    [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string dev);
    [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string dev, IntPtr endpointFormat, IntPtr mixFormat);
    [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string dev, int isDefault, IntPtr defaultPeriod, IntPtr minPeriod);
    [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string dev, IntPtr period);
    [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string dev, IntPtr mode);
    [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string dev, IntPtr mode);
    [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string dev, int store, IntPtr key, IntPtr value);
    [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string dev, int store, IntPtr key, IntPtr value);
    [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string dev, Role role);
    [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string dev, int visible);
}

[ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
class PolicyConfigClient { }

public static class Devices
{
    /// Outputs that exist only to be captured: safe to route the system through.
    static readonly string[] VirtualNames = { "CABLE Input", "VoiceMeeter Input", "Steam Streaming Speakers", "Virtual" };

    public static List<MMDevice> Outputs(MMDeviceEnumerator en) =>
        en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();

    public static MMDevice? Find(MMDeviceEnumerator en, string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        try
        {
            var d = en.GetDevice(id);
            return d.State == DeviceState.Active && d.DataFlow == DataFlow.Render ? d : null;
        }
        catch { return null; }
    }

    public static MMDevice? Default(MMDeviceEnumerator en)
    {
        try
        {
            return en.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                ? en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : null;
        }
        catch { return null; }
    }

    public static bool IsVirtual(MMDevice d) => VirtualNames.Any(n => Name(d).Contains(n, StringComparison.OrdinalIgnoreCase));

    /// The pass-through device: the saved choice, else the first known virtual output.
    public static MMDevice? FindSink(MMDeviceEnumerator en, string saved)
    {
        if (Find(en, saved) is { } chosen) return chosen;
        var all = Outputs(en);
        foreach (var n in VirtualNames)
            if (all.FirstOrDefault(d => Name(d).Contains(n, StringComparison.OrdinalIgnoreCase)) is { } d) return d;
        return null;
    }

    public static string Name(MMDevice d)
    {
        try { return d.FriendlyName; } catch { return "?"; }
    }

    /// Windows knows what the endpoint is: headphones and headsets get headphone treatment.
    public static OutputKind GuessKind(MMDevice d)
    {
        try
        {
            if (d.Properties[PropertyKeys.PKEY_AudioEndpoint_FormFactor]?.Value is uint f && (f == 3 || f == 5))
                return OutputKind.headphones;
        }
        catch { }
        return OutputKind.speakers;
    }

    public static bool HasHardwareVolume(AudioEndpointVolume v)
    {
        try { return (v.HardwareSupport & EEndpointHardwareSupport.Volume) != 0; } catch { return false; }
    }

    public static void SetDefault(string id)
    {
        var policy = (IPolicyConfig)new PolicyConfigClient();
        try
        {
            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(id, Role.Console));
            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(id, Role.Multimedia));
        }
        finally { Marshal.ReleaseComObject(policy); }
    }

    public static (int rate, int channels) FloatFormat(WaveFormat f, string what)
    {
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat
                       || (f is WaveFormatExtensible x && x.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
        if (!isFloat || f.BitsPerSample != 32) throw new InvalidOperationException($"{what}: unsupported format ({f})");
        return (f.SampleRate, f.Channels);
    }
}

/// Loopback capture that wakes on the device's own events instead of polling: lower latency.
public sealed class EventLoopback : WasapiCapture
{
    public EventLoopback(MMDevice device, bool eventSync) : base(device, eventSync, 20) { }
    protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
        AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}

/// One live audio graph: loopback capture of the pass-through device → Bridge → EQ → room → limiter → real output.
/// A change of device builds a new Pipeline; parameters change live.
public sealed class Pipeline : IWaveProvider, IDisposable
{
    const int MaxFrames = 1 << 15;

    public double SampleRate { get; }
    public Bridge Bridge { get; }
    /// Undoes the pass-through device's own volume, which Windows applies before the capture.
    public volatile float InputGain = 1;
    float inputGain = 1;
    public event Action<Exception>? Failed;

    WasapiCapture capture;
    WasapiOut? output;
    readonly Analyzer analyzer;
    readonly EqChain eq = new();
    readonly Reverb reverb;
    readonly Limiter limiter;
    readonly int inChannels, outChannels;
    readonly bool inFloat;
    readonly float[] l = new float[MaxFrames], r = new float[MaxFrames];
    float[] stereo = new float[8192];
    bool disposed;

    public WaveFormat WaveFormat { get; }

    public Pipeline(MMDevice sink, MMDevice device, Preset preset, Analyzer analyzer, double bufferMs = Bridge.DefaultMs, int outputMs = 10)
    {
        this.analyzer = analyzer;
        using (var client = device.AudioClient) WaveFormat = client.MixFormat;
        (int outRate, outChannels) = Devices.FloatFormat(WaveFormat, Devices.Name(device));
        SampleRate = outRate;
        reverb = new Reverb(outRate);
        limiter = new Limiter(outRate);
        Apply(preset);

        capture = Open(sink, true);
        var inFormat = capture.WaveFormat;
        inChannels = inFormat.Channels;
        inFloat = inFormat.BitsPerSample == 32 && (inFormat.Encoding == WaveFormatEncoding.IeeeFloat
                  || (inFormat is WaveFormatExtensible x && x.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT));
        if (!inFloat && inFormat.BitsPerSample != 16)
            throw new InvalidOperationException($"{Devices.Name(sink)}: unsupported format ({inFormat})");
        Bridge = new Bridge(inFormat.SampleRate, outRate, bufferMs);

        try
        {
            output = new WasapiOut(device, AudioClientShareMode.Shared, true, outputMs);
            output.PlaybackStopped += (_, e) => { if (e.Exception != null && !disposed) Failed?.Invoke(e.Exception); };
            output.Init(this);
            try { capture.StartRecording(); }
            catch // some drivers refuse event-driven loopback: fall back to polling
            {
                capture.Dispose();
                capture = Open(sink, false);
                capture.StartRecording();
            }
            output.Play();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    WasapiCapture Open(MMDevice sink, bool eventSync)
    {
        var c = new EventLoopback(sink, eventSync);
        c.DataAvailable += OnCaptured;
        c.RecordingStopped += (_, e) => { if (e.Exception != null && !disposed) Failed?.Invoke(e.Exception); };
        return c;
    }

    public void Apply(Preset p)
    {
        eq.Set(p, SampleRate);
        reverb.Set(p.Room, p.RoomMix);
    }

    /// Capture thread: any channel layout down to stereo, then into the bridge.
    void OnCaptured(object? sender, WaveInEventArgs e)
    {
        int ch = inChannels;
        int frames = e.BytesRecorded / ((inFloat ? 4 : 2) * ch);
        if (frames <= 0) return;
        if (stereo.Length < frames * 2) stereo = new float[frames * 2];
        if (inFloat)
        {
            var src = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, frames * ch * 4));
            for (int i = 0; i < frames; i++) Downmix(src.Slice(i * ch, ch), i);
        }
        else
        {
            var src = MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, frames * ch * 2));
            Span<float> frame = stackalloc float[ch];
            for (int i = 0; i < frames; i++)
            {
                for (int k = 0; k < ch; k++) frame[k] = src[i * ch + k] / 32768f;
                Downmix(frame, i);
            }
        }
        Bridge.Write(stereo, frames);
    }

    void Downmix(ReadOnlySpan<float> f, int i)
    {
        float a, b;
        if (f.Length == 1) a = b = f[0];
        else
        {
            a = f[0]; b = f[1];
            if (f.Length >= 6) // 5.1 / 7.1: fold center and surrounds in
            {
                float c = f[2] * 0.707f;
                a += c + f[4] * 0.707f;
                b += c + f[5] * 0.707f;
                if (f.Length >= 8) { a += f[6] * 0.707f; b += f[7] * 0.707f; }
            }
        }
        stereo[i * 2] = a;
        stereo[i * 2 + 1] = b;
    }

    /// Render thread, called by WasapiOut. Never returns less than asked: a short read would stop playback.
    public int Read(byte[] buffer, int offset, int count)
    {
        var dst = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, count));
        int ch = outChannels, total = dst.Length / ch, done = 0;
        dst.Clear(); // every channel beyond the first two stays silent
        while (done < total)
        {
            int n = Math.Min(total - done, MaxFrames);
            Bridge.Read(l, r, n);
            float target = InputGain;
            if (target != 1 || inputGain != 1)
            {
                for (int i = 0; i < n; i++)
                {
                    inputGain += (target - inputGain) * 0.005f;
                    l[i] *= inputGain;
                    r[i] *= inputGain;
                }
                if (Math.Abs(inputGain - target) < 1e-4f) inputGain = target;
            }
            analyzer.Write(l, r, n); // the analyzer sees the music before EQ: auto mode judges the source
            eq.Process(l, r, n);
            reverb.Process(l, r, n);
            limiter.Process(l, r, n);
            for (int i = 0; i < n; i++)
            {
                int k = (done + i) * ch;
                if (ch >= 2) { dst[k] = l[i]; dst[k + 1] = r[i]; }
                else dst[k] = (l[i] + r[i]) * 0.5f;
            }
            done += n;
        }
        return count;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { output?.Stop(); } catch { }
        try { capture.StopRecording(); } catch { }
        try { output?.Dispose(); } catch { }
        try { capture.Dispose(); } catch { }
    }
}

/// Plays a NoiseGen straight to the real output with its own stream. It never passes through the
/// pass-through device, so these sounds skip the EQ and play even with the EQ off.
public sealed class Ambience : IWaveProvider, IDisposable
{
    readonly WasapiOut output;
    readonly NoiseGen gen;
    readonly Reverb reverb;
    readonly int channels;
    readonly float[] l = new float[8192], r = new float[8192];

    public WaveFormat WaveFormat { get; }

    public SleepSound Sound
    {
        get => gen.Sound;
        set { gen.Sound = value; SetReverb(value); }
    }

    public float Gain
    {
        get => gen.Target;
        set => gen.Target = value;
    }

    public Ambience(MMDevice device, SleepSound sound, float gain)
    {
        using (var client = device.AudioClient) WaveFormat = client.MixFormat;
        (int rate, channels) = Devices.FloatFormat(WaveFormat, Devices.Name(device));
        gen = new NoiseGen(rate) { Sound = sound, Target = gain };
        reverb = new Reverb(rate);
        SetReverb(sound);
        output = new WasapiOut(device, AudioClientShareMode.Shared, true, 50);
        output.Init(this);
        output.Play();
    }

    /// Cathedral for the ambient music, a small room for lo-fi; none for the noises (already diffuse).
    void SetReverb(SleepSound s)
    {
        if (s == SleepSound.lofi) reverb.Set(Room.mediumRoom, 15);
        else if (s == SleepSound.ambient432) reverb.Set(Room.cathedral, 45);
        else reverb.Set(Room.off, 0);
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        var dst = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, count));
        int total = dst.Length / channels, done = 0;
        dst.Clear();
        while (done < total)
        {
            int n = Math.Min(total - done, l.Length);
            gen.Render(l, r, n);
            reverb.Process(l, r, n);
            for (int i = 0; i < n; i++)
            {
                int k = (done + i) * channels;
                if (channels >= 2) { dst[k] = Math.Clamp(l[i], -1, 1); dst[k + 1] = Math.Clamp(r[i], -1, 1); }
                else dst[k] = Math.Clamp((l[i] + r[i]) * 0.5f, -1, 1);
            }
            done += n;
        }
        return count;
    }

    public void Dispose()
    {
        try { output.Stop(); } catch { }
        try { output.Dispose(); } catch { }
    }
}
