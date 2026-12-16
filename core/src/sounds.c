/* Sleep sounds: procedural, all made from noise and oscillators (no audio files). */
#include "bassment_core.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

#define PI 3.14159265358979323846f
#define COUNT(a) ((int)(sizeof(a) / sizeof((a)[0])))

static float clampf(float x, float lo, float hi) { return x < lo ? lo : x > hi ? hi : x; }

static uint32_t xorshift(uint32_t *seed)
{
    uint32_t s = *seed;
    s ^= s << 13;
    s ^= s >> 17;
    s ^= s << 5;
    return *seed = s;
}

/* 0...1 */
static float random01(uint32_t *seed) { return (float)xorshift(seed) / (float)UINT32_MAX; }

/* An index 0...count-1. */
static int pick(uint32_t *seed, int count) { return (int)(random01(seed) * (float)count) % count; }

/* ---- 432 Hz ambient ----
 * Generative ambient music tuned to A = 432 Hz: slow pad chords that cross-fade into each other,
 * plus a soft singing-bowl note now and then. The app adds a large reverb. */

/* Sine oscillator by complex rotation: 4 multiplies per sample, no sinf. */
typedef struct { float re, im, cr, ci; } osc;

static void osc_set(osc *o, float freq, float fs, float phase)
{
    o->re = cosf(phase);
    o->im = sinf(phase);
    o->cr = cosf(2 * PI * freq / fs);
    o->ci = sinf(2 * PI * freq / fs);
}

static float osc_next(osc *o)
{
    float r = o->re * o->cr - o->im * o->ci;
    o->im = o->re * o->ci + o->im * o->cr;
    o->re = r;
    return o->im;
}

static void osc_renorm(osc *o)
{
    float m = 1 / sqrtf(o->re * o->re + o->im * o->im);
    o->re *= m;
    o->im *= m;
}

/* One pad note: three slightly detuned fundamentals (slow beating = movement), octave and twelfth. */
typedef struct { osc o[5]; float pan_l, pan_r, lfo, lfo_rate; } voice;

static const float partial_ratio[5] = { 1, 1.0021f, 0.9979f, 2, 3 };
static const float partial_amp[5] = { 0.3f, 0.3f, 0.3f, 0.18f, 0.05f };
/* Semitones from A4 = 432 Hz: Am9, Fmaj7, Cmaj7, Em7, voiced wide and low. */
static const float chords[4][6] = {
    { -24, -17, -12, -9, -5, 2 }, { -28, -21, -16, -12, -9, -5 },
    { -21, -14, -9, -5, -2, 2 }, { -29, -22, -17, -14, -7, -2 },
};
static const float bell_notes[8] = { -12, -9, -7, -5, 0, 3, 5, 7 }; /* A minor pentatonic */
static const float bell_ratio[3] = { 1, 2.76f, 5.4f };
#define BLOCK 32 /* control rate: envelopes every 32 samples */

typedef struct {
    float fs;
    uint32_t seed;
    voice banks[2][6];
    float level[2], target[2];
    float gains[24]; /* per bank x voice x L/R, at control rate */
    int active, chord, clock, phase_in_block;
    osc bell[3];
    float bell_env[3], bell_decay[3];
    float bell_attack, bell_pan;
    int next_bell, chord_len, fade_len;
} ambient;

static float semis_hz(float semis) { return 432 * powf(2, semis / 12); }

static void ambient_set_chord(ambient *a, int bank, int c)
{
    int v, k;
    for (v = 0; v < 6; v++) {
        voice *vo = &a->banks[bank][v];
        float pan;
        for (k = 0; k < 5; k++) osc_set(&vo->o[k], semis_hz(chords[c][v]) * partial_ratio[k], a->fs, random01(&a->seed) * 2 * PI);
        pan = 0.15f + 0.7f * random01(&a->seed);
        vo->pan_l = cosf(pan * PI / 2);
        vo->pan_r = sinf(pan * PI / 2);
        vo->lfo = random01(&a->seed);
        vo->lfo_rate = 0.03f + 0.06f * random01(&a->seed);
    }
}

