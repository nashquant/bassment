using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Bassment;

/// One RBJ cookbook biquad, normalized (a0 = 1), as the shared core computes it.
public readonly record struct Biquad
{
    public readonly double B0, B1, B2, A1, A2;
    public Biquad(double b0, double b1, double b2, double a1, double a2) { B0 = b0; B1 = b1; B2 = b2; A1 = a1; A2 = a2; }
    public static readonly Biquad Identity = new(1, 0, 0, 0, 0);

    public static Biquad Make(Band b, double fs)
    {
        var k = new double[5];
        Core.bm_biquad(new Core.BmBand(b), fs, k);
        return new Biquad(k[0], k[1], k[2], k[3], k[4]);
    }
}

/// The EQ curve, from the shared core: what is drawn is what the filters do.
public static class Curve
{
    public const int MaxBands = 32;

    /// Gain of the bands (preamp included) at frequency f, in dB.
    public static double ResponseDb(IReadOnlyList<Band> bands, float preamp, double f, double fs) =>
        Core.bm_response_db(Core.Pack(bands), bands.Count, preamp, f, fs);

    public static double ResponseDb(Preset p, double f, double fs) => ResponseDb(p.Bands, p.Preamp, f, fs);

    /// The same at many frequencies.
    public static double[] ResponseDb(IReadOnlyList<Band> bands, float preamp, double[] freqs, double fs)
    {
        var packed = Core.Pack(bands);
        var db = new double[freqs.Length];
        for (int i = 0; i < db.Length; i++) db[i] = Core.bm_response_db(packed, packed.Length, preamp, freqs[i], fs);
        return db;
    }

    /// Negative gain that keeps the curve's highest point at 0 dB, so boosts never clip.
    public static float AutoPreamp(List<Band> bands) => Core.bm_auto_preamp(Core.Pack(bands), bands.Count);
}

/// The EQ itself: a cascade of biquads per channel. The UI thread hands over new settings; they fade in.
public sealed class EqChain
{
    /// One complete equalizer: filters, preamp and the filters' memory.
    sealed class Bank
    {
        public Biquad[] Coefs = Array.Empty<Biquad>();
        public (FilterKind kind, float freq)[] Shape = Array.Empty<(FilterKind, float)>();
        public float Gain = 1;
        public readonly double[] Z = new double[Curve.MaxBands * 4]; // per band: L z1, L z2, R z1, R z2

        public bool Same(Bank o) => Gain == o.Gain && Coefs.AsSpan().SequenceEqual(o.Coefs);

        public void Process(float[] l, float[] r, int n)
        {
            if (Gain != 1)
                for (int i = 0; i < n; i++) { l[i] *= Gain; r[i] *= Gain; }
            for (int k = 0; k < Coefs.Length; k++)
            {
                var c = Coefs[k];
                if (c == Biquad.Identity) continue;
                Run(c, l, n, k * 4);
                Run(c, r, n, k * 4 + 2);
            }
        }

        void Run(in Biquad c, float[] x, int n, int zi)
        {
            double z1 = Z[zi], z2 = Z[zi + 1];
            for (int i = 0; i < n; i++) // transposed direct form II
            {
                double v = x[i];
                double y = c.B0 * v + z1;
                z1 = c.B1 * v - c.A1 * y + z2;
                z2 = c.B2 * v - c.A2 * y;
                x[i] = (float)y;
            }
            // Denormals after a long silence would cost CPU.
            Z[zi] = Math.Abs(z1) < 1e-25 ? 0 : z1;
            Z[zi + 1] = Math.Abs(z2) < 1e-25 ? 0 : z2;
        }
    }

    const int Block = 512;
    Bank? wanted;               // set by the UI thread, taken by the audio thread; the latest wins
    Bank current = new();
    Bank? next;                 // fading in
    bool started;
    int settle, fade, length;   // samples: silent run left, fade done, fade in all
    double rate = 48000;
    readonly float[] cl = new float[Block], cr = new float[Block], nl = new float[Block], nr = new float[Block];

    public void Set(Preset p, double fs)
    {
        var bands = p.Bands.Take(Curve.MaxBands).ToArray();
        Volatile.Write(ref rate, fs);
        Volatile.Write(ref wanted, new Bank
        {
            Coefs = bands.Select(b => Biquad.Make(b, fs)).ToArray(),
            Shape = bands.Select(b => (b.Kind, b.Freq)).ToArray(),
            Gain = (float)Math.Pow(10, p.Preamp / 20.0),
        });
    }

