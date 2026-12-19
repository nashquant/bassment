#!/usr/bin/env python3
"""Compares the built-in presets with the presets of other players and with the spectrum of real music.

Shape: correlation of two curves on a log frequency axis (1 = same shape, 0 = unrelated, -1 = opposite).
Bass: level at 50-120 Hz minus the level at 500-2000 Hz, in dB.
A match means "in line with common practice", not "sounds good": only listening answers that.
"""
import ctypes, json, math, pathlib, re, subprocess, tempfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
REFS = json.loads((ROOT / "scripts/preset-references.json").read_text())
CORE = json.loads((ROOT / "core/presets.json").read_text())
FREQS = [40 * 2 ** (i / 12) for i in range(103)]  # 40 Hz to 14.5 kHz
KINDS = {"PK": 0, "LSC": 1, "HSC": 2, "HPQ": 4}

# preset id: (presets of other players for the same style, measured genre)
PAIRS = {
    "superBass": (["Apple Increase Bass"], None),
    "dance2": (["Apple Dance", "Android Dance", "Winamp Dance"], "Dance"),
    "club": (["Winamp Club", "Apple Dance", "Winamp Techno"], "House"),
    "dance": (["Apple Dance", "Android Dance", "Winamp Dance"], "House"),
    "rnb2": (["Apple R&B"], "Soul-RnB"),
    "rnb": (["Apple R&B"], "Soul-RnB"),
    "hipHop": (["Apple Hip-Hop", "Android Hip-Hop"], "Hip-Hop"),
    "rock": (["Apple Rock", "Android Rock", "Winamp Rock"], "Rock"),
    "pop": (["Apple Pop", "Android Pop", "Winamp Pop"], "Pop"),
    "jazz": (["Apple Jazz", "Android Jazz"], "Jazz"),
    "classic": (["Apple Classical", "Android Classical", "Winamp Classical"], "Classical"),
    "acoustic": (["Apple Acoustic"], None),
}


class Band(ctypes.Structure):
    _fields_ = [("kind", ctypes.c_int32), ("freq", ctypes.c_float), ("gain", ctypes.c_float),
                ("q", ctypes.c_float), ("on", ctypes.c_int32)]


def load_core(folder):
    lib = f"{folder}/core.so"
    subprocess.run(["cc", "-shared", "-fPIC", "-I", ROOT / "core/include", *(ROOT / "core/src").glob("*.c"),
                    "-o", lib, "-lm"], check=True)
    core = ctypes.CDLL(lib)
    core.bm_response_db.restype = ctypes.c_double
    core.bm_response_db.argtypes = [ctypes.POINTER(Band), ctypes.c_int32, ctypes.c_float, ctypes.c_double, ctypes.c_double]
    return core


def response(core, preset):
    if "filters" in preset:
        number = lambda line, key: float((re.search(key + r" (-?[\d.]+)", line) or [0, 0])[1])
        bands = [Band(KINDS[line.split()[3]], number(line, "Fc"), number(line, "Gain"), number(line, "Q"), 1)
                 for line in preset["filters"]]
    else:
        grid = CORE["graphic"]
        bands = [Band(0, f, g, grid["q"], 1) for f, g in zip(grid["freqs"], preset["gains"])]
    array = (Band * len(bands))(*bands)
    curve = [core.bm_response_db(array, len(bands), 0, f, 48000) for f in FREQS]
    # One-octave average: the narrow graphic bands leave dips that the slider values do not show.
    return [mean(curve[max(0, i - 6):i + 7]) for i in range(len(curve))]


def interpolate(freqs, gains):
    def at(f):
        if f <= freqs[0]: return gains[0]
        for (f0, g0), (f1, g1) in zip(zip(freqs, gains), zip(freqs[1:], gains[1:])):
            if f <= f1: return g0 + (g1 - g0) * math.log(f / f0) / math.log(f1 / f0)
        return gains[-1]
    return [at(f) for f in FREQS]


def mean(values):
    return sum(values) / len(values)


def shape(a, b):
    a, b = [x - mean(a) for x in a], [x - mean(b) for x in b]
    return sum(x * y for x, y in zip(a, b)) / math.sqrt(sum(x * x for x in a) * sum(y * y for y in b))


def bass(curve):
    part = lambda low, high: mean([g for f, g in zip(FREQS, curve) if low <= f <= high])
    return part(50, 120) - part(500, 2000)


others = {f"{player} {name}": interpolate(table["freqs"], gains)
          for player, table in REFS["presets"].items() for name, gains in table["gains"].items()}
music = {name: interpolate(REFS["music"]["freqs"], gains) for name, gains in REFS["music"]["gains"].items()}
presets = {p["id"]: p for p in CORE["genres"]}
with tempfile.TemporaryDirectory() as folder:
    core = load_core(folder)
    ours = {id: response(core, presets[id]) for id in PAIRS}

assert shape(ours["pop"], others["Apple Pop"]) > 0.9, "the same slider values must give the same shape"

low, high = min(map(bass, others.values())), max(map(bass, others.values()))
print(f"Bass of the other players' presets: {low:+.1f} to {high:+.1f} dB\n")
print(f"{'Preset':<12}{'Bass':>6}  {'Music':>14}  Same style elsewhere")
for id, (names, genre) in PAIRS.items():
    level = bass(ours[id])
    match = f"{genre} {shape(ours[id], music[genre]):+.2f}" if genre else "-"
    styles = ", ".join(f"{n} {shape(ours[id], others[n]):+.2f}" for n in names)
    print(f"{presets[id]['name']:<12}{level:>+6.1f}{'' if low <= level <= high else '!':<2}{match:>14}  {styles}")
print("\n! = outside the range of the other players")
