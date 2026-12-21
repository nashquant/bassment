import Accelerate
import AVFoundation
import CoreML
import CryptoKit
import Synchronization

/// Splits the voice from the music with a neural network (Mel-Band RoFormer, converted to Core ML).
/// The network sees 2 s of 44.1 kHz stereo at a time and needs the GPU.
final class VoiceModel {
    static let rate = 44100.0, length = 88200
    static let file = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("Bassment/voice.mlmodelc")
    static var installed: Bool { FileManager.default.fileExists(atPath: file.path) }
    private static let source = URL(string: "https://github.com/nashquant/bassment/releases/download/voice-model-1/voice.mlmodelc.zip")!
    private static let sha256 = "316ae8c09a2ba24ae4d06327d85100f9740d7ef684c23c8d1c9e48115efdb2c8"
    private static var loaded: VoiceModel?

    private let model: MLModel
    private let input: MLMultiArray
    private let stft = STFT()
    private let inferenceLock = NSLock()

    /// Loaded once and kept: every change of output or app volume builds a new pipeline.
    static func shared() throws -> VoiceModel {
        if let loaded { return loaded }
        let m = try VoiceModel()
        loaded = m
        return m
    }

    /// Downloads the model (about 200 MB), checks it and puts it in place in one step, so a broken download leaves nothing.
    static func install() async throws {
        let (zip, response) = try await URLSession.shared.download(from: source)
        defer { try? FileManager.default.removeItem(at: zip) }
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw CAError(what: "voice model download", code: 0) }
        let hash = SHA256.hash(data: try Data(contentsOf: zip, options: .mappedIfSafe)).map { String(format: "%02x", $0) }.joined()
        guard hash == sha256 else { throw CAError(what: "voice model checksum", code: 0) }
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        let dir = try FileManager.default.url(for: .itemReplacementDirectory, in: .userDomainMask, appropriateFor: file, create: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let unzip = try Process.run(URL(fileURLWithPath: "/usr/bin/ditto"), arguments: ["-x", "-k", zip.path, dir.path])
        unzip.waitUntilExit()
        guard unzip.terminationStatus == 0 else { throw CAError(what: "voice model unzip", code: unzip.terminationStatus) }
        try FileManager.default.moveItem(at: dir.appendingPathComponent(file.lastPathComponent), to: file)
    }

    private init() throws {
        let c = MLModelConfiguration()
        c.computeUnits = .cpuAndGPU
        model = try MLModel(contentsOf: Self.file, configuration: c)
        input = try MLMultiArray(shape: [1, NSNumber(value: STFT.bins * 2), NSNumber(value: STFT.frames), 2], dataType: .float32)
        let silence = [Float](repeating: 0, count: Self.length)
        _ = try run(silence, silence, true) // the first run is slow
    }

    func run(_ l: [Float], _ r: [Float], _ vocals: Bool) throws -> ([Float], [Float]) {
        // A previous preset can still be finishing a prediction on the shared scratch buffers.
        inferenceLock.lock()
        defer { inferenceLock.unlock() }
        input.withUnsafeMutableBufferPointer(ofType: Float.self) { p, _ in
            stft.forward(l, into: p.baseAddress!, ear: 0)
            stft.forward(r, into: p.baseAddress!, ear: 1)
        }
        let out = try model.prediction(from: MLDictionaryFeatureProvider(dictionary: ["spectrum": input]))
        guard let voice = out.featureValue(for: "voice")?.multiArrayValue else { throw CAError(what: "voice model output", code: 0) }
        return MLShapedArray<Float>(converting: voice).withUnsafeShapedBufferPointer { p, _, _ in
            var stem = Array(p)
            input.withUnsafeBufferPointer(ofType: Float.self) { mix in
                Self.selectStem(&stem, mix: mix, vocals: vocals)
            }
            return (stft.inverse(stem, ear: 0), stft.inverse(stem, ear: 1))
        }
    }

    /// Suppress bins dominated by the unwanted source. Scale both components equally to preserve phase.
    static func selectStem(_ voice: inout [Float], mix: UnsafeBufferPointer<Float>, vocals: Bool) {
        for i in stride(from: 0, to: voice.count, by: 2) {
            let vr = voice[i], vi = voice[i + 1]
            let br = mix[i] - vr, bi = mix[i + 1] - vi
            let v = vr * vr + vi * vi, b = br * br + bi * bi
            let (keep, reject) = vocals ? (v, b) : (b, v)
            let gain = keep / (keep + 0.1 * reject + 1e-20)
            voice[i] = gain * (vocals ? vr : br)
            voice[i + 1] = gain * (vocals ? vi : bi)
        }
    }
}