    /// Swapping filters while sound goes through them makes the waveform jump: a click. So a change runs as
    /// a second equalizer beside the first, and the output fades from one to the other.
    void Take()
    {
        if (next != null || Interlocked.Exchange(ref wanted, null) is not { } b) return;
        if (!started) { current = b; return; }
        if (b.Same(current)) return;
        double fs = Volatile.Read(ref rate);
        if (b.Shape.AsSpan().SequenceEqual(current.Shape))
        {
            // Same filters, other values (a slider): they carry on from the memory of the old ones.
            Array.Copy(current.Z, b.Z, b.Z.Length);
            settle = 0;
            length = (int)(fs * 0.02);
        }
        else
        {
            settle = (int)(fs * 0.06); // other filters start from nothing: let them settle unheard
            length = (int)(fs * 0.06);
        }
        fade = 0;
        next = b;
    }

    public void Process(float[] l, float[] r, int n)
    {
        for (int at = 0; at < n; at += Block)
        {
            int m = Math.Min(Block, n - at);
            Take();
            started = true;
            Array.Copy(l, at, cl, 0, m);
            Array.Copy(r, at, cr, 0, m);
            if (next is { } b)
            {
                Array.Copy(cl, nl, m);
                Array.Copy(cr, nr, m);
                b.Process(nl, nr, m);
                current.Process(cl, cr, m);
                for (int i = 0; i < m; i++)
                {
                    if (settle > 0) { settle--; continue; }
                    float k = fade >= length ? 1 : 0.5f - 0.5f * MathF.Cos(MathF.PI * fade / length);
                    fade++;
                    cl[i] += (nl[i] - cl[i]) * k;
                    cr[i] += (nr[i] - cr[i]) * k;
                }
                if (fade >= length) { current = b; next = null; }
            }
            else current.Process(cl, cr, m);
            Array.Copy(cl, 0, l, at, m);
            Array.Copy(cr, 0, r, at, m);
        }
    }
}

/// Look-ahead peak limiter at the end of the chain: boosted presets do not clip.
public sealed class Limiter
{
    const float Threshold = 0.97f;
    readonly float[] dl, dr;
    readonly float attack, release;
    readonly int hold;
    int pos, held;
    float env = 1, peakHeld;

    public Limiter(double fs)
    {
        int look = (int)(fs * 0.0015); // look-ahead is delay: 1.5 ms is enough for the attack below
        dl = new float[look];
        dr = new float[look];
        hold = look;
        attack = 1 - MathF.Exp(-1 / (float)(fs * 0.0003));
        release = 1 - MathF.Exp(-1 / (float)(fs * 0.12));
    }

    public void Process(float[] l, float[] r, int n)
    {
        for (int i = 0; i < n; i++)
        {
            float peak = Math.Max(Math.Abs(l[i]), Math.Abs(r[i]));
            if (peak >= peakHeld) { peakHeld = peak; held = hold; } // keep the gain down until the peak has left the delay
            else if (--held <= 0) peakHeld = peak;
            float target = peakHeld > Threshold ? Threshold / peakHeld : 1;
            env += (target - env) * (target < env ? attack : release);
            float ol = dl[pos] * env, or = dr[pos] * env;
            dl[pos] = l[i];
            dr[pos] = r[i];
            if (++pos == dl.Length) pos = 0;
            l[i] = Math.Clamp(ol, -1, 1);
            r[i] = Math.Clamp(or, -1, 1);
        }
    }
}

/// Simulated rooms: a Freeverb (8 combs + 4 all-passes per channel) with one setting per room.
public sealed class Reverb
{
    static readonly int[] CombLen = { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 };
    static readonly int[] AllLen = { 556, 441, 341, 225 };
    const int Spread = 23;

    readonly float[][] comb = new float[16][], all = new float[8][];
    readonly int[] combPos = new int[16], allPos = new int[8];
    readonly float[] combLP = new float[16];
    volatile float feedback = 0.84f, damp = 0.2f, mix;
    volatile bool bypass = true;
    bool wasBypassed = true;
    // Both glide, since a jump would click: wet to mix (or to 0 when the room is off), feed (what enters the
    // room) from 0 to 1 when it is switched on while sound plays, so the first echo does not start mid-wave.
    float wet, feed = 1;
    bool started;
    readonly float glide;

