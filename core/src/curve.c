/* Bands, the EQ curve, the headphone-correction parser and auto mode. */
#include "bassment_core.h"

#include <math.h>
#include <string.h>

#define PI 3.14159265358979323846

static int has_gain(int32_t kind) { return kind == BM_PEAK || kind == BM_LOW_SHELF || kind == BM_HIGH_SHELF; }
static int has_q(int32_t kind) { return kind == BM_PEAK || kind == BM_BAND_PASS || kind == BM_NOTCH; }
static double clampd(double x, double lo, double hi) { return x < lo ? lo : x > hi ? hi : x; }
static float clampf(float x, float lo, float hi) { return x < lo ? lo : x > hi ? hi : x; }

void bm_biquad(const bm_band *band, double fs, double out[5])
{
    double f0, A, w0, c, s, q, al, sa, b0, b1, b2, a0, a1, a2;
    if (!band->on) {
        out[0] = 1; out[1] = out[2] = out[3] = out[4] = 0;
        return;
    }
    f0 = clampd(band->freq, 10, fs * 0.45);
    A = pow(10, (has_gain(band->kind) ? band->gain : 0) / 40.0);
    w0 = 2 * PI * f0 / fs;
    c = cos(w0);
    s = sin(w0);
    q = has_q(band->kind) ? (band->q > 0.1f ? band->q : 0.1) : 1 / sqrt(2.0);
    al = s / (2 * q);
    sa = 2 * sqrt(A) * al;
    switch (band->kind) {
    case BM_PEAK:
        b0 = 1 + al * A; b1 = -2 * c; b2 = 1 - al * A;
        a0 = 1 + al / A; a1 = -2 * c; a2 = 1 - al / A;
        break;
    case BM_LOW_SHELF:
        b0 = A * ((A + 1) - (A - 1) * c + sa); b1 = 2 * A * ((A - 1) - (A + 1) * c); b2 = A * ((A + 1) - (A - 1) * c - sa);
        a0 = (A + 1) + (A - 1) * c + sa; a1 = -2 * ((A - 1) + (A + 1) * c); a2 = (A + 1) + (A - 1) * c - sa;
        break;
    case BM_HIGH_SHELF:
        b0 = A * ((A + 1) + (A - 1) * c + sa); b1 = -2 * A * ((A - 1) + (A + 1) * c); b2 = A * ((A + 1) + (A - 1) * c - sa);
        a0 = (A + 1) - (A - 1) * c + sa; a1 = 2 * ((A - 1) - (A + 1) * c); a2 = (A + 1) - (A - 1) * c - sa;
        break;
    case BM_LOW_PASS:
        b0 = (1 - c) / 2; b1 = 1 - c; b2 = (1 - c) / 2;
        a0 = 1 + al; a1 = -2 * c; a2 = 1 - al;
        break;
    case BM_HIGH_PASS:
        b0 = (1 + c) / 2; b1 = -(1 + c); b2 = (1 + c) / 2;
        a0 = 1 + al; a1 = -2 * c; a2 = 1 - al;
        break;
    case BM_BAND_PASS:
        b0 = al; b1 = 0; b2 = -al;
        a0 = 1 + al; a1 = -2 * c; a2 = 1 - al;
        break;
    default: /* notch */
        b0 = 1; b1 = -2 * c; b2 = 1;
        a0 = 1 + al; a1 = -2 * c; a2 = 1 - al;
        break;
    }
    out[0] = b0 / a0; out[1] = b1 / a0; out[2] = b2 / a0; out[3] = a1 / a0; out[4] = a2 / a0;
}

static double mag2(double x0, double x1, double x2, double w)
{
    double re = x0 + x1 * cos(w) + x2 * cos(2 * w);
    double im = x1 * sin(w) + x2 * sin(2 * w);
    return re * re + im * im;
}

