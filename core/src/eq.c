/* The equalizer that runs on the audio, and the adaptive bass in front of it. */
#include "bassment_core.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

#define PI 3.14159265358979323846
#define BLOCK 512

/* Swaps a value between threads, with everything written before it visible to whoever takes it. */
#if defined(_MSC_VER)
#include <intrin.h>
typedef volatile long shared_int;
#define SWAP(p, v) ((int)_InterlockedExchange((p), (v)))
#define PEEK(p) ((int)_InterlockedOr((p), 0))
#else
typedef int shared_int;
#define SWAP(p, v) __atomic_exchange_n((p), (v), __ATOMIC_ACQ_REL)
#define PEEK(p) __atomic_load_n((p), __ATOMIC_ACQUIRE)
#endif

/* ---- Equalizer ---- */

typedef struct {
    double k[BM_MAX_BANDS][5]; /* bm_biquad */
    int32_t kind[BM_MAX_BANDS], on[BM_MAX_BANDS];
    float freq[BM_MAX_BANDS];
    int32_t n;
    float gain;                /* preamp, linear */
} settings;

typedef struct {
    settings s;
    double z[BM_MAX_BANDS][4]; /* per band: left z1, z2, right z1, z2 */
} bank;

#define FRESH 4 /* set in "handed" while the slot holds settings the audio thread has not taken */

struct bm_eq {
    double fs;
    /* Three slots: one the caller writes, one the audio thread reads, one in between. */
    settings slot[3];
    int writing, reading;
    shared_int handed;
    /* Audio thread only. */
    bank bank[2];
    int current, fading, started;
    int settle, fade, length; /* samples: silent run left, fade done, whole fade */
    float l[BLOCK], r[BLOCK];
};

bm_eq *bm_eq_new(double fs)
{
    bm_eq *e = (bm_eq *)calloc(1, sizeof *e);
    int i;
    if (!e) return NULL;
    e->fs = fs;
    for (i = 0; i < 3; i++) e->slot[i].gain = 1;
    e->bank[0].s.gain = e->bank[1].s.gain = 1;
    e->writing = 0;
    e->reading = 1;
    e->handed = 2;
    return e;
}

void bm_eq_free(bm_eq *e) { free(e); }

void bm_eq_set(bm_eq *e, const bm_band *bands, int32_t n, float preamp)
{
    settings *s = &e->slot[e->writing];
    int32_t i;
    memset(s, 0, sizeof *s); /* also what lies between the fields: settings are compared as bytes */
    s->n = n < 0 ? 0 : n > BM_MAX_BANDS ? BM_MAX_BANDS : n;
    s->gain = (float)pow(10, preamp / 20.0);
    for (i = 0; i < s->n; i++) {
        bm_biquad(&bands[i], e->fs, s->k[i]);
        s->kind[i] = bands[i].kind;
        s->freq[i] = bands[i].freq;
        s->on[i] = bands[i].on != 0;
    }
    e->writing = SWAP(&e->handed, e->writing | FRESH) & 3;
}

static int same_filters(const settings *a, const settings *b)
{
    int32_t i;
    if (a->n != b->n) return 0;
    for (i = 0; i < a->n; i++)
        if (a->kind[i] != b->kind[i] || a->freq[i] != b->freq[i] || a->on[i] != b->on[i]) return 0;
    return 1;
}

/* Takes the newest settings, unless a fade is still running.
 * Swapping filters while sound goes through them makes the waveform jump: a click. So a change runs as a
 * second bank beside the first, and the output fades from one to the other. */
static void take(bm_eq *e)
{
    const settings *s;
    bank *cur = &e->bank[e->current], *next = &e->bank[1 - e->current];
    if (e->fading || !(PEEK(&e->handed) & FRESH)) return;
    e->reading = SWAP(&e->handed, e->reading) & 3;
    s = &e->slot[e->reading];
    if (!e->started) { cur->s = *s; return; }
    if (memcmp(s, &cur->s, sizeof *s) == 0) return;
    if (same_filters(s, &cur->s)) {
        /* Same filters, other values (a slider): they carry on from the memory of the old ones. */
        memcpy(next->z, cur->z, sizeof next->z);
        e->settle = 0;
        e->length = (int)(e->fs * 0.02);
    } else {
        memset(next->z, 0, sizeof next->z); /* other filters start from nothing: let them settle unheard */
        e->settle = (int)(e->fs * 0.06);
        e->length = (int)(e->fs * 0.06);
    }
    next->s = *s;
    e->fade = 0;
    e->fading = 1;
}