static void ambient_init(ambient *a, float fs)
{
    static const float bell_seconds[3] = { 5, 2.5f, 1.2f };
    int b, v, k;
    memset(a, 0, sizeof *a);
    a->fs = fs;
    a->seed = 0x2545F491u;
    for (b = 0; b < 2; b++)
        for (v = 0; v < 6; v++) {
            voice *vo = &a->banks[b][v];
            for (k = 0; k < 5; k++) { vo->o[k].re = 1; vo->o[k].cr = 1; }
            vo->pan_l = vo->pan_r = 0.7f;
            vo->lfo_rate = 0.05f;
        }
    for (k = 0; k < 3; k++) {
        a->bell[k].re = 1;
        a->bell[k].cr = 1;
        a->bell_decay[k] = expf(-1 / (bell_seconds[k] * fs));
    }
    a->target[0] = 1;
    a->bell_pan = 0.5f;
    a->chord_len = (int)(26 * fs);
    a->fade_len = (int)(9 * fs);
    a->next_bell = (int)(6 * fs);
    ambient_set_chord(a, 0, 0);
}

static void ambient_control(ambient *a)
{
    float dt = (float)BLOCK / a->fs;
    int b, v, k;
    a->clock += BLOCK;
    if (a->target[a->active] == 1 && a->clock >= a->chord_len - a->fade_len) { /* start the cross-fade to a different chord */
        int next = a->chord;
        while (next == a->chord) next = pick(&a->seed, COUNT(chords));
        a->chord = next;
        ambient_set_chord(a, 1 - a->active, next);
        a->target[a->active] = 0;
        a->target[1 - a->active] = 1;
    }
    if (a->clock >= a->chord_len) {
        a->active = 1 - a->active;
        a->clock = a->fade_len;
    }
    for (b = 0; b < 2; b++) {
        float bank_gain;
        a->level[b] += clampf(a->target[b] - a->level[b], -dt / 9, dt / 9);
        bank_gain = sinf(a->level[b] * PI / 2) / 6; /* equal-power cross-fade */
        for (v = 0; v < 6; v++) {
            voice *vo = &a->banks[b][v];
            float g;
            vo->lfo += vo->lfo_rate * dt;
            g = bank_gain * (0.65f + 0.35f * sinf(2 * PI * vo->lfo));
            a->gains[(b * 6 + v) * 2] = g * vo->pan_l;
            a->gains[(b * 6 + v) * 2 + 1] = g * vo->pan_r;
            for (k = 0; k < 5; k++) osc_renorm(&vo->o[k]);
        }
    }
    a->next_bell -= BLOCK;
    if (a->next_bell <= 0) {
        float f = semis_hz(bell_notes[pick(&a->seed, COUNT(bell_notes))]);
        for (k = 0; k < 3; k++) osc_set(&a->bell[k], f * bell_ratio[k], a->fs, 0);
        a->bell_env[0] = 0.11f;
        a->bell_env[1] = 0.04f;
        a->bell_env[2] = 0.015f;
        a->bell_attack = 0;
        a->bell_pan = 0.2f + 0.6f * random01(&a->seed);
        a->next_bell = (int)((8 + 12 * random01(&a->seed)) * a->fs);
    }
    for (k = 0; k < 3; k++) osc_renorm(&a->bell[k]);
}