double bm_band_db(const bm_band *band, double f, double fs)
{
    double k[5], w, num, den;
    if (!band->on) return 0;
    bm_biquad(band, fs, k);
    w = 2 * PI * f / fs;
    num = mag2(k[0], k[1], k[2], w);
    den = mag2(1, k[3], k[4], w);
    return 10 * log10((num > 1e-20 ? num : 1e-20) / (den > 1e-20 ? den : 1e-20));
}

double bm_response_db(const bm_band *bands, int32_t n, float preamp, double f, double fs)
{
    double db = preamp;
    int32_t i;
    for (i = 0; i < n; i++) db += bm_band_db(&bands[i], f, fs);
    return db;
}

float bm_auto_preamp(const bm_band *bands, int32_t n)
{
    double peak = 0;
    int i;
    for (i = 0; i < 120; i++) {
        double db = bm_response_db(bands, n, 0, 20 * pow(1000, i / 119.0), 48000);
        if (db > peak) peak = db;
    }
    return (float)-(peak < 24 ? peak : 24);
}

float bm_q_to_octaves(float q)
{
    double x = 2 / log(2.0) * asinh(1 / (2 * (q > 0.1f ? (double)q : 0.1)));
    return (float)clampd(x, 0.05, 5);
}

/* ---- Headphone correction (AutoEQ) ---- */

/* A whole token as a number, whatever the C locale is. Returns 0 if it is not one. */
static int parse_number(const char *s, size_t len, float *out)
{
    size_t i = 0;
    double v = 0, scale = 1;
    int neg = 0, digits = 0;
    if (i < len && (s[i] == '+' || s[i] == '-')) neg = s[i++] == '-';
    for (; i < len && s[i] >= '0' && s[i] <= '9'; i++, digits++) v = v * 10 + (s[i] - '0');
    if (i < len && s[i] == '.') {
        for (i++; i < len && s[i] >= '0' && s[i] <= '9'; i++, digits++) {
            scale /= 10;
            v += (s[i] - '0') * scale;
        }
    }
    if (!digits) return 0;
    if (i < len && (s[i] == 'e' || s[i] == 'E')) {
        int eneg = 0, e = 0, edigits = 0;
        i++;
        if (i < len && (s[i] == '+' || s[i] == '-')) eneg = s[i++] == '-';
        for (; i < len && s[i] >= '0' && s[i] <= '9' && e < 1000; i++, edigits++) e = e * 10 + (s[i] - '0');
        if (!edigits) return 0;
        v *= pow(10, eneg ? -e : e);
    }
    if (i != len) return 0;
    *out = (float)(neg ? -v : v);
    return 1;
}

typedef struct { const char *s; size_t len; } token;

static int token_is(token t, const char *word) { return strlen(word) == t.len && memcmp(t.s, word, t.len) == 0; }

/* The number after the token `key`, e.g. "Fc 105". */
static int number_after(const token *t, int count, const char *key, float *out)
{
    int i;
    for (i = 0; i < count; i++)
        if (token_is(t[i], key)) return i + 1 < count && parse_number(t[i + 1].s, t[i + 1].len, out);
    return 0;
}

static int kind_of(token t)
{
    if (token_is(t, "PK")) return BM_PEAK;
    if (token_is(t, "LS") || token_is(t, "LSC")) return BM_LOW_SHELF;
    if (token_is(t, "HS") || token_is(t, "HSC")) return BM_HIGH_SHELF;
    if (token_is(t, "LP") || token_is(t, "LPQ")) return BM_LOW_PASS;
    if (token_is(t, "HP") || token_is(t, "HPQ")) return BM_HIGH_PASS;
    if (token_is(t, "NO")) return BM_NOTCH;
    if (token_is(t, "BP")) return BM_BAND_PASS;
    return -1;
}

