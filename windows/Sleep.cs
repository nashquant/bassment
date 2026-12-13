using System;

namespace Bassment;

/// Procedural sleep sounds, all made from noise (no audio files).
/// Each channel has its own noise: uncorrelated left and right sound wide, around the listener.
public sealed class NoiseGen
{
    struct Channel
    {
        public uint Seed;
        public float B0, B1, B2, BrownState, Hp, Lp, Drop;

        public float White() // xorshift32, -1...1
        {
            Seed ^= Seed << 13; Seed ^= Seed >> 17; Seed ^= Seed << 5;
            return (int)Seed * (1f / 2147483648f);
        }

        public float Pink(float w) // Paul Kellet's economy filter, -3 dB/octave
        {
            B0 = 0.99765f * B0 + w * 0.0990460f;
            B1 = 0.96300f * B1 + w * 0.2965164f;
            B2 = 0.57000f * B2 + w * 1.0526913f;
            return (B0 + B1 + B2 + w * 0.1848f) * 0.25f;
        }

        public float Brown(float w) // leaky integrator, -6 dB/octave
        {
            BrownState = (BrownState + 0.02f * w) / 1.02f;
            return BrownState * 3.5f;
        }
    }

    public volatile SleepSound Sound = SleepSound.brown;
    public volatile float Target = 0.5f; // written by the UI, followed smoothly
    float gain;
    Channel l = new() { Seed = 0x1234_5678 }, r = new() { Seed = 0x9E37_79B9 };
    float wave, period = 9, breathTime;
    readonly Ambient432 music;
    readonly LoFi beats;
    readonly float fs, smooth, dropRate, dropDecay, rainLow, rainHigh;

    public NoiseGen(float sampleRate)
    {
        fs = sampleRate;
        music = new Ambient432(sampleRate);
        beats = new LoFi(sampleRate);
        smooth = 1 - MathF.Exp(-1 / (0.05f * sampleRate));        // ~50 ms gain glide: no clicks
        dropRate = 40 / sampleRate;                                 // droplets per sample per channel
        dropDecay = MathF.Exp(-1 / (0.004f * sampleRate));          // 4 ms droplet tail
        rainLow = 1 - MathF.Exp(-2 * MathF.PI * 400 / sampleRate);  // rain band: 400 Hz – 7 kHz
        rainHigh = 1 - MathF.Exp(-2 * MathF.PI * 7000 / sampleRate);
    }

    /// Swell 0.12...1: rises during `rise` of the cycle, then a longer fall.
    static float Swell(float phase, float rise = 0.3f)
    {
        float p = phase - MathF.Floor(phase);
        float x = p < rise ? p / rise : 1 - (p - rise) / (1 - rise);
        return 0.12f + 0.88f * x * x * (3 - 2 * x);
    }

    public static float BreathPeriod(float seconds) => Math.Min(10 + seconds / 1200 * 3.3f, 13.3f);

    float Sample(ref Channel c, float env, SleepSound sound)
    {
        float w = c.White();
        switch (sound)
        {
            case SleepSound.pink:
                return c.Pink(w) * 0.25f;
            case SleepSound.brown:
                return c.Brown(w) * 0.55f;
            case SleepSound.rain:
            {
                float p = c.Pink(w);
                if ((w + 1) * 0.5f < dropRate) c.Drop = 0.3f + 0.7f * Math.Abs(c.White());
                c.Drop *= dropDecay;
                float x = p * 0.6f + c.White() * c.Drop;
                c.Hp += rainLow * (x - c.Hp);
                c.Lp += rainHigh * ((x - c.Hp) - c.Lp);
                return c.Lp * 0.7f;
            }
            case SleepSound.ocean:
            case SleepSound.breathe:
            {
                float x = c.Brown(w) * 0.6f + c.Pink(w) * 0.4f;
                float a = 1 - MathF.Exp(-2 * MathF.PI * (250 + 2200 * env * env) / fs); // brighter at the crest
                c.Lp += a * (x - c.Lp);
                return c.Lp * env * 0.7f;
            }
            default:
                return 0; // music: rendered in Render(), one source for both channels
        }
    }