static void ambient_next(ambient *a, float *out_l, float *out_r)
{
    float l = 0, r = 0, bl = 0;
    int b, v, k;
    if (a->phase_in_block == 0) ambient_control(a);
    a->phase_in_block = (a->phase_in_block + 1) % BLOCK;
    for (b = 0; b < 2; b++) {
        if (!(a->level[b] > 0)) continue;
        for (v = 0; v < 6; v++) {
            float x = 0;
            for (k = 0; k < 5; k++) x += osc_next(&a->banks[b][v].o[k]) * partial_amp[k];
            l += x * a->gains[(b * 6 + v) * 2];
            r += x * a->gains[(b * 6 + v) * 2 + 1];
        }
    }
    a->bell_attack += 1 / (0.03f * a->fs); /* 30 ms soft strike */
    if (a->bell_attack > 1) a->bell_attack = 1;
    for (k = 0; k < 3; k++) {
        a->bell_env[k] *= a->bell_decay[k];
        bl += osc_next(&a->bell[k]) * a->bell_env[k];
    }
    bl *= a->bell_attack;
    *out_l = l + bl * (1 - a->bell_pan);
    *out_r = r + bl * a->bell_pan;
}

void bm_bass_hit(bm_bass *v, float level, float inc)
{
    v->env = level;
    v->inc = inc;
}

float bm_bass_next(bm_bass *v, float decay, float attack)
{
    float b;
    if (!(v->env > 1e-4f)) return 0;
    v->phase += v->inc;
    if (v->phase >= 1) v->phase -= 1;
    v->gain = v->env > v->gain ? v->gain + (v->env - v->gain) * attack : v->env;
    b = sinf(2 * PI * v->phase);
    v->env *= decay;
    return (b + 0.15f * b * b * b) * v->gain; /* a little odd harmonic so it shows on small speakers */
}

/* ---- Lo-fi ----
 * Generative lo-fi hip-hop for working: swung drums, jazzy electric-piano chords, a round bass,
 * a sparse melody, vinyl crackle and a dark low-pass. Chords, drum fills and melody change every bar. */

/* FM electric piano note (carrier:modulator 1:1, the modulation fades faster than the note). */
typedef struct { float phase, inc, env, index, decay, pan_l, pan_r; int wait; } ep_voice;

#define BPM 78.0f
#define SWING 0.6f /* the first 16th takes 60% of each 8th note */

typedef struct { int bass; int chord[4]; } bar_chord;
/* Four 1-bar chords per progression: bass MIDI note and chord voicing. */
static const bar_chord progressions[3][4] = {
    { { 38, { 53, 57, 60, 64 } }, { 43, { 53, 59, 64, 69 } }, { 36, { 52, 55, 59, 62 } }, { 45, { 55, 59, 60, 64 } } }, /* Dm9 G13 Cmaj9 Am9 */
    { { 41, { 52, 57, 60, 65 } }, { 40, { 50, 55, 59, 64 } }, { 38, { 48, 53, 57, 62 } }, { 36, { 47, 52, 55, 60 } } }, /* Fmaj7 Em7 Dm7 Cmaj7 */
    { { 41, { 52, 55, 57, 60 } }, { 36, { 52, 55, 59, 62 } }, { 41, { 52, 55, 57, 60 } }, { 43, { 50, 52, 55, 59 } } }, /* Fmaj9 Cmaj9 Fmaj9 G6/9 */
};
static const int melody_notes[6] = { 72, 74, 76, 79, 81, 84 }; /* C major pentatonic, above the chords */
/* Steps of the bar that get a kick; -1 = unused. */
static const int kick_patterns[5][3] = { { 0, 10, -1 }, { 0, 10, -1 }, { 0, 7, 10 }, { 0, 3, 10 }, { 0, 8, 10 } };

typedef struct {
    float fs, bar_len, eighth;
    uint32_t seed;
    ep_voice ep[16];
    float ep_decay, melody_decay, index_decay, attack;
    int bar, step, progression;
    float in_bar;
    int kicks[3];
    float hats[16];
    int melody[16];
    int restrike, bass_second, ghost;
    float kick_env, kick_phase, kick_freq;
    float snare_env, snare_phase, sn_hp, sn_lp, tone_env;
    float hat_env, hat_hp1, hat_hp2;
    bm_bass bass;
    float a_bass;
    float crackle, hiss, wow;
    float lp_l[2], lp_r[2];
    float d_kick, d_pitch, d_snare, d_tone, d_hat, d_bass, d_click;
    float a_sn_hp, a_sn_lp, a_hat, a_master, a_hiss;
} lofi;

