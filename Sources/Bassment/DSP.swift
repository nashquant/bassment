import Synchronization
import Accelerate
import BassmentCore
import CoreAudio
import Foundation

// The filter maths, auto mode and the sleep sounds are in the C core (core/), shared with the Windows app.

extension Band {
    /// The band as the core takes it. Filter kinds are numbered in the order of FilterKind.allCases.
    var core: bm_band {
        bm_band(kind: Int32(FilterKind.allCases.firstIndex(of: kind)!), freq: freq, gain: gain, q: q, on: on ? 1 : 0)
    }
}

/// AVAudioUnitEQ takes bandwidth in octaves; the UI uses Q.
func qToOctaves(_ q: Float) -> Float { bm_q_to_octaves(q) }

/// RBJ cookbook magnitude of one band, in dB. Approximates AVAudioUnitEQ for drawing only.
func bandDB(_ b: Band, at f: Double, fs: Double) -> Double {
    var k = b.core
    return bm_band_db(&k, f, fs)
}

func responseDB(_ p: Preset, at f: Double, fs: Double) -> Double {
    let bands = p.bands.map { $0.core }
    return bm_response_db(bands, Int32(bands.count), p.preamp, f, fs)
}

// MARK: - Real-time helpers (called from the IOProc: no allocation, no locks)

/// Sums the last `count` input buffers (interleaved Float32, one per tap) into l/r with per-tap gain.
func mixTaps(_ ins: UnsafeMutableAudioBufferListPointer, count: Int, gains: UnsafePointer<Float>,
             frames: Int, l: UnsafeMutablePointer<Float>, r: UnsafeMutablePointer<Float>) {
    l.update(repeating: 0, count: frames)
    r.update(repeating: 0, count: frames)
    let first = ins.count - count
    guard first >= 0 else { return }
    for t in 0..<count {
        let b = ins[first + t]
        let ch = Int(b.mNumberChannels)
        guard ch > 0, let d = b.mData?.assumingMemoryBound(to: Float.self) else { continue }
        let g = gains[t]
        let n = min(frames, Int(b.mDataByteSize) / (4 * ch))
        for i in 0..<n {
            if ch >= 2 {
                l[i] += d[i * ch] * g
                r[i] += d[i * ch + 1] * g
            } else {
                l[i] += d[i] * g
                r[i] += d[i] * g
            }
        }
    }
}

/// Writes l/r into the first output stream; zeroes every other channel and stream.
func writeOutput(_ outs: UnsafeMutableAudioBufferListPointer, l: UnsafePointer<Float>?, r: UnsafePointer<Float>?, frames: Int) {
    for k in 0..<outs.count {
        let b = outs[k]
        let ch = Int(b.mNumberChannels)
        guard ch > 0, let d = b.mData?.assumingMemoryBound(to: Float.self) else { continue }
        let total = Int(b.mDataByteSize) / 4
        d.update(repeating: 0, count: total)
        guard k == 0, let l, let r else { continue }
        for i in 0..<min(frames, total / ch) {
            if ch >= 2 {
                d[i * ch] = l[i]
                d[i * ch + 1] = r[i]
            } else {
                d[i] = (l[i] + r[i]) / 2
            }
        }
    }
}

// MARK: - Spectrum analyzer

final class Analyzer {
    static let size = 1 << 20      // ring: 23 s at 44.1 kHz, for the style of the music
    static let balanceSize = 16384 // auto mode's balance uses the latest ~370 ms
    static let displaySize = 4096  // the graph uses the latest ~93 ms
    let ring = UnsafeMutablePointer<Float>.allocate(capacity: size)
    let head = UnsafeMutablePointer<Int>.allocate(capacity: 1)
    private let ffts = [4096: vDSP.FFT(log2n: 12, radix: .radix2, ofType: DSPSplitComplex.self)!,
                        16384: vDSP.FFT(log2n: 14, radix: .radix2, ofType: DSPSplitComplex.self)!]
    private let windows = [4096: vDSP.window(ofType: Float.self, usingSequence: .hanningDenormalized, count: 4096, isHalfWindow: false),
                           16384: vDSP.window(ofType: Float.self, usingSequence: .hanningDenormalized, count: 16384, isHalfWindow: false)]
    private var smooth: [Float] = []