    public void Render(float[] outL, float[] outR, int frames)
    {
        var sound = Sound;
        float target = Target;
        for (int i = 0; i < frames; i++)
        {
            float eL = 1, eR = 1;
            if (sound == SleepSound.ocean)
            {
                wave += 1 / (period * fs);
                if (wave >= 1) { wave -= 1; period = 7 + 5 * Math.Abs(l.White()); } // next wave in 7–12 s
                eL = Swell(wave);
                eR = Swell(wave + 0.06f); // the wave reaches one ear a little later
            }
            else if (sound == SleepSound.breathe)
            {
                // Breath-paced swell (in 40%, out 60%): 6 breaths/min, slowing to 4.5/min over 20 minutes.
                breathTime += 1 / fs;
                wave += 1 / (period * fs);
                if (wave >= 1) { wave -= 1; period = BreathPeriod(breathTime); }
                eL = Swell(wave, 0.4f);
                eR = eL;
            }
            gain += (target - gain) * smooth;
            if (sound is SleepSound.ambient432 or SleepSound.lofi)
            {
                var (a, b) = sound == SleepSound.lofi ? beats.Next() : music.Next();
                outL[i] = Math.Clamp(a * gain, -1, 1);
                outR[i] = Math.Clamp(b * gain, -1, 1);
                continue;
            }
            outL[i] = Math.Clamp(Sample(ref l, eL, sound) * gain, -1, 1);
            outR[i] = Math.Clamp(Sample(ref r, eR, sound) * gain, -1, 1);
        }
    }
}

/// Sine oscillator by complex rotation: 4 multiplies per sample, no sin().
struct Osc
{
    float re, im, cr, ci;

    public void Set(float freq, float fs, float phase)
    {
        re = MathF.Cos(phase); im = MathF.Sin(phase);
        cr = MathF.Cos(2 * MathF.PI * freq / fs); ci = MathF.Sin(2 * MathF.PI * freq / fs);
    }

    public float Next()
    {
        float r = re * cr - im * ci;
        im = re * ci + im * cr;
        re = r;
        return im;
    }

    public void Renorm()
    {
        float m = re * re + im * im;
        if (m <= 0) return;
        m = 1 / MathF.Sqrt(m);
        re *= m; im *= m;
    }
}

/// Generative ambient music tuned to A = 432 Hz: slow pad chords that cross-fade into each other,
/// plus a soft singing-bowl note now and then. The Ambience engine adds a large reverb.
public sealed class Ambient432
{
    /// One pad note: three slightly detuned fundamentals (slow beating = movement), octave and twelfth.
    sealed class Voice
    {
        public readonly Osc[] Osc = new Osc[5];
        public float PanL = 0.7f, PanR = 0.7f, Lfo, LfoRate = 0.05f;
    }

    static readonly (float ratio, float amp)[] Partials = { (1, 0.3f), (1.0021f, 0.3f), (0.9979f, 0.3f), (2, 0.18f), (3, 0.05f) };
    /// Semitones from A4 = 432 Hz: Am9, Fmaj7, Cmaj7, Em7, voiced wide and low.
    static readonly float[][] Chords =
    {
        new float[] { -24, -17, -12, -9, -5, 2 }, new float[] { -28, -21, -16, -12, -9, -5 },
        new float[] { -21, -14, -9, -5, -2, 2 }, new float[] { -29, -22, -17, -14, -7, -2 },
    };
    static readonly float[] BellNotes = { -12, -9, -7, -5, 0, 3, 5, 7 }; // A minor pentatonic
    static readonly float[] BellRatios = { 1, 2.76f, 5.4f };
    const int Block = 32; // control rate: envelopes every 32 samples