/// The spectrum the network was trained on: 2048-point Hann windows, 441 samples apart, mirrored at both ends.
/// Layout: bin, ear, frame, (re, im).
final class STFT {
    static let n = 2048, hop = 441, bins = 1025, frames = VoiceModel.length / hop + 1
    private let setup = vDSP_create_fftsetup(11, FFTRadix(kFFTRadix2))!
    private let window = (0..<n).map { 0.5 - 0.5 * cosf(2 * .pi * Float($0) / Float(n)) }
    private var re = [Float](repeating: 0, count: n / 2), im = [Float](repeating: 0, count: n / 2)

    deinit { vDSP_destroy_fftsetup(setup) }

    func forward(_ x: [Float], into out: UnsafeMutablePointer<Float>, ear: Int) {
        let n = Self.n, half = n / 2, T = Self.frames
        let p = (0..<half).map { x[half - $0] } + x + (0..<half).map { x[x.count - 2 - $0] }
        for t in 0..<T {
            for i in 0..<half {
                re[i] = p[t * Self.hop + 2 * i] * window[2 * i] / 2 // vDSP's real FFT returns twice the spectrum
                im[i] = p[t * Self.hop + 2 * i + 1] * window[2 * i + 1] / 2
            }
            fft(FFTDirection(kFFTDirection_Forward))
            for k in 0...half {
                let at = ((k * 2 + ear) * T + t) * 2
                out[at] = k == half ? im[0] : re[k]
                out[at + 1] = k == 0 || k == half ? 0 : im[k]
            }
        }
    }

    func inverse(_ z: UnsafePointer<Float>, ear: Int) -> [Float] {
        let n = Self.n, half = n / 2, T = Self.frames
        var y = [Float](repeating: 0, count: VoiceModel.length + n), norm = y
        for t in 0..<T {
            for k in 0..<half {
                let at = ((k * 2 + ear) * T + t) * 2
                re[k] = z[at]
                im[k] = z[at + 1]
            }
            im[0] = z[((half * 2 + ear) * T + t) * 2]
            fft(FFTDirection(kFFTDirection_Inverse))
            for i in 0..<n {
                let at = t * Self.hop + i
                y[at] += (i % 2 == 0 ? re[i / 2] : im[i / 2]) / Float(n) * window[i]
                norm[at] += window[i] * window[i]
            }
        }
        return (0..<VoiceModel.length).map { y[half + $0] / max(norm[half + $0], 1e-8) }
    }

    private func fft(_ direction: FFTDirection) {
        re.withUnsafeMutableBufferPointer { r in im.withUnsafeMutableBufferPointer { i in
            var s = DSPSplitComplex(realp: r.baseAddress!, imagp: i.baseAddress!)
            vDSP_fft_zrip(setup, &s, 1, 11, direction)
        } }
    }
}

/// Keeps only the voice, or only the music, before the EQ. The audio thread just writes to and reads from delay lines;
/// a second thread runs the network about three times a second on the last 2 s. Delays the sound by `delay` frames.
final class VoiceStage {
    typealias Split = ([Float], [Float], Bool) throws -> ([Float], [Float])
    /// Seconds. Covers the look-ahead (0.1), the wait for the next run (0.35) and the run itself (~0.16 on an M6); the rest
    /// is for a GPU shared with other apps, where one run was seen to take 0.45.
    static let latency = 1.0

    let delay: Int
    /// Frames muted: the network was late or failed.
    let missed = Atomic<Int>(0)

    private let vocals: Atomic<Bool>
    private let split: Split
    private let size: Int, window: Int, step: Int, ahead: Int, fade: Int
    private let music: [UnsafeMutablePointer<Float>], stem: [UnsafeMutablePointer<Float>] // delay lines, left and right
    private let written = Atomic<Int>(0), ready = Atomic<Int>(0), running = Atomic<Bool>(true)
    private let wake = DispatchSemaphore(value: 0)
    private var next: Int, kept = 0 // the next run starts at `next`; the voice is done up to `kept`
    private let down: AVAudioConverter?, up: AVAudioConverter?

    /// level: 1 leaves only the voice, -1 only the music. `split` returns the requested stem in 2 s of 44.1 kHz stereo.
    init(level: Float, sampleRate fs: Double, threaded: Bool = true, split: @escaping Split) throws {
        vocals = Atomic(level > 0)
        self.split = split
        delay = Int(fs * Self.latency)
        window = Int(fs * 2)
        step = Int(fs * 0.35)
        ahead = Int(fs / 10)
        fade = Int(fs / 100)
        size = window * 3
        next = step
        let n = size
        func line() -> UnsafeMutablePointer<Float> {
            let p = UnsafeMutablePointer<Float>.allocate(capacity: n)
            p.initialize(repeating: 0, count: n)
            return p
        }
        music = [line(), line()]
        stem = [line(), line()]
        if fs == VoiceModel.rate {
            (down, up) = (nil, nil)
        } else {
            guard let device = AVAudioFormat(standardFormatWithSampleRate: fs, channels: 2),
                  let net = AVAudioFormat(standardFormatWithSampleRate: VoiceModel.rate, channels: 2),
                  let d = AVAudioConverter(from: device, to: net), let u = AVAudioConverter(from: net, to: device) else {
                throw CAError(what: "voice resampler", code: 0)
            }
            for c in [d, u] {
                c.sampleRateConverterQuality = AVAudioQuality.max.rawValue
                c.primeMethod = .normal // no delay; .none would put the voice out of step with the music
            }
            (down, up) = (d, u)
        }
        guard threaded else { return }
        let t = Thread { [self] in // holds self until stop()
            while running.load(ordering: .acquiring) {
                wake.wait()
                autoreleasepool { work() }
            }
        }
        t.qualityOfService = .userInteractive
        t.start()
    }

