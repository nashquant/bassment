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

    /// A format the device takes in exclusive mode (where nothing converts for us), at its usual rate
    /// and channel count: 24-bit if it can, else 16-bit, else float. Null if it takes none of them.
    public static WaveFormat? ExclusiveFormat(MMDevice d, int rate, int channels)
    {
        using var client = d.AudioClient;
        var candidates = new WaveFormat[]
        {
            new WaveFormatExtensible(rate, 24, channels), new WaveFormatExtensible(rate, 16, channels),
            new WaveFormat(rate, 16, channels), new WaveFormatExtensible(rate, 32, channels),
        };
        foreach (var f in candidates)
        {
            try { if (client.IsFormatSupported(AudioClientShareMode.Exclusive, f)) return f; } catch { }
        }
        return null;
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
    readonly EqChain eq;
    readonly Reverb reverb;
    readonly Limiter limiter;
    readonly int inChannels, outChannels;
    readonly bool inFloat;
    readonly float[] l = new float[MaxFrames], r = new float[MaxFrames];
    float[] stereo = new float[8192];
    bool disposed;

    public WaveFormat WaveFormat { get; private set; }

    /// True when the output is ours alone ("Low delay"): we feed the device directly, without the Windows
    /// mixer and its buffer. Nothing else can play to that device meanwhile.
    public bool Exclusive { get; }
    /// With the device to ourselves there is no second stream for the sleep sounds: they are mixed in here.
    public volatile Ambience? Extra;
    /// Whether Extra joins before the equalizer and room (it is then shaped like the music) or after them.
    public volatile bool ExtraThroughEq;
    /// Exclusive mode also skips Windows' own volume control, unless the device has a hardware one.
    public volatile float OutputGain = 1;
    float outputGain = 1;
    int bits; // of one output sample: 32 (float), 24 or 16

    public const int ExclusiveMs = 5; // the device's own buffer in exclusive mode

    /// How often the device asked for sound later than it can bridge: each one is an audible glitch,
    /// whatever is playing. (The bridge's underruns are something else: the source running dry.)
    public int LateReads { get; private set; }
    public double MaxReadGapMs { get; private set; }
    long lastRead;

    public Pipeline(MMDevice sink, MMDevice device, Preset preset, Analyzer analyzer, double bufferMs = Bridge.DefaultMs, int outputMs = 10, bool exclusive = false)
    {
        this.analyzer = analyzer;
        WaveFormat mix;
        using (var client = device.AudioClient) mix = client.MixFormat;
        WaveFormat = mix;
        bits = 32;
        (int outRate, outChannels) = Devices.FloatFormat(mix, Devices.Name(device));
        SampleRate = outRate;
        eq = new EqChain(outRate);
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
            WasapiOut Start(WaveFormat format, AudioClientShareMode mode, int ms)
            {
                WaveFormat = format;
                bits = format.BitsPerSample;
                var o = new WasapiOut(device, mode, true, ms);
                try { o.Init(this); }
                catch { o.Dispose(); throw; }
                o.PlaybackStopped += (_, e) => { if (e.Exception != null && !disposed) Failed?.Invoke(e.Exception); };
                return o;
            }
            if (exclusive)
            {
                // The device may refuse (the setting is off in its Windows properties, or no format fits):
                // then it plays the normal, shared way.
                try
                {
                    var format = Devices.ExclusiveFormat(device, outRate, outChannels) ?? throw new InvalidOperationException("no exclusive format");
                    output = Start(format, AudioClientShareMode.Exclusive, ExclusiveMs);
                    Exclusive = true;
                }
                catch (Exception e) { Log.Write($"low delay refused by {Devices.Name(device)}: {e.Message}"); }
            }
            output ??= Start(mix, AudioClientShareMode.Shared, outputMs);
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
        eq.Set(p);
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
        var bytes = buffer.AsSpan(offset, count);
        int ch = outChannels, size = bits / 8, total = count / (size * ch), done = 0;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (lastRead != 0)
        {
            double gap = (now - lastRead) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double buffered = Exclusive ? 2 * ExclusiveMs : 20; // what the device holds beyond one request
            if (gap > MaxReadGapMs) MaxReadGapMs = gap;
            if (gap > buffered) LateReads++;
        }
        lastRead = now;
        bytes.Clear(); // every channel beyond the first two stays silent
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
            bool shaped = ExtraThroughEq;
            if (shaped) Extra?.Mix(l, r, n);
            eq.Process(l, r, n);
            reverb.Process(l, r, n);
            if (!shaped) Extra?.Mix(l, r, n);
            limiter.Process(l, r, n);
            float volume = OutputGain;
            if (volume != 1 || outputGain != 1)
            {
                for (int i = 0; i < n; i++)
                {
                    outputGain += (volume - outputGain) * 0.005f;
                    l[i] *= outputGain;
                    r[i] *= outputGain;
                }
                if (Math.Abs(outputGain - volume) < 1e-4f) outputGain = volume;
            }
            if (ch < 2)
                for (int i = 0; i < n; i++) l[i] = (l[i] + r[i]) * 0.5f;
            var block = bytes.Slice(done * ch * size, n * ch * size);
            if (bits == 32)
            {
                var dst = MemoryMarshal.Cast<byte, float>(block);
                for (int i = 0; i < n; i++)
                {
                    dst[i * ch] = l[i];
                    if (ch >= 2) dst[i * ch + 1] = r[i];
                }
            }
            else if (bits == 16)
            {
                var dst = MemoryMarshal.Cast<byte, short>(block);
                for (int i = 0; i < n; i++)
                {
                    dst[i * ch] = To16(l[i]);
                    if (ch >= 2) dst[i * ch + 1] = To16(r[i]);
                }
            }
            else // 24-bit, three bytes a sample
            {
                for (int i = 0; i < n; i++)
                    for (int c = 0; c < Math.Min(ch, 2); c++)
                    {
                        int v = (int)MathF.Round(Math.Clamp(c == 0 ? l[i] : r[i], -1, 1) * 8388607);
                        int k = (i * ch + c) * 3;
                        block[k] = (byte)v;
                        block[k + 1] = (byte)(v >> 8);
                        block[k + 2] = (byte)(v >> 16);
                    }
            }
            done += n;
        }
        return count;
    }

    uint ditherSeed = 0x2F6E2B1;

    /// 16 bits with triangular dither: rounding alone would turn quiet passages into a faint buzz.
    short To16(float v)
    {
        ditherSeed ^= ditherSeed << 13; ditherSeed ^= ditherSeed >> 17; ditherSeed ^= ditherSeed << 5;
        float noise = ((ditherSeed & 0xFFFF) - (float)(ditherSeed >> 16)) / 65536f; // -1...1, triangular
        return (short)Math.Clamp(MathF.Round(v * 32767 + noise), -32768, 32767);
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
/// When the pipeline has the output to itself ("Low delay") no second stream can play there: the
/// pipeline then mixes these sounds in after its EQ instead. And when the user wants the sounds
/// equalized too, the pipeline mixes them in before its EQ.
public sealed class Ambience : IWaveProvider, IDisposable
{
    readonly WasapiOut? output;
    readonly Pipeline? host;
    readonly NoiseGen gen;
    readonly Reverb reverb;
    readonly int channels;
    readonly float[] l = new float[1 << 15], r = new float[1 << 15];

    public WaveFormat WaveFormat { get; }

    /// Mixed into the pipeline rather than playing on its own stream.
    public bool Hosted => host != null;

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

    readonly Analyzer? analyzer; // the graph shows these sounds too

    public Ambience(MMDevice device, Pipeline? pipeline, SleepSound sound, float gain, Analyzer? analyzer = null, bool throughEq = false)
    {
        this.analyzer = analyzer;
        using (var client = device.AudioClient) WaveFormat = client.MixFormat;
        (int rate, channels) = Devices.FloatFormat(WaveFormat, Devices.Name(device));
        gen = new NoiseGen(rate) { Sound = sound, Target = gain };
        reverb = new Reverb(rate);
        SetReverb(sound);
        if (pipeline != null && (pipeline.Exclusive || throughEq))
        {
            host = pipeline;
            host.ExtraThroughEq = throughEq;
            host.Extra = this;
            return;
        }
        output = new WasapiOut(device, AudioClientShareMode.Shared, true, 50);
        output.Init(this);
        output.Play();
    }

    /// The pipeline's render thread: adds n frames of the sound to what is about to play.
    public void Mix(float[] outL, float[] outR, int n)
    {
        n = Math.Min(n, l.Length);
        gen.Render(l, r, n);
        reverb.Process(l, r, n);
        analyzer?.WriteOwn(l, r, n);
        for (int i = 0; i < n; i++)
        {
            outL[i] += l[i];
            outR[i] += r[i];
        }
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
            analyzer?.WriteOwn(l, r, n);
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
        if (host != null && host.Extra == this) host.Extra = null;
        try { output?.Stop(); } catch { }
        try { output?.Dispose(); } catch { }
    }
}