    readonly float fs;
    uint seed = 0x2545_F491;
    readonly Voice[][] banks = new Voice[2][];
    readonly float[] level = { 0, 0 }, target = { 1, 0 };
    readonly float[] gains = new float[24]; // per bank × voice × L/R, at control rate
    int active, chord, clock, phaseInBlock;
    readonly Osc[] bell = new Osc[3];
    readonly float[] bellEnv = { 0, 0, 0 }, bellDecay;
    float bellAttack, bellPan = 0.5f;
    int nextBell;
    readonly int chordLen, fadeLen;

    public Ambient432(float sampleRate)
    {
        fs = sampleRate;
        chordLen = (int)(26 * sampleRate);
        fadeLen = (int)(9 * sampleRate);
        bellDecay = new[] { Decay(5), Decay(2.5f), Decay(1.2f) };
        nextBell = (int)(6 * sampleRate);
        for (int b = 0; b < 2; b++)
        {
            banks[b] = new Voice[6];
            for (int v = 0; v < 6; v++) banks[b][v] = new Voice();
        }
        SetChord(0, 0);
    }

    float Decay(float seconds) => MathF.Exp(-1 / (seconds * fs));

    float Random() // 0...1
    {
        seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
        return seed / 4294967295f;
    }

    static float Freq(float semis) => 432 * MathF.Pow(2, semis / 12);

    void SetChord(int bank, int c)
    {
        for (int v = 0; v < 6; v++)
        {
            var voice = banks[bank][v];
            for (int k = 0; k < 5; k++)
                voice.Osc[k].Set(Freq(Chords[c][v]) * Partials[k].ratio, fs, Random() * 2 * MathF.PI);
            float pan = 0.15f + 0.7f * Random();
            voice.PanL = MathF.Cos(pan * MathF.PI / 2);
            voice.PanR = MathF.Sin(pan * MathF.PI / 2);
            voice.Lfo = Random();
            voice.LfoRate = 0.03f + 0.06f * Random();
        }
    }

    void Control()
    {
        float dt = Block / fs;
        clock += Block;
        if (target[active] == 1 && clock >= chordLen - fadeLen) // start the cross-fade to a different chord
        {
            int next = chord;
            while (next == chord) next = (int)(Random() * Chords.Length) % Chords.Length;
            chord = next;
            SetChord(1 - active, next);
            target[active] = 0;
            target[1 - active] = 1;
        }
        if (clock >= chordLen)
        {
            active = 1 - active;
            clock = fadeLen;
        }
        for (int b = 0; b < 2; b++)
        {
            level[b] += Math.Clamp(target[b] - level[b], -dt / 9, dt / 9);
            float bankGain = MathF.Sin(level[b] * MathF.PI / 2) / 6; // equal-power cross-fade
            for (int v = 0; v < 6; v++)
            {
                var voice = banks[b][v];
                voice.Lfo += voice.LfoRate * dt;
                float g = bankGain * (0.65f + 0.35f * MathF.Sin(2 * MathF.PI * voice.Lfo));
                gains[(b * 6 + v) * 2] = g * voice.PanL;
                gains[(b * 6 + v) * 2 + 1] = g * voice.PanR;
                for (int k = 0; k < 5; k++) voice.Osc[k].Renorm();
            }
        }
        nextBell -= Block;
        if (nextBell <= 0)
        {
            float f = Freq(BellNotes[(int)(Random() * BellNotes.Length) % BellNotes.Length]);
            for (int k = 0; k < 3; k++) bell[k].Set(f * BellRatios[k], fs, 0);
            bellEnv[0] = 0.11f; bellEnv[1] = 0.04f; bellEnv[2] = 0.015f;
            bellAttack = 0;
            bellPan = 0.2f + 0.6f * Random();
            nextBell = (int)((8 + 12 * Random()) * fs);
        }
        for (int k = 0; k < 3; k++) bell[k].Renorm();
    }