    public Reverb(double fs)
    {
        glide = 1 - MathF.Exp(-1 / (float)(fs * 0.015));
        double k = fs / 44100;
        for (int ch = 0; ch < 2; ch++)
        {
            for (int i = 0; i < 8; i++) comb[ch * 8 + i] = new float[(int)((CombLen[i] + ch * Spread) * k)];
            for (int i = 0; i < 4; i++) all[ch * 4 + i] = new float[(int)((AllLen[i] + ch * Spread) * k)];
        }
    }

    /// (room size, damping), both 0…1.
    static (float size, float damp) Shape(Room r) => r switch
    {
        Room.smallRoom => (0.30f, 0.60f),
        Room.mediumRoom => (0.50f, 0.50f),
        Room.largeRoom => (0.65f, 0.50f),
        Room.mediumChamber => (0.60f, 0.30f),
        Room.mediumHall => (0.80f, 0.40f),
        Room.largeHall => (0.90f, 0.40f),
        Room.plate => (0.75f, 0.10f),
        Room.cathedral => (0.97f, 0.30f),
        _ => (0.5f, 0.5f),
    };

    public void Set(Room room, float mixPercent)
    {
        var (size, d) = Shape(room);
        feedback = size * 0.28f + 0.7f;
        damp = d * 0.4f;
        mix = Math.Clamp(mixPercent / 100, 0, 1);
        bypass = room == Room.off || mix <= 0;
    }

    public void Process(float[] l, float[] r, int n)
    {
        float target = bypass ? 0 : mix;
        if (!started) { started = true; wet = target; }
        else if (wasBypassed) feed = 0;
        if (target == 0 && wet < 1e-5f) { wet = 0; wasBypassed = true; return; }
        if (wasBypassed) // no stale tail from the last time the room was on
        {
            foreach (var b in comb) Array.Clear(b);
            foreach (var b in all) Array.Clear(b);
            Array.Clear(combLP);
            wasBypassed = false;
        }
        float fb = feedback, d = damp;
        for (int i = 0; i < n; i++)
        {
            float m = wet += (target - wet) * glide;
            feed += (1 - feed) * glide;
            float input = (l[i] + r[i]) * 0.015f * feed;
            float wl = Channel(input, 0, fb, d), wr = Channel(input, 1, fb, d);
            l[i] = l[i] * (1 - m) + wl * m * 2;
            r[i] = r[i] * (1 - m) + wr * m * 2;
        }
    }

    float Channel(float input, int ch, float fb, float d)
    {
        float sum = 0;
        for (int k = ch * 8; k < ch * 8 + 8; k++)
        {
            var buf = comb[k];
            float y = buf[combPos[k]];
            combLP[k] = y * (1 - d) + combLP[k] * d;
            if (Math.Abs(combLP[k]) < 1e-20f) combLP[k] = 0;
            buf[combPos[k]] = input + combLP[k] * fb;
            if (++combPos[k] == buf.Length) combPos[k] = 0;
            sum += y;
        }
        for (int k = ch * 4; k < ch * 4 + 4; k++)
        {
            var buf = all[k];
            float bufOut = buf[allPos[k]];
            buf[allPos[k]] = sum + bufOut * 0.5f;
            if (++allPos[k] == buf.Length) allPos[k] = 0;
            sum = bufOut - sum;
        }
        return sum;
    }
}

/// Carries audio from the capture clock to the output clock. The two devices never run at exactly the
/// same rate, so a windowed-sinc resampler nudges its ratio to keep a steady amount of audio buffered.
public sealed class Bridge
{
    const int Taps = 48, Phases = 512, Half = Taps / 2;
    const int RingFrames = 1 << 16;
    const int Settle = 100; // reads (about a second) before the clock correction starts

    readonly float[] table = new float[(Phases + 1) * Taps];
    readonly float[] ring = new float[RingFrames * 2];
    long written, read; // frames; one writer (capture thread), one reader (render thread)

    readonly double inRate, outRate;
    float[] buf = new float[8192 * 2];
    int have = Half;      // frames in buf; starts with silent history
    double pos = Half - 1; // read position in buf, in frames
    double avgFill, setpoint, settleSum;
    int settle;
    bool priming = true;
    long starvedAt, startedAt, lastWriteTick, maxGap;
    int targetFrames;

    public int Underruns { get; private set; }
    public int StartSlips { get; private set; }
    public double TargetMs => targetFrames * 1000.0 / inRate;
    public double FillMs => avgFill * 1000.0 / inRate;
    public double Adjust { get; private set; }

    /// Windows hands audio over in 10 ms pieces on both sides. 12 ms is the least that rides out that
    /// rhythm on a quiet machine; every underrun adds 6 ms, so a busier one settles a little higher.
    public const double DefaultMs = 12;