    deinit { (music + stem).forEach { $0.deallocate() } }

    func stop() {
        running.store(false, ordering: .releasing)
        wake.signal()
    }

    /// Keep the delay lines full. The next prediction crossfades into the requested stem.
    func select(level: Float) { vocals.store(level > 0, ordering: .relaxed) }

    /// IO thread, in place.
    func process(l: UnsafeMutablePointer<Float>, r: UnsafeMutablePointer<Float>, frames: Int) {
        let start = written.load(ordering: .relaxed), done = ready.load(ordering: .acquiring)
        var late = 0
        for i in 0..<frames {
            let w = (start + i) % size, at = start + i - delay
            music[0][w] = l[i]
            music[1][w] = r[i]
            guard at >= 0 else { l[i] = 0; r[i] = 0; continue }
            guard at < done else { late += 1; l[i] = 0; r[i] = 0; continue }
            let p = at % size
            l[i] = stem[0][p]
            r[i] = stem[1][p]
        }
        if late > 0 { missed.add(late, ordering: .relaxed) }
        written.store(start + frames, ordering: .releasing)
        if (start + frames) / step != start / step { wake.signal() }
    }

    /// One run when a step is complete. It keeps everything since the last run, so a late run loses nothing by itself.
    func work() {
        while running.load(ordering: .acquiring), written.load(ordering: .acquiring) >= next {
            let newest = written.load(ordering: .acquiring), end = newest - ahead
            next = (newest / step + 1) * step
            var x = [[Float](repeating: 0, count: window), [Float](repeating: 0, count: window)]
            for e in 0..<2 { for i in max(0, window - newest)..<window { x[e][i] = music[e][(newest - window + i) % size] } }
            guard let v = try? vDSP.maximumMagnitude(x[0]) + vDSP.maximumMagnitude(x[1]) < 1e-6 ? x : isolate(x) else { continue }
            var from = max(kept - fade, 0)
            let oldest = newest - window + ahead // before this, the run has too little music around it
            if from < oldest {
                for i in from..<(oldest + fade) { stem[0][i % size] = 0; stem[1][i % size] = 0 }
                from = oldest
            }
            for e in 0..<2 {
                for i in from..<end {
                    let s = v[e][window - newest + i], k = i - from
                    if k < fade && from > 0 { stem[e][i % size] += Float(k) / Float(fade) * s } else {
                        stem[e][i % size] = i >= end - fade ? Float(end - i) / Float(fade) * s : s
                    }
                }
            }
            kept = end
            ready.store(end - fade, ordering: .releasing)
        }
    }

    private func isolate(_ x: [[Float]]) throws -> [[Float]] {
        let a = try resample(x, down, VoiceModel.length), v = try split(a[0], a[1], vocals.load(ordering: .relaxed))
        return try resample([v.0, v.1], up, window)
    }

    private func resample(_ x: [[Float]], _ c: AVAudioConverter?, _ count: Int) throws -> [[Float]] {
        guard let c else { return x }
        guard let a = AVAudioPCMBuffer(pcmFormat: c.inputFormat, frameCapacity: AVAudioFrameCount(x[0].count)),
              let b = AVAudioPCMBuffer(pcmFormat: c.outputFormat, frameCapacity: AVAudioFrameCount(count)) else {
            throw CAError(what: "voice buffer", code: 0)
        }
        a.frameLength = a.frameCapacity
        for e in 0..<2 { a.floatChannelData![e].update(from: x[e], count: x[e].count) }
        c.reset()
        var given = false, error: NSError?
        c.convert(to: b, error: &error) { _, status in
            status.pointee = given ? .endOfStream : .haveData
            defer { given = true }
            return given ? nil : a
        }
        if let error { throw error }
        return (0..<2).map { e in
            Array(UnsafeBufferPointer(start: b.floatChannelData![e], count: Int(b.frameLength)))
                + [Float](repeating: 0, count: count - Int(b.frameLength))
        }
    }
}
