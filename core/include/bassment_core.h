/* Bassment core: the parts of Bassment that are plain arithmetic and are the same on every platform.
 *
 * The macOS app (Swift) and the Windows app (C#) both call this library, so the equalizer, the
 * headphone-correction parser, auto mode and the sleep sounds exist once. Everything that talks to
 * the operating system (capture, playback, devices, UI) stays in each app.
 *
 * C99, no dependencies beyond <math.h>. Nothing here allocates except the bm_..._new
 * functions, and nothing takes a lock, so all but bm_..._new / bm_..._free may be called on an audio thread.
 * The built-in presets are data, not code: see presets.json next to this folder.
 */
#ifndef BASSMENT_CORE_H
#define BASSMENT_CORE_H

#include <stdint.h>

#if defined(_WIN32) && defined(BM_BUILD_DLL)
#define BM_API __declspec(dllexport)
#else
#define BM_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* ---- Bands and the EQ curve ---- */

/* Filter kinds, in the order both apps list them. */
enum {
    BM_PEAK = 0,
    BM_LOW_SHELF = 1,
    BM_HIGH_SHELF = 2,
    BM_LOW_PASS = 3,
    BM_HIGH_PASS = 4,
    BM_BAND_PASS = 5,
    BM_NOTCH = 6
};

#define BM_MAX_BANDS 32

typedef struct bm_band {
    int32_t kind; /* BM_PEAK ... BM_NOTCH */
    float freq;   /* Hz */
    float gain;   /* dB; used by peak and the shelves */
    float q;      /* used by peak, band pass and notch; the others are Butterworth */
    int32_t on;   /* 0 = bypassed */
} bm_band;

/* RBJ cookbook biquad for one band at sample rate fs, normalized so a0 = 1:
 * out = { b0, b1, b2, a1, a2 }. A bypassed band gives the identity filter. */
BM_API void bm_biquad(const bm_band *band, double fs, double out[5]);

/* Gain of one band at frequency f, in dB. */
BM_API double bm_band_db(const bm_band *band, double f, double fs);

/* Gain of a whole preset (preamp plus n bands) at frequency f, in dB. */
BM_API double bm_response_db(const bm_band *bands, int32_t n, float preamp, double f, double fs);

/* Negative gain (dB) that keeps the curve's highest point at 0 dB, so boosts never clip. */
BM_API float bm_auto_preamp(const bm_band *bands, int32_t n);

/* ---- The equalizer that runs on the audio ---- */

/* The preset's filters, in series, exactly as bm_response_db draws them. A change of preset never clicks:
 * the new filters run beside the old ones and the output fades over (60 ms after 60 ms of settling; 20 ms
 * when only values changed, as with a slider). A change that comes during a fade waits; the newest wins. */
typedef struct bm_eq bm_eq;

BM_API bm_eq *bm_eq_new(double fs); /* no bands: leaves the sound alone */
BM_API void bm_eq_free(bm_eq *eq);

/* At most BM_MAX_BANDS bands, preamp in dB. May run while another thread is in bm_eq_process, but not from
 * two threads at once. Before the first bm_eq_process it takes effect at once, without a fade. */
BM_API void bm_eq_set(bm_eq *eq, const bm_band *bands, int32_t n, float preamp);

/* In place. */
BM_API void bm_eq_process(bm_eq *eq, float *left, float *right, int32_t frames);

/* A broad lift around 74 Hz, in front of the equalizer: up to 4 dB on lean passages, backing off as the
 * bass nears full scale. One envelope for both sides keeps the stereo image stable. Starts switched off;
 * switching glides over 40 ms and may come from another thread. */
typedef struct bm_adaptive_bass bm_adaptive_bass;

BM_API bm_adaptive_bass *bm_adaptive_bass_new(double fs);
BM_API void bm_adaptive_bass_free(bm_adaptive_bass *bass);
BM_API void bm_adaptive_bass_set(bm_adaptive_bass *bass, int32_t on);
BM_API void bm_adaptive_bass_process(bm_adaptive_bass *bass, float *left, float *right, int32_t frames); /* in place */