    public Bridge(double inRate, double outRate, double targetMs = DefaultMs)
    {
        this.inRate = inRate;
        this.outRate = outRate;
        targetFrames = (int)(inRate * targetMs / 1000);
        avgFill = setpoint = targetFrames;
        double cutoff = Math.Min(1, outRate / inRate);
        for (int p = 0; p <= Phases; p++)
        {
            double sum = 0;
            for (int t = 0; t < Taps; t++)
            {
                double x = (t - (Half - 1)) - (double)p / Phases;
                double sinc = Math.Abs(x) < 1e-9 ? 1 : Math.Sin(Math.PI * cutoff * x) / (Math.PI * cutoff * x);
                double u = x / Half; // Blackman window over ±Half
                double win = Math.Abs(u) >= 1 ? 0 : 0.42 + 0.5 * Math.Cos(Math.PI * u) + 0.08 * Math.Cos(2 * Math.PI * u);
                double h = cutoff * sinc * win;
                table[p * Taps + t] = (float)h;
                sum += h;
            }
            for (int t = 0; t < Taps; t++) table[p * Taps + t] /= (float)sum; // unity gain at DC for every phase
        }
    }

    /// Capture thread. Interleaved stereo; drops the block if the reader has stalled.
    public void Write(float[] stereo, int frames)
    {
        long w = written, r = Volatile.Read(ref read);
        if (w - r + frames > RingFrames) return;
        for (int i = 0; i < frames; i++)
        {
            int k = (int)((w + i) & (RingFrames - 1)) * 2;
            ring[k] = stereo[i * 2];
            ring[k + 1] = stereo[i * 2 + 1];
        }
        Volatile.Write(ref written, w + frames);
        long now = Environment.TickCount64, gap = now - lastWriteTick;
        if (gap > Volatile.Read(ref maxGap)) Volatile.Write(ref maxGap, gap);
        Volatile.Write(ref lastWriteTick, now);
    }

    /// Render thread. Always fills n frames; silence while there is nothing to play.
    public void Read(float[] l, float[] r, int n)
    {
        long avail = Volatile.Read(ref written) - read;
        if (priming)
        {
            long now = Environment.TickCount64;
            // The same test twice: once the stumble has made the target longer, wait for that much.
            for (int pass = 0; pass < 2 && priming && avail >= targetFrames; pass++)
            {
                if (pass == 1)
                {
                    Volatile.Write(ref read, read + (avail - targetFrames)); // start exactly at the target
                    avail = targetFrames;
                    priming = false;
                    avgFill = setpoint = targetFrames;
                    settle = Settle;
                    settleSum = 0;
                    break;
                }
                // We ran dry although the source never paused: an underrun, not the end of a sound.
                if (starvedAt != 0 && now - starvedAt < 250 && Volatile.Read(ref maxGap) < 45)
                {
                    // Windows delivers the first packets of a sound unevenly. A stumble there says nothing
                    // about the steady rhythm, so only one after the start makes the buffer longer.
                    if (now - startedAt < 500) StartSlips++;
                    else
                    {
                        Underruns++;
                        targetFrames = Math.Min(targetFrames + (int)(inRate * 0.006), (int)(inRate * 0.100));
                    }
                }
                else if (starvedAt == 0 || now - starvedAt >= 250) startedAt = now; // a new sound begins
                starvedAt = 0;
            }
        }
        else
        {
            if (avail > targetFrames + (long)(inRate * 0.2)) // far behind (render stalled): jump forward
            {
                Volatile.Write(ref read, read + (avail - targetFrames));
                avail = targetFrames;
            }
            if (settle > 0)
            {
                // The fill saw-tooths with every capture packet, and where we started in that cycle is chance.
                // Watch it for a second first, then hold whatever its average turned out to be.
                settleSum += avail;
                // A late burst after a stumble can leave far more than the target: let that drain, slowly.
                if (--settle == 0)
                {
                    avgFill = settleSum / Settle;
                    setpoint = Math.Min(avgFill, targetFrames + inRate * 0.003);
                }
            }
            else avgFill += (avail - avgFill) * 0.02;
        }

        Adjust = priming || settle > 0 ? 0 : Math.Clamp((avgFill - setpoint) / inRate * 0.1, -0.003, 0.003);
        double step = inRate / outRate * (1 + Adjust);
        int need = (int)Math.Floor(pos + (n - 1) * step) + Half + 1 - have;
        if (need > 0)
        {
            if ((have + need) * 2 > buf.Length) Array.Resize(ref buf, (have + need) * 2 * 2);
            int real = priming ? 0 : (int)Math.Min(need, avail);
            for (int i = 0; i < real; i++)
            {
                int k = (int)((read + i) & (RingFrames - 1)) * 2;
                buf[(have + i) * 2] = ring[k];
                buf[(have + i) * 2 + 1] = ring[k + 1];
            }
            Array.Clear(buf, (have + real) * 2, (need - real) * 2);
            if (real > 0) Volatile.Write(ref read, read + real);
            have += need;
            if (!priming && real < need)
            {
                priming = true;
                starvedAt = Environment.TickCount64;
                Volatile.Write(ref maxGap, 0); // from here on: did the source keep delivering?
            }
        }

        for (int i = 0; i < n; i++)
        {
            int i0 = (int)pos;
            double f = (pos - i0) * Phases;
            int p = (int)f;
            float a = (float)(f - p);
            int t0 = p * Taps, t1 = t0 + Taps, b = (i0 - (Half - 1)) * 2;
            float sl = 0, sr = 0;
            for (int t = 0; t < Taps; t++)
            {
                float h = table[t0 + t] + (table[t1 + t] - table[t0 + t]) * a;
                sl += buf[b + t * 2] * h;
                sr += buf[b + t * 2 + 1] * h;
            }
            l[i] = sl;
            r[i] = sr;
            pos += step;
        }

        int drop = (int)pos - (Half - 1); // keep the filter's history, discard the rest
        if (drop > 0)
        {
            Array.Copy(buf, drop * 2, buf, 0, (have - drop) * 2);
            have -= drop;
            pos -= drop;
        }
    }
}