    public (float, float) Next()
    {
        if (phaseInBlock == 0) Control();
        phaseInBlock = (phaseInBlock + 1) % Block;
        float l = 0, r = 0;
        for (int b = 0; b < 2; b++)
        {
            if (!(level[b] > 0)) continue;
            for (int v = 0; v < 6; v++)
            {
                var osc = banks[b][v].Osc;
                float x = 0;
                for (int k = 0; k < 5; k++) x += osc[k].Next() * Partials[k].amp;
                l += x * gains[(b * 6 + v) * 2];
                r += x * gains[(b * 6 + v) * 2 + 1];
            }
        }
        bellAttack = Math.Min(bellAttack + 1 / (0.03f * fs), 1); // 30 ms soft strike
        float bl = 0;
        for (int k = 0; k < 3; k++)
        {
            bellEnv[k] *= bellDecay[k];
            bl += bell[k].Next() * bellEnv[k];
        }
        bl *= bellAttack;
        return (l + bl * (1 - bellPan), r + bl * bellPan);
    }
}

/// Generative lo-fi hip-hop for working: swung drums, jazzy electric-piano chords, a round bass,
/// a sparse melody, vinyl crackle and a dark low-pass. Chords, drum fills and melody change every bar.
public sealed class LoFi
{
    /// FM electric piano note (carrier:modulator 1:1, the modulation fades faster than the note).
    struct EP
    {
        public float Phase, Inc, Env, Index, Decay, PanL, PanR;
        public int Wait;
    }

    /// The bass voice. A note swells in over a few milliseconds: starting at full level in the middle of
    /// the wave made a click on every note.
    internal struct BassVoice
    {
        public float Env, Gain, Phase, Inc;

        public void Hit(float level, float inc) { Env = level; Inc = inc; }

        public float Next(float decay, float attack)
        {
            if (!(Env > 1e-4f)) return 0;
            Phase += Inc; if (Phase >= 1) Phase -= 1;
            Gain = Env > Gain ? Gain + (Env - Gain) * attack : Env;
            float b = MathF.Sin(2 * MathF.PI * Phase);
            Env *= decay;
            return (b + 0.15f * b * b * b) * Gain; // a little odd harmonic so it shows on small speakers
        }
    }

    const float Bpm = 78;
    const float Swing = 0.6f; // the first 16th takes 60% of each 8th note
    /// Four 1-bar chords per progression: (bass MIDI note, chord voicing).
    static readonly (int root, int[] chord)[][] Progressions =
    {
        new[] { (38, new[] { 53, 57, 60, 64 }), (43, new[] { 53, 59, 64, 69 }), (36, new[] { 52, 55, 59, 62 }), (45, new[] { 55, 59, 60, 64 }) }, // Dm9 G13 Cmaj9 Am9
        new[] { (41, new[] { 52, 57, 60, 65 }), (40, new[] { 50, 55, 59, 64 }), (38, new[] { 48, 53, 57, 62 }), (36, new[] { 47, 52, 55, 60 }) }, // Fmaj7 Em7 Dm7 Cmaj7
        new[] { (41, new[] { 52, 55, 57, 60 }), (36, new[] { 52, 55, 59, 62 }), (41, new[] { 52, 55, 57, 60 }), (43, new[] { 50, 52, 55, 59 }) }, // Fmaj9 Cmaj9 Fmaj9 G6/9
    };
    static readonly int[] MelodyNotes = { 72, 74, 76, 79, 81, 84 }; // C major pentatonic, above the chords
    static readonly int[][] KickPatterns = { new[] { 0, 10 }, new[] { 0, 10 }, new[] { 0, 7, 10 }, new[] { 0, 3, 10 }, new[] { 0, 8, 10 } };

    readonly float fs, barLen, eighth;
    uint seed = 0x6C07_8965;
    readonly EP[] ep = new EP[16];
    readonly float epDecay, melodyDecay, indexDecay;
    float attack;
    int bar, step, progression;
    float inBar;
    int[] kicks = { 0, 10 };
    readonly float[] hats = new float[16];
    int[] melody = new int[16];
    bool restrike, ghost;
    int bassSecond = 10;
    float kickEnv, kickPhase, kickFreq = 50;
    float snareEnv, snarePhase, snHP, snLP, toneEnv;
    float hatEnv, hatHP1, hatHP2;
    BassVoice bass;
    float crackle, hiss, wow;
    float lpL0, lpL1, lpR0, lpR1;
    readonly float dKick, dPitch, dSnare, dTone, dHat, dBass, dClick;
    readonly float aSnHP, aSnLP, aHat, aMaster, aHiss, aBass;