static void run_filter(const double k[5], double z[2], float *x, int n)
{
    double b0 = k[0], b1 = k[1], b2 = k[2], a1 = k[3], a2 = k[4], z1 = z[0], z2 = z[1];
    int i;
    for (i = 0; i < n; i++) { /* transposed direct form II */
        double v = x[i], y = b0 * v + z1;
        z1 = b1 * v - a1 * y + z2;
        z2 = b2 * v - a2 * y;
        x[i] = (float)y;
    }
    /* Denormals after a long silence would cost CPU. */
    z[0] = fabs(z1) < 1e-25 ? 0 : z1;
    z[1] = fabs(z2) < 1e-25 ? 0 : z2;
}

static void run_bank(bank *b, float *l, float *r, int n)
{
    int32_t i;
    if (b->s.gain != 1)
        for (i = 0; i < n; i++) { l[i] *= b->s.gain; r[i] *= b->s.gain; }
    for (i = 0; i < b->s.n; i++) {
        if (!b->s.on[i]) continue;
        run_filter(b->s.k[i], b->z[i], l, n);
        run_filter(b->s.k[i], b->z[i] + 2, r, n);
    }
}

void bm_eq_process(bm_eq *e, float *left, float *right, int32_t frames)
{
    int32_t at;
    for (at = 0; at < frames; at += BLOCK) {
        int m = frames - at < BLOCK ? frames - at : BLOCK, i;
        float *l = left + at, *r = right + at;
        take(e);
        e->started = 1;
        if (!e->fading) { run_bank(&e->bank[e->current], l, r, m); continue; }
        memcpy(e->l, l, m * sizeof *l);
        memcpy(e->r, r, m * sizeof *r);
        run_bank(&e->bank[1 - e->current], e->l, e->r, m);
        run_bank(&e->bank[e->current], l, r, m);
        for (i = 0; i < m; i++) {
            float k;
            if (e->settle > 0) { e->settle--; continue; }
            k = e->fade >= e->length ? 1 : 0.5f - 0.5f * cosf((float)PI * e->fade / e->length);
            e->fade++;
            l[i] += (e->l[i] - l[i]) * k;
            r[i] += (e->r[i] - r[i]) * k;
        }
        if (e->fade >= e->length) { e->current = 1 - e->current; e->fading = 0; }
    }
}

/* ---- Adaptive bass ---- */

struct bm_adaptive_bass {
    shared_int active;
    float b, a1, a2, attack, release, ramp;
    float left[2], right[2], envelope, mix; /* audio thread only */
};

bm_adaptive_bass *bm_adaptive_bass_new(double fs)
{
    bm_adaptive_bass *s = (bm_adaptive_bass *)calloc(1, sizeof *s);
    double w = 2 * PI * 74 / fs, alpha = sin(w) / (2 * 0.85);
    if (!s) return NULL;
    s->b = (float)(alpha / (1 + alpha));
    s->a1 = (float)(-2 * cos(w) / (1 + alpha));
    s->a2 = (float)((1 - alpha) / (1 + alpha));
    s->attack = (float)(1 - exp(-1 / (fs * 0.008)));
    s->release = (float)(1 - exp(-1 / (fs * 0.16)));
    s->ramp = (float)(1 / (fs * 0.04));
    return s;
}

void bm_adaptive_bass_free(bm_adaptive_bass *s) { free(s); }

void bm_adaptive_bass_set(bm_adaptive_bass *s, int32_t on) { SWAP(&s->active, on != 0); }

static float band(const bm_adaptive_bass *s, float z[2], float x)
{
    float y = s->b * x + z[0];
    z[0] = z[1] - s->a1 * y;
    z[1] = -s->b * x - s->a2 * y;
    return y;
}

void bm_adaptive_bass_process(bm_adaptive_bass *s, float *l, float *r, int32_t frames)
{
    int on = PEEK(&s->active);
    int32_t i;
    if (!on && s->mix <= 0) return;
    for (i = 0; i < frames; i++) {
        float lo = band(s, s->left, l[i]), ro = band(s, s->right, r[i]);
        float al = fabsf(lo), ar = fabsf(ro), peak = al > ar ? al : ar, amount;
        s->envelope += (peak - s->envelope) * (peak > s->envelope ? s->attack : s->release);
        s->mix += on ? s->ramp : -s->ramp;
        if (s->mix > 1) s->mix = 1;
        if (s->mix < 0) s->mix = 0;
        /* Up to 4 dB on lean passages. Back off as the bass approaches full scale. */
        amount = s->mix * 0.58f / (1 + 40 * s->envelope * s->envelope);
        l[i] += lo * amount;
        r[i] += ro * amount;
    }
    if (!on && s->mix <= 0) {
        s->left[0] = s->left[1] = s->right[0] = s->right[1] = s->envelope = s->mix = 0;
    }
}