    init() {
        ring.initialize(repeating: 0, count: Self.size)
        head.initialize(to: 0)
    }

    /// IO thread. Racy by design: the UI reads a slightly torn snapshot at worst.
    static func write(ring: UnsafeMutablePointer<Float>, head: UnsafeMutablePointer<Int>,
                      l: UnsafePointer<Float>, r: UnsafePointer<Float>, frames: Int) {
        var h = head.pointee
        for i in 0..<frames {
            ring[h] = (l[i] + r[i]) * 0.5
            h = (h + 1) & (size - 1)
        }
        head.pointee = h
    }

    func clear() { ring.update(repeating: 0, count: Self.size) }

    /// The latest `n` samples, mono.
    func latest(_ n: Int) -> [Float] {
        let h = head.pointee
        return (0..<n).map { ring[(h - n + $0 + Self.size) & (Self.size - 1)] }
    }

    /// Squared FFT magnitudes (n/2 bins) of the latest `n` samples (4096 or 16384), Hann-windowed.
    private func magnitudes(_ n: Int) -> [Float] {
        var x = latest(n)
        vDSP.multiply(x, windows[n]!, result: &x)
        var re = [Float](repeating: 0, count: n / 2)
        var im = [Float](repeating: 0, count: n / 2)
        var mags = [Float](repeating: 0, count: n / 2)
        re.withUnsafeMutableBufferPointer { rp in
            im.withUnsafeMutableBufferPointer { ip in
                var split = DSPSplitComplex(realp: rp.baseAddress!, imagp: ip.baseAddress!)
                x.withUnsafeBufferPointer { xp in
                    xp.baseAddress!.withMemoryRebound(to: DSPComplex.self, capacity: n / 2) {
                        vDSP_ctoz($0, 2, &split, 1, vDSP_Length(n / 2))
                    }
                }
                ffts[n]!.forward(input: split, output: &split)
                vDSP_zvmags(&split, 1, &mags, 1, vDSP_Length(n / 2))
            }
        }
        return mags
    }

    /// Low (30–150 Hz) and high (2–12 kHz) energy relative to mid (150 Hz–2 kHz), in dB,
    /// plus overall level in dBFS. Nil when the signal is near silence.
    func balance(fs: Double) -> (low: Float, high: Float)? {
        let mags = magnitudes(Self.balanceSize)
        var low: Float = 0, high: Float = 0
        guard bm_balance(mags, Int32(mags.count), fs, &low, &high) != 0 else { return nil }
        return (low, high)
    }

    /// dBFS (approx.) at `points` log-spaced frequencies from 20 Hz to 20 kHz.
    func spectrum(points: Int, fs: Double) -> [Float] {
        let n = Self.displaySize
        let mags = magnitudes(n)
        let ref = 20 * log10(Float(n) / 2)
        var out = [Float](repeating: -120, count: points)
        for p in 0..<points {
            let f0 = 20 * pow(1000, Double(p) / Double(points))
            let f1 = 20 * pow(1000, Double(p + 1) / Double(points))
            let b0 = max(1, Int(f0 / fs * Double(n)))
            let b1 = min(n / 2 - 1, max(b0, Int(f1 / fs * Double(n))))
            guard b0 <= b1 else { continue }
            var m = mags[b0...b1].max() ?? 0
            if b0 == b1, b0 + 1 < n / 2 { // bass: several points per FFT bin; interpolate or the graph shows steps
                let t = Float(min(max(f0 / fs * Double(n) - Double(b0), 0), 1))
                m = mags[b0] * (1 - t) + mags[b0 + 1] * t
            }
            out[p] = 10 * log10(max(m, 1e-12)) - ref
        }
        if smooth.count != points { smooth = out }
        for i in 0..<points { smooth[i] = out[i] > smooth[i] ? out[i] : max(out[i], smooth[i] - 1.5) }
        return smooth
    }
}