static float decay_for(float seconds, float fs) { return expf(-1 / (seconds * fs)); }
static float pole_for(float hz, float fs) { return 1 - expf(-2 * PI * hz / fs); }
static float midi_hz(int midi) { return 440 * powf(2, (float)(midi - 69) / 12); }

static void lofi_init(lofi *s, float fs)
{
    int i;
    memset(s, 0, sizeof *s);
    s->fs = fs;
    s->bar_len = 4 * 60 / BPM * fs;
    s->eighth = s->bar_len / 8;
    s->seed = 0x6C078965u;
    for (i = 0; i < 16; i++) {
        s->ep[i].decay = 1;
        s->ep[i].pan_l = s->ep[i].pan_r = 0.7f;
    }
    s->kicks[0] = 0;
    s->kicks[1] = 10;
    s->kicks[2] = -1;
    s->bass_second = 10;
    s->kick_freq = 50;
    s->ep_decay = decay_for(1.6f, fs);
    s->melody_decay = decay_for(0.7f, fs);
    s->index_decay = decay_for(0.35f, fs);
    s->d_kick = decay_for(0.16f, fs);
    s->d_pitch = decay_for(0.035f, fs);
    s->d_snare = decay_for(0.11f, fs);
    s->d_tone = decay_for(0.04f, fs);
    s->d_hat = decay_for(0.03f, fs);
    s->d_bass = decay_for(0.55f, fs);
    s->a_bass = 1 - expf(-1 / (0.004f * fs));
    s->d_click = decay_for(0.0008f, fs);
    s->a_sn_hp = pole_for(900, fs);
    s->a_sn_lp = pole_for(5000, fs);
    s->a_hat = pole_for(6000, fs);
    s->a_master = pole_for(6500, fs);
    s->a_hiss = pole_for(3000, fs);
}

static void lofi_play(lofi *s, int midi, float velocity, float pan, int wait, int melodic)
{
    int v = 0, i;
    ep_voice *e;
    for (i = 0; i < 16; i++)
        if (s->ep[i].env < s->ep[v].env) v = i; /* steal the quietest voice */
    e = &s->ep[v];
    e->phase = 0;
    e->inc = midi_hz(midi) / s->fs;
    e->env = velocity;
    e->index = 1.3f * velocity + 0.3f;
    e->decay = melodic ? s->melody_decay : s->ep_decay;
    e->pan_l = cosf(pan * PI / 2);
    e->pan_r = sinf(pan * PI / 2);
    e->wait = wait;
}

static void lofi_new_bar(lofi *s)
{
    int i;
    if (s->bar % 8 == 0) s->progression = pick(&s->seed, COUNT(progressions));
    memcpy(s->kicks, kick_patterns[pick(&s->seed, COUNT(kick_patterns))], sizeof s->kicks);
    for (i = 0; i < 16; i++) {
        if (i % 2 == 0) s->hats[i] = 0.5f + 0.25f * random01(&s->seed);
        else s->hats[i] = random01(&s->seed) < 0.3f ? 0.25f * random01(&s->seed) + 0.1f : 0;
    }
    s->restrike = random01(&s->seed) < 0.5f;
    s->bass_second = random01(&s->seed) < 0.7f ? 10 : 8;
    s->ghost = random01(&s->seed) < 0.2f;
    memset(s->melody, 0, sizeof s->melody);
    if (random01(&s->seed) < 0.55f) {
        int n = pick(&s->seed, COUNT(melody_notes));
        int notes = 2 + (int)(random01(&s->seed) * 3);
        for (i = 0; i < notes; i++) {
            n += (int)(random01(&s->seed) * 3) - 1; /* small steps */
            if (n < 0) n = 0;
            if (n > COUNT(melody_notes) - 1) n = COUNT(melody_notes) - 1;
            s->melody[2 * ((int)(random01(&s->seed) * 8) % 8)] = melody_notes[n];
        }
    }
}