/* ---- Headphone correction (AutoEQ) ---- */

/* Parses the text of an AutoEQ "ParametricEQ.txt" (UTF-8, NUL-terminated) into at most max bands.
 * Returns how many were written. The file's own preamp line is ignored. */
BM_API int32_t bm_parse_autoeq(const char *text, bm_band *out, int32_t max);

/* ---- Auto mode ---- */

/* From squared FFT magnitudes (bins = FFT size / 2, Hann window, scaled like Apple's vDSP): low
 * (30-150 Hz) and high (2-12 kHz) energy relative to mid (150 Hz-2 kHz), in dB.
 * Returns 0 when the signal is near silence and there is nothing to judge. */
BM_API int32_t bm_balance(const float *mags, int32_t bins, double fs, float *low, float *high);

/* Pulls each track toward the listener's own average tonal balance. "short" follows the current
 * track (~8 s), "reference" learns what the listener usually plays (~20 min). Start from all zeros. */
typedef struct bm_auto {
    float short_low, short_high;         /* relative to mid, dB */
    float reference_low, reference_high;
    int32_t has_short, has_reference;    /* 0 until the first reading */
    int32_t samples;                     /* readings behind the reference */
    float bass, treble;                  /* result: offsets for the Bass / Treble sliders, dB */
} bm_auto;

#define BM_AUTO_LIMIT 6.0f    /* dB, either way */
#define BM_AUTO_SLEW 0.5f     /* dB per second */
#define BM_AUTO_STRENGTH 0.7f

/* One reading of bm_balance, dt seconds after the last. */
BM_API void bm_auto_update(bm_auto *state, float low, float high, float dt);

/* ---- Sleep sounds ---- */

/* Procedural sounds, all made from noise and oscillators (no audio files). In this order: */
enum {
    BM_SOUND_PINK = 0,
    BM_SOUND_BROWN = 1,
    BM_SOUND_RAIN = 2,
    BM_SOUND_OCEAN = 3,
    BM_SOUND_BREATHE = 4,
    BM_SOUND_AMBIENT432 = 5,
    BM_SOUND_LOFI = 6
};

typedef struct bm_sound bm_sound;

/* A generator at the given sample rate: brown noise, volume 0.5, silent until it glides in. */
BM_API bm_sound *bm_sound_new(float sample_rate);
BM_API void bm_sound_free(bm_sound *sound);

/* Both may be called from another thread while bm_sound_render runs (a plain write, followed
 * smoothly). kind is BM_SOUND_...; volume is 0...1. */
BM_API void bm_sound_set_kind(bm_sound *sound, int32_t kind);
BM_API void bm_sound_set_volume(bm_sound *sound, float volume);
BM_API int32_t bm_sound_kind(const bm_sound *sound);
BM_API float bm_sound_volume(const bm_sound *sound);

/* Fills frames samples of left and right, each within -1...1. */
BM_API void bm_sound_render(bm_sound *sound, float *left, float *right, int32_t frames);

/* The bass voice of BM_SOUND_LOFI, public so it can be tested alone. bm_bass_hit starts a note at a peak
 * level with a phase step per sample (frequency / sample rate); bm_bass_next returns the next sample.
 * decay: the level's factor per sample. attack: the share of the way to the note's level covered per
 * sample, so a note swells in rather than starting at full level in the middle of the wave (a click). */
typedef struct { float env, gain, phase, inc; } bm_bass;
BM_API void bm_bass_hit(bm_bass *voice, float level, float inc);
BM_API float bm_bass_next(bm_bass *voice, float decay, float attack);

/* Length in seconds of one breath of BM_SOUND_BREATHE after it has played for so many seconds:
 * 6 breaths a minute, slowing to 4.5 over 20 minutes. */
BM_API float bm_breath_period(float seconds);

#ifdef __cplusplus
}
#endif

#endif