/// Spectrum analyzer over the last ~370 ms of the source (before EQ).
public sealed class Analyzer
{
    public const int Size = 16384;       // ring, used whole for auto mode's balance
    public const int DisplaySize = 4096; // the graph uses the latest ~93 ms
    readonly float[] ring = new float[Size];
    volatile int head;
    float[] smooth = Array.Empty<float>();
    readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

    /// Audio thread. Racy by design: the UI reads a slightly torn snapshot at worst.
    public void Write(float[] l, float[] r, int frames)
    {
        int h = head;
        for (int i = 0; i < frames; i++)
        {
            ring[h] = (l[i] + r[i]) * 0.5f;
            h = (h + 1) & (Size - 1);
        }
        head = h;
    }

    public void Clear() => Array.Clear(ring);

    // What Bassment plays itself (the sleep sounds) never passes the capture, so it has a ring of its own.
    // The graph adds it in; auto mode does not, since it judges the music alone.
    readonly float[] own = new float[DisplaySize * 2];
    volatile int ownHead;
    long ownAt; // time of the last write: once the sound stops, the ring is stale

    /// Audio thread of the sleep sounds.
    public void WriteOwn(float[] l, float[] r, int frames)
    {
        int h = ownHead, mask = own.Length - 1;
        for (int i = 0; i < frames; i++)
        {
            own[h] = (l[i] + r[i]) * 0.5f;
            h = (h + 1) & mask;
        }
        ownHead = h;
        Volatile.Write(ref ownAt, System.Diagnostics.Stopwatch.GetTimestamp());
    }

    public float Peak()
    {
        float m = 0;
        for (int i = 0; i < Size; i++) m = Math.Max(m, Math.Abs(ring[i]));
        return m;
    }

    /// Squared FFT magnitudes (n/2 bins) of the latest n samples, Hann-windowed.
    /// Scaled like vDSP's real FFT (2× the DFT), so thresholds match the Mac app.
    float[] Magnitudes(int n) => Magnitudes(n, ring, head);