/// Negative gain that keeps the curve's highest point at 0 dB, so boosts never clip.
func autoPreamp(_ bands: [Band]) -> Float {
    let k = bands.map { $0.core }
    return bm_auto_preamp(k, Int32(k.count))
}

// MARK: - Auto mode

/// Pulls each track toward the listener's own average tonal balance.
/// `short` follows the current track (~8 s), `reference` learns what the user usually plays (~20 min).
struct AutoEQ: Codable {
    var short: [Float]?       // [low, high] relative to mid, dB
    var reference: [Float]?
    var samples = 0           // readings behind `reference`
    var bass: Float = 0       // offsets added to the Bass / Treble sliders
    var treble: Float = 0

    static let limit: Float = 6     // dB, either way (BM_AUTO_LIMIT in the core)

    mutating func update(low: Float, high: Float, dt: Float) {
        var a = bm_auto(short_low: short?[0] ?? 0, short_high: short?[1] ?? 0,
                        reference_low: reference?[0] ?? 0, reference_high: reference?[1] ?? 0,
                        has_short: short == nil ? 0 : 1, has_reference: reference == nil ? 0 : 1,
                        samples: Int32(samples), bass: bass, treble: treble)
        bm_auto_update(&a, low, high, dt)
        short = [a.short_low, a.short_high]
        reference = [a.reference_low, a.reference_high]
        samples = Int(a.samples)
        bass = a.bass
        treble = a.treble
    }
}

// A broad 74 Hz band in parallel with the dry signal, before the EQ and limiter.
// A single envelope keeps the stereo image stable. Only the audio callback owns the filter state.
final class BassStage {
    private let active = Atomic<Bool>(false)
    private let b, a1, a2, attack, release, ramp: Float
    private var left = State(), right = State()
    private var envelope: Float = 0, mix: Float = 0

    private struct State {
        var s1: Float = 0, s2: Float = 0

        mutating func filter(_ x: Float, _ b: Float, _ a1: Float, _ a2: Float) -> Float {
            let y = b * x + s1
            s1 = s2 - a1 * y
            s2 = -b * x - a2 * y
            return y
        }
    }

    init(rate: Double) {
        let w = 2 * Double.pi * 74 / rate
        let alpha = sin(w) / (2 * 0.85)
        b = Float(alpha / (1 + alpha))
        a1 = Float(-2 * cos(w) / (1 + alpha))
        a2 = Float((1 - alpha) / (1 + alpha))
        attack = Float(1 - exp(-1 / (rate * 0.008)))
        release = Float(1 - exp(-1 / (rate * 0.16)))
        ramp = Float(1 / (rate * 0.04))
    }

    func setActive(_ on: Bool) { active.store(on, ordering: .relaxed) }

    func process(_ l: UnsafeMutablePointer<Float>, _ r: UnsafeMutablePointer<Float>, frames: Int) {
        let on = active.load(ordering: .relaxed)
        guard on || mix > 0 else { return }
        for i in 0..<frames {
            let lo = left.filter(l[i], b, a1, a2), ro = right.filter(r[i], b, a1, a2)
            let peak = max(abs(lo), abs(ro))
            envelope += (peak - envelope) * (peak > envelope ? attack : release)
            mix = on ? min(1, mix + ramp) : max(0, mix - ramp)
            // Up to 4 dB on lean passages. Back off as the bass approaches full scale.
            let amount = mix * 0.58 / (1 + 40 * envelope * envelope)
            l[i] += lo * amount
            r[i] += ro * amount
        }
        if !on && mix == 0 { left = State(); right = State(); envelope = 0 }
    }
}