static void lofi_trigger(lofi *s, int step)
{
    const bar_chord *c;
    int i;
    if (step == 0) lofi_new_bar(s);
    c = &progressions[s->progression][s->bar % 4];
    if (step == 0 || (step == 7 && s->restrike)) {
        float vel = step == 0 ? 0.11f : 0.07f;
        for (i = 0; i < 4; i++) {
            float velocity = vel * (0.85f + 0.3f * random01(&s->seed));
            lofi_play(s, c->chord[i], velocity, 0.3f + 0.4f * (float)i / 3, (int)((float)i * 0.012f * s->fs), 0);
        }
    }
    if (s->melody[step] > 0) {
        float pan = 0.45f + 0.1f * random01(&s->seed);
        lofi_play(s, s->melody[step], 0.09f, pan, 0, 1);
    }
    if (step == s->kicks[0] || step == s->kicks[1] || step == s->kicks[2]) {
        s->kick_env = 0.55f;
        s->kick_freq = 130;
        s->kick_phase = 0;
    }
    if (step == 4 || step == 12 || (step == 15 && s->ghost)) {
        s->snare_env = step == 15 ? 0.08f : 0.3f * (0.9f + 0.2f * random01(&s->seed));
        s->tone_env = s->snare_env;
        s->snare_phase = 0; /* the tone starts from zero, not mid-wave */
    }
    if (s->hats[step] > 0) s->hat_env = s->hats[step] * 0.12f;
    if (step == 0 || step == s->bass_second) bm_bass_hit(&s->bass, step == 0 ? 0.32f : 0.24f, midi_hz(c->bass) / s->fs);
}

static void lofi_next(lofi *s, float *out_l, float *out_r)
{
    float target, pitch, l = 0, r = 0, drums = 0, w, hat = 0, vinyl;
    int i;
    /* Sequencer: 16 swung steps per bar. */
    target = (float)(s->step / 2) * s->eighth + (s->step % 2 == 1 ? SWING * s->eighth : 0);
    if (s->in_bar >= target && s->step < 16) {
        lofi_trigger(s, s->step);
        s->step++;
    }
    s->in_bar += 1;
    if (s->in_bar >= s->bar_len) {
        s->in_bar -= s->bar_len;
        s->step = 0;
        s->bar++;
    }

    s->wow += 0.4f / s->fs;
    if (s->wow >= 1) s->wow -= 1;
    pitch = 1 + 0.0025f * sinf(2 * PI * s->wow); /* tape wobble */
    s->attack += 1 / (0.003f * s->fs);
    if (s->attack > 1) s->attack = 1;
    for (i = 0; i < 16; i++) {
        ep_voice *e = &s->ep[i];
        float p, x;
        if (!(e->env > 1e-4f)) continue;
        if (e->wait > 0) {
            e->wait--;
            continue;
        }
        p = 2 * PI * e->phase;
        x = sinf(p + e->index * sinf(p)) * e->env;
        e->phase += e->inc * pitch;
        if (e->phase >= 1) e->phase -= 1;
        e->env *= e->decay;
        e->index *= s->index_decay;
        l += x * e->pan_l;
        r += x * e->pan_r;
    }
    if (s->kick_env > 1e-4f) {
        s->kick_freq = 48 + (s->kick_freq - 48) * s->d_pitch;
        s->kick_phase += s->kick_freq / s->fs;
        if (s->kick_phase >= 1) s->kick_phase -= 1;
        drums += sinf(2 * PI * s->kick_phase) * s->kick_env;
        s->kick_env *= s->d_kick;
    }
    w = random01(&s->seed) * 2 - 1;
    if (s->snare_env > 1e-4f) {
        s->sn_hp += s->a_sn_hp * (w - s->sn_hp);
        s->sn_lp += s->a_sn_lp * ((w - s->sn_hp) - s->sn_lp);
        s->snare_phase += 185 / s->fs;
        if (s->snare_phase >= 1) s->snare_phase -= 1;
        drums += s->sn_lp * s->snare_env + sinf(2 * PI * s->snare_phase) * s->tone_env * 0.5f;
        s->snare_env *= s->d_snare;
        s->tone_env *= s->d_tone;
    }
    if (s->hat_env > 1e-4f) {
        float h1;
        s->hat_hp1 += s->a_hat * (w - s->hat_hp1);
        h1 = w - s->hat_hp1;
        s->hat_hp2 += s->a_hat * (h1 - s->hat_hp2);
        hat = (h1 - s->hat_hp2) * s->hat_env;
        s->hat_env *= s->d_hat;
    }
    drums += bm_bass_next(&s->bass, s->d_bass, s->a_bass);
    if (random01(&s->seed) < 5 / s->fs) s->crackle = 0.05f + 0.15f * random01(&s->seed); /* vinyl */
    s->crackle *= s->d_click;
    s->hiss += s->a_hiss * (w - s->hiss);
    vinyl = w * s->crackle + s->hiss * 0.012f;
    l += drums + hat * 0.8f + vinyl;
    r += drums + hat * 1.2f + vinyl;
    /* Dark two-pole low-pass on the whole mix. */
    s->lp_l[0] += s->a_master * (l - s->lp_l[0]);
    s->lp_l[1] += s->a_master * (s->lp_l[0] - s->lp_l[1]);
    s->lp_r[0] += s->a_master * (r - s->lp_r[0]);
    s->lp_r[1] += s->a_master * (s->lp_r[0] - s->lp_r[1]);
    *out_l = s->lp_l[1] * s->attack * 0.6f; /* ~-20 dBFS RMS, peaks ~-4 dB */
    *out_r = s->lp_r[1] * s->attack * 0.6f;
}