    public LoFi(float sampleRate)
    {
        fs = sampleRate;
        barLen = 4 * 60 / Bpm * sampleRate;
        eighth = barLen / 8;
        float Decay(float seconds) => MathF.Exp(-1 / (seconds * sampleRate));
        float Pole(float hz) => 1 - MathF.Exp(-2 * MathF.PI * hz / sampleRate);
        epDecay = Decay(1.6f); melodyDecay = Decay(0.7f); indexDecay = Decay(0.35f);
        dKick = Decay(0.16f); dPitch = Decay(0.035f); dSnare = Decay(0.11f); dTone = Decay(0.04f);
        dHat = Decay(0.03f); dBass = Decay(0.55f); dClick = Decay(0.0008f);
        aSnHP = Pole(900); aSnLP = Pole(5000); aHat = Pole(6000); aMaster = Pole(6500); aHiss = Pole(3000);
        aBass = 1 - MathF.Exp(-1 / (0.004f * sampleRate));
    }

    float Random() // 0...1
    {
        seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
        return seed / 4294967295f;
    }

    static float Hz(int midi) => 440 * MathF.Pow(2, (midi - 69) / 12f);

    void Play(int midi, float velocity, float pan, int wait, bool melodic = false)
    {
        int v = 0;
        for (int i = 0; i < ep.Length; i++) if (ep[i].Env < ep[v].Env) v = i; // steal the quietest voice
        ep[v] = new EP
        {
            Phase = 0, Inc = Hz(midi) / fs, Env = velocity, Index = 1.3f * velocity + 0.3f,
            Decay = melodic ? melodyDecay : epDecay,
            PanL = MathF.Cos(pan * MathF.PI / 2), PanR = MathF.Sin(pan * MathF.PI / 2), Wait = wait,
        };
    }

    void NewBar()
    {
        if (bar % 8 == 0) progression = (int)(Random() * Progressions.Length) % Progressions.Length;
        kicks = KickPatterns[(int)(Random() * KickPatterns.Length) % KickPatterns.Length];
        for (int s = 0; s < 16; s++)
            hats[s] = s % 2 == 0 ? 0.5f + 0.25f * Random() : (Random() < 0.3f ? 0.25f * Random() + 0.1f : 0);
        restrike = Random() < 0.5f;
        bassSecond = Random() < 0.7f ? 10 : 8;
        ghost = Random() < 0.2f;
        melody = new int[16];
        if (Random() < 0.55f)
        {
            int n = (int)(Random() * MelodyNotes.Length) % MelodyNotes.Length;
            int count = 2 + (int)(Random() * 3);
            for (int i = 0; i < count; i++)
            {
                n = Math.Clamp(n + (int)(Random() * 3) - 1, 0, MelodyNotes.Length - 1); // small steps
                melody[2 * ((int)(Random() * 8) % 8)] = MelodyNotes[n];
            }
        }
    }

    void Trigger(int s)
    {
        if (s == 0) NewBar();
        var (root, chord) = Progressions[progression][bar % 4];
        if (s == 0 || (s == 7 && restrike))
        {
            float vel = s == 0 ? 0.11f : 0.07f;
            for (int i = 0; i < chord.Length; i++)
                Play(chord[i], vel * (0.85f + 0.3f * Random()), 0.3f + 0.4f * i / 3, (int)(i * 0.012f * fs));
        }
        if (melody[s] > 0) Play(melody[s], 0.09f, 0.45f + 0.1f * Random(), 0, true);
        if (Array.IndexOf(kicks, s) >= 0) { kickEnv = 0.55f; kickFreq = 130; kickPhase = 0; }
        if (s == 4 || s == 12 || (s == 15 && ghost))
        {
            snareEnv = s == 15 ? 0.08f : 0.3f * (0.9f + 0.2f * Random());
            toneEnv = snareEnv;
            snarePhase = 0; // the tone starts from zero, not mid-wave
        }
        if (hats[s] > 0) hatEnv = hats[s] * 0.12f;
        if (s == 0 || s == bassSecond) bass.Hit(s == 0 ? 0.32f : 0.24f, Hz(root) / fs);
    }