    static float[] Magnitudes(int n, float[] ring, int h)
    {
        var re = new double[n];
        var im = new double[n];
        for (int i = 0; i < n; i++)
            re[i] = ring[(h - n + i + ring.Length) & (ring.Length - 1)] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n));
        Fft(re, im);
        var mags = new float[n / 2];
        for (int i = 0; i < n / 2; i++) mags[i] = (float)(4 * (re[i] * re[i] + im[i] * im[i]));
        return mags;
    }

    /// In-place radix-2 FFT.
    public static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len, wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double xr = re[b] * cr - im[b] * ci, xi = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - xr; im[b] = im[a] - xi;
                    re[a] += xr; im[a] += xi;
                    double t = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = t;
                }
            }
        }
    }

    /// Low (30–150 Hz) and high (2–12 kHz) energy relative to mid (150 Hz–2 kHz), in dB.
    /// Null when the signal is near silence.
    public (float low, float high)? Balance(double fs) =>
        Core.bm_balance(Magnitudes(Size), Size / 2, fs, out float low, out float high) != 0 ? (low, high) : null;

    /// dBFS (approx.) at `points` log-spaced frequencies from 20 Hz to 20 kHz.
    /// Each point is the power in a 1/6-octave band around it, read from a line drawn through the FFT bins.
    /// That keeps the bass (where there are fewer bins than points) from stepping, and the treble
    /// (hundreds of bins per point) from flickering with whichever single bin is loudest.
    public float[] Spectrum(int points, double fs)
    {
        const int n = DisplaySize;
        var mags = Magnitudes(n);
        long ownWritten = Volatile.Read(ref ownAt);
        if (ownWritten != 0 && System.Diagnostics.Stopwatch.GetTimestamp() - ownWritten < System.Diagnostics.Stopwatch.Frequency / 4)
        {
            var more = Magnitudes(n, own, ownHead); // powers add: the two sounds are unrelated
            for (int i = 0; i < mags.Length; i++) mags[i] += more[i];
        }
        float reference = 20 * MathF.Log10(n / 2f);
        double half = Math.Pow(2, 1.0 / 12);
        var result = new float[points];
        for (int p = 0; p < points; p++)
        {
            result[p] = -120;
            double fc = 20 * Math.Pow(1000, (p + 0.5) / points);
            double b0 = Math.Max(1, fc / half / fs * n), b1 = Math.Min(n / 2 - 1, fc * half / fs * n);
            if (b0 >= b1) continue;
            int steps = Math.Max(4, (int)Math.Ceiling((b1 - b0) * 2));
            double step = (b1 - b0) / steps, sum = 0;
            for (int k = 0; k < steps; k++)
            {
                double b = b0 + (k + 0.5) * step;
                int i = Math.Min((int)b, n / 2 - 2);
                double f = b - i;
                sum += (mags[i] * (1 - f) + mags[i + 1] * f) * step;
            }
            // 1.5 = the Hann window's noise bandwidth in bins: a full-scale sine sums to 0 dBFS.
            result[p] = 10 * MathF.Log10(Math.Max((float)(sum / 1.5), 1e-12f)) - reference;
        }
        // Rises in about 30 ms, falls at 30 dB per second, whatever the frame rate.
        float dt = (float)Math.Min(clock.Elapsed.TotalSeconds, 0.25);
        clock.Restart();
        float rise = 1 - MathF.Exp(-dt / 0.03f), fall = 30 * dt;
        if (smooth.Length != points) smooth = result;
        for (int i = 0; i < points; i++)
            smooth[i] = result[i] > smooth[i] ? smooth[i] + (result[i] - smooth[i]) * rise : Math.Max(result[i], smooth[i] - fall);
        return smooth;
    }
}

/// Auto mode: pulls each track toward the listener's own average tonal balance.
/// `Short` follows the current track (~8 s), `Reference` learns what the user usually plays (~20 min).
public sealed class AutoEq
{
    public float[]? Short;      // [low, high] relative to mid, dB
    public float[]? Reference;
    public int Samples;         // readings behind Reference
    public float Bass, Treble;  // offsets added to the Bass / Treble sliders

    public const float Limit = Core.AutoLimit; // dB, either way

    public AutoEq Clone() => new()
    {
        Short = (float[]?)Short?.Clone(), Reference = (float[]?)Reference?.Clone(), Samples = Samples, Bass = Bass, Treble = Treble,
    };

    /// One reading of Analyzer.Balance, dt seconds after the last. The rule itself is in the shared core.
    public void Update(float low, float high, float dt)
    {
        var a = new Core.BmAuto
        {
            ShortLow = Short?[0] ?? 0, ShortHigh = Short?[1] ?? 0, HasShort = Short == null ? 0 : 1,
            ReferenceLow = Reference?[0] ?? 0, ReferenceHigh = Reference?[1] ?? 0, HasReference = Reference == null ? 0 : 1,
            Samples = Samples, Bass = Bass, Treble = Treble,
        };
        Core.bm_auto_update(ref a, low, high, dt);
        Short = new[] { a.ShortLow, a.ShortHigh };
        Reference = new[] { a.ReferenceLow, a.ReferenceHigh };
        Samples = a.Samples;
        Bass = a.Bass;
        Treble = a.Treble;
    }
}