/* ---- The noises, and the generator the apps use ----
 * Each channel has its own noise: uncorrelated left and right sound wide, around the listener. */

typedef struct {
    uint32_t seed;
    float b0, b1, b2, brown;
    float hp, lp, drop;
} channel;

static float white(channel *c) { return (float)(int32_t)xorshift(&c->seed) * (1 / 2147483648.0f); } /* -1...1 */

static float pink(channel *c, float w) /* Paul Kellet's economy filter, -3 dB/octave */
{
    c->b0 = 0.99765f * c->b0 + w * 0.0990460f;
    c->b1 = 0.96300f * c->b1 + w * 0.2965164f;
    c->b2 = 0.57000f * c->b2 + w * 1.0526913f;
    return (c->b0 + c->b1 + c->b2 + w * 0.1848f) * 0.25f;
}

static float brown(channel *c, float w) /* leaky integrator, -6 dB/octave */
{
    c->brown = (c->brown + 0.02f * w) / 1.02f;
    return c->brown * 3.5f;
}

struct bm_sound {
    volatile int32_t kind;
    volatile float target; /* written by the UI, followed smoothly */
    float gain;
    channel l, r;
    float wave, period, breath_time;
    ambient music;
    lofi beats;
    float fs, smooth, drop_rate, drop_decay, rain_low, rain_high;
};

/* Swell 0.12...1: rises during `rise` of the cycle, then a longer fall. */
static float swell(float phase, float rise)
{
    float p = phase - floorf(phase);
    float x = p < rise ? p / rise : 1 - (p - rise) / (1 - rise);
    return 0.12f + 0.88f * x * x * (3 - 2 * x);
}

float bm_breath_period(float seconds)
{
    float p = 10 + seconds / 1200 * 3.3f;
    return p < 13.3f ? p : 13.3f;
}

bm_sound *bm_sound_new(float fs)
{
    bm_sound *s = (bm_sound *)calloc(1, sizeof *s);
    if (!s) return 0;
    s->kind = BM_SOUND_BROWN;
    s->target = 0.5f;
    s->l.seed = 0x12345678u;
    s->r.seed = 0x9E3779B9u;
    s->period = 9;
    s->fs = fs;
    ambient_init(&s->music, fs);
    lofi_init(&s->beats, fs);
    s->smooth = 1 - expf(-1 / (0.05f * fs));       /* ~50 ms gain glide: no clicks */
    s->drop_rate = 40 / fs;                         /* droplets per sample per channel */
    s->drop_decay = expf(-1 / (0.004f * fs));       /* 4 ms droplet tail */
    s->rain_low = 1 - expf(-2 * PI * 400 / fs);     /* rain band: 400 Hz - 7 kHz */
    s->rain_high = 1 - expf(-2 * PI * 7000 / fs);
    return s;
}