int32_t bm_parse_autoeq(const char *text, bm_band *out, int32_t max)
{
    int32_t n = 0;
    const char *p = text;
    while (*p && n < max) {
        /* One line, split on spaces: "Filter 1: ON PK Fc 105 Hz Gain -2.0 dB Q 0.70" */
        token t[24];
        int count = 0, on = -1, kind, i;
        float fc, gain = 0, q = 0.71f;
        while (*p && *p != '\n' && *p != '\r') {
            const char *start;
            while (*p == ' ' || *p == '\t') p++;
            start = p;
            while (*p && *p != ' ' && *p != '\t' && *p != '\n' && *p != '\r') p++;
            if (p > start && count < 24) {
                t[count].s = start;
                t[count].len = (size_t)(p - start);
                count++;
            }
        }
        while (*p == '\n' || *p == '\r') p++;
        if (count == 0 || !token_is(t[0], "Filter")) continue;
        for (i = 0; i < count && on < 0; i++)
            if (token_is(t[i], "ON")) on = i;
        if (on < 0 || on + 1 >= count) continue;
        kind = kind_of(t[on + 1]);
        if (kind < 0 || !number_after(t, count, "Fc", &fc)) continue;
        number_after(t, count, "Gain", &gain);
        number_after(t, count, "Q", &q);
        out[n].kind = kind;
        out[n].freq = fc;
        out[n].gain = gain;
        out[n].q = q;
        out[n].on = 1;
        n++;
    }
    return n;
}

/* ---- Auto mode ---- */

static float band_sum(const float *mags, int32_t bins, double fs, double f0, double f1)
{
    double n = bins * 2.0;
    int32_t b0 = (int32_t)(f0 / fs * n), b1 = (int32_t)(f1 / fs * n), i;
    float sum = 0;
    if (b0 < 1) b0 = 1;
    if (b1 > bins - 1) b1 = bins - 1;
    for (i = b0; i <= b1; i++) sum += mags[i];
    return sum;
}

int32_t bm_balance(const float *mags, int32_t bins, double fs, float *low, float *high)
{
    float n = bins * 2.0f;
    float lo = band_sum(mags, bins, fs, 30, 150);
    float mid = band_sum(mags, bins, fs, 150, 2000);
    float hi = band_sum(mags, bins, fs, 2000, 12000);
    /* Below roughly -50 dBFS there is no music to judge (pause, silence, fade). */
    if (!(lo + mid + hi > 1e-5f * n * n / 4) || !(mid > 0)) return 0;
    *low = 10 * log10f((lo > 1e-12f ? lo : 1e-12f) / mid);
    *high = 10 * log10f((hi > 1e-12f ? hi : 1e-12f) / mid);
    return 1;
}

static float auto_step(float current, float deviation, int learned, float dt)
{
    float target = learned ? clampf(-deviation * BM_AUTO_STRENGTH, -BM_AUTO_LIMIT, BM_AUTO_LIMIT) : 0;
    float max_step = BM_AUTO_SLEW * dt;
    return current + clampf(target - current, -max_step, max_step);
}

void bm_auto_update(bm_auto *a, float low, float high, float dt)
{
    float k, alpha;
    a->samples++;
    k = dt / 12 < 1 ? dt / 12 : 1;
    if (a->has_short) {
        a->short_low += (low - a->short_low) * k;
        a->short_high += (high - a->short_high) * k;
    } else {
        a->short_low = low;
        a->short_high = high;
        a->has_short = 1;
    }
    /* Plain mean of everything heard until it spans ~20 min, then a moving average. */
    alpha = dt / 1200 > 1.0f / a->samples ? dt / 1200 : 1.0f / a->samples;
    if (a->has_reference) {
        a->reference_low += (low - a->reference_low) * alpha;
        a->reference_high += (high - a->reference_high) * alpha;
    } else {
        a->reference_low = low;
        a->reference_high = high;
        a->has_reference = 1;
    }
    {
        int learned = a->samples * dt >= 60; /* judge nothing before a minute of music */
        a->bass = auto_step(a->bass, a->short_low - a->reference_low, learned, dt);
        a->treble = auto_step(a->treble, a->short_high - a->reference_high, learned, dt);
    }
}