    public (float, float) Next()
    {
        // Sequencer: 16 swung steps per bar.
        float target = (step / 2) * eighth + (step % 2 == 1 ? Swing * eighth : 0);
        if (inBar >= target && step < 16) { Trigger(step); step++; }
        inBar += 1;
        if (inBar >= barLen) { inBar -= barLen; step = 0; bar++; }

        wow += 0.4f / fs; if (wow >= 1) wow -= 1;
        float pitch = 1 + 0.0025f * MathF.Sin(2 * MathF.PI * wow); // tape wobble
        attack = Math.Min(attack + 1 / (0.003f * fs), 1);
        float l = 0, r = 0;
        for (int i = 0; i < ep.Length; i++)
        {
            if (!(ep[i].Env > 1e-4f)) continue;
            if (ep[i].Wait > 0) { ep[i].Wait--; continue; }
            float p = 2 * MathF.PI * ep[i].Phase;
            float x = MathF.Sin(p + ep[i].Index * MathF.Sin(p)) * ep[i].Env;
            ep[i].Phase += ep[i].Inc * pitch;
            if (ep[i].Phase >= 1) ep[i].Phase -= 1;
            ep[i].Env *= ep[i].Decay;
            ep[i].Index *= indexDecay;
            l += x * ep[i].PanL;
            r += x * ep[i].PanR;
        }
        float drums = 0;
        if (kickEnv > 1e-4f)
        {
            kickFreq = 48 + (kickFreq - 48) * dPitch;
            kickPhase += kickFreq / fs; if (kickPhase >= 1) kickPhase -= 1;
            drums += MathF.Sin(2 * MathF.PI * kickPhase) * kickEnv;
            kickEnv *= dKick;
        }
        float w = Random() * 2 - 1;
        if (snareEnv > 1e-4f)
        {
            snHP += aSnHP * (w - snHP);
            snLP += aSnLP * ((w - snHP) - snLP);
            snarePhase += 185 / fs; if (snarePhase >= 1) snarePhase -= 1;
            drums += snLP * snareEnv + MathF.Sin(2 * MathF.PI * snarePhase) * toneEnv * 0.5f;
            snareEnv *= dSnare; toneEnv *= dTone;
        }
        float hat = 0;
        if (hatEnv > 1e-4f)
        {
            hatHP1 += aHat * (w - hatHP1);
            float h1 = w - hatHP1;
            hatHP2 += aHat * (h1 - hatHP2);
            hat = (h1 - hatHP2) * hatEnv;
            hatEnv *= dHat;
        }
        drums += bass.Next(dBass, aBass);
        if (Random() < 5 / fs) crackle = 0.05f + 0.15f * Random(); // vinyl
        crackle *= dClick;
        hiss += aHiss * (w - hiss);
        float vinyl = w * crackle + hiss * 0.012f;
        l += drums + hat * 0.8f + vinyl;
        r += drums + hat * 1.2f + vinyl;
        // Dark two-pole low-pass on the whole mix.
        lpL0 += aMaster * (l - lpL0); lpL1 += aMaster * (lpL0 - lpL1);
        lpR0 += aMaster * (r - lpR0); lpR1 += aMaster * (lpR0 - lpR1);
        return (lpL1 * attack * 0.6f, lpR1 * attack * 0.6f); // ~-20 dBFS RMS, peaks ~-4 dB
    }
}