void bm_sound_free(bm_sound *s) { free(s); }
void bm_sound_set_kind(bm_sound *s, int32_t kind) { s->kind = kind; }
void bm_sound_set_volume(bm_sound *s, float volume) { s->target = volume; }
int32_t bm_sound_kind(const bm_sound *s) { return s->kind; }
float bm_sound_volume(const bm_sound *s) { return s->target; }

static float noise_sample(bm_sound *s, int32_t kind, channel *c, float env)
{
    float w = white(c);
    switch (kind) {
    case BM_SOUND_PINK:
        return pink(c, w) * 0.25f;
    case BM_SOUND_BROWN:
        return brown(c, w) * 0.55f;
    case BM_SOUND_RAIN: {
        float p = pink(c, w), x;
        if ((w + 1) * 0.5f < s->drop_rate) c->drop = 0.3f + 0.7f * fabsf(white(c));
        c->drop *= s->drop_decay;
        x = p * 0.6f + white(c) * c->drop;
        c->hp += s->rain_low * (x - c->hp);
        c->lp += s->rain_high * ((x - c->hp) - c->lp);
        return c->lp * 0.7f;
    }
    case BM_SOUND_OCEAN:
    case BM_SOUND_BREATHE: {
        float x = brown(c, w) * 0.6f + pink(c, w) * 0.4f;
        float a = 1 - expf(-2 * PI * (250 + 2200 * env * env) / s->fs); /* brighter at the crest */
        c->lp += a * (x - c->lp);
        return c->lp * env * 0.7f;
    }
    default:
        return 0; /* the music is rendered in bm_sound_render: one source for both channels */
    }
}

void bm_sound_render(bm_sound *s, float *out_l, float *out_r, int32_t frames)
{
    int32_t i;
    for (i = 0; i < frames; i++) {
        int32_t kind = s->kind;
        float e_l = 1, e_r = 1;
        if (kind == BM_SOUND_OCEAN) {
            s->wave += 1 / (s->period * s->fs);
            if (s->wave >= 1) { /* next wave in 7-12 s */
                s->wave -= 1;
                s->period = 7 + 5 * fabsf(white(&s->l));
            }
            e_l = swell(s->wave, 0.3f);
            e_r = swell(s->wave + 0.06f, 0.3f); /* the wave reaches one ear a little later */
        } else if (kind == BM_SOUND_BREATHE) {
            /* Breath-paced swell (in 40%, out 60%): 6 breaths/min, slowing to 4.5/min over 20 minutes. */
            s->breath_time += 1 / s->fs;
            s->wave += 1 / (s->period * s->fs);
            if (s->wave >= 1) {
                s->wave -= 1;
                s->period = bm_breath_period(s->breath_time);
            }
            e_l = e_r = swell(s->wave, 0.4f);
        }
        s->gain += (s->target - s->gain) * s->smooth;
        if (kind == BM_SOUND_AMBIENT432 || kind == BM_SOUND_LOFI) {
            float a, b;
            if (kind == BM_SOUND_LOFI) lofi_next(&s->beats, &a, &b);
            else ambient_next(&s->music, &a, &b);
            out_l[i] = clampf(a * s->gain, -1, 1);
            out_r[i] = clampf(b * s->gain, -1, 1);
            continue;
        }
        out_l[i] = clampf(noise_sample(s, kind, &s->l, e_l) * s->gain, -1, 1);
        out_r[i] = clampf(noise_sample(s, kind, &s->r, e_r) * s->gain, -1, 1);
    }
}
