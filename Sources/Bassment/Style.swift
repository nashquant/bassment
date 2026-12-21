import Accelerate
import AVFoundation
import CoreML

/// Recognizes the style of the last seconds of music with a small neural network (EfficientAT mn10 plus our own last layer).
/// It runs on the CPU for a moment every few seconds, so it never competes with the voice split for the GPU.
final class StyleModel: @unchecked Sendable { // used by one task at a time, see Controller.runStyle
    static let rate = 32000.0, seconds = 10.0

    /// In the model's output order, with the preset that fits each style.
    static let styles: [(name: String, preset: String?)] = [
        ("Classical", "classic"), ("Ambient", nil), ("Jazz", "jazz"), ("Folk", "jazz"), ("Blues", "rock"),
        ("Country", "rock"), ("Rock", "rock"), ("Metal", "rock"), ("Pop", "dance2"), ("Disco", "dance2"),
        ("Latin", "dance2"), ("Dance", "dance2"), ("Hip-Hop", "hipHop"), ("R&B", "rnb2"), ("Soul", "rnb"),
        ("Reggae", "rnb"), ("House", "club"), ("Techno", "club"),
    ]

    private let model: MLModel
    private let input: MLMultiArray

    init() throws {
        // In the app bundle (scripts/bundle.sh copies it there); in the checkout when run with `swift run`.
        let checkout = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().appendingPathComponent("Resources/style.mlmodelc")
        let c = MLModelConfiguration()
        c.computeUnits = .cpuOnly
        model = try MLModel(contentsOf: Bundle.main.url(forResource: "style", withExtension: "mlmodelc") ?? checkout, configuration: c)
        input = try MLMultiArray(shape: [1, NSNumber(value: Int(Self.rate * Self.seconds))], dataType: .float32)
    }

    struct Reading: Equatable {
        let scores: [Float]
        let danceBeat: Bool
    }

    /// Probability of each style, or nil when this is not music. `x` is `seconds` of mono sound at `fs`.
    func styles(in x: [Float], fs: Double) throws -> Reading? {
        let y = try Self.resample(x, from: fs)
        let level = pow(10, -17 / 20) / max(vDSP.rootMeanSquare(y), 1e-6) // the answer must not depend on the app's volume
        input.withUnsafeMutableBufferPointer(ofType: Float.self) { p, _ in
            for i in 0..<p.count { p[i] = i < y.count ? y[i] * level : 0 }
        }
        let out = try model.prediction(from: MLDictionaryFeatureProvider(dictionary: ["sound": input]))
        guard let music = out.featureValue(for: "music")?.multiArrayValue, let p = out.featureValue(for: "styles")?.multiArrayValue,
              p.count == Self.styles.count else { throw CAError(what: "style model output", code: 0) }
        guard music[0].floatValue >= 0.3 else { return nil }
        return Reading(scores: (0..<p.count).map { p[$0].floatValue }, danceBeat: Self.hasDanceBeat(y))
    }

    /// Look for a repeating kick in the low end, in 10 ms steps. Require both the beat and its double.
    static func hasDanceBeat(_ sound: [Float]) -> Bool {
        var sub: Float = 0, bass: Float = 0, low: Float = 0, energy: Float = 0, previous: Float = 0
        var attacks: [Float] = []
        for (i, x) in sound.enumerated() {
            low += 0.024 * (x - low)
            sub += 0.024 * (low - sub)
            bass += sub * sub
            energy += sub * sub
            if i % 320 == 319 {
                let level = sqrt(energy / 320)
                attacks.append(max(0, level - previous))
                previous = level
                energy = 0
            }
        }
        guard bass > 0.12 * vDSP.sumOfSquares(sound), attacks.count >= 600, vDSP.rootMeanSquare(attacks) > 0.003 else { return false }
        for i in 1..<attacks.count { attacks[i] += 0.6 * attacks[i - 1] }
        let mean = vDSP.mean(attacks)
        let a = attacks.map { $0 - mean }
        let power = vDSP.dot(a, a)
        func correlation(_ lag: Int) -> Float {
            vDSP.dot(a.dropLast(lag), a.dropFirst(lag)) / max(power, 1e-9)
        }
        // A sustained note can make the 10 ms envelope ripple at much shorter periods.
        guard (5...19).allSatisfy({ correlation($0) < 0.65 }) else { return false }
        return (44...60).contains { lag in
            correlation(lag) > 0.23 && (-1...1).map { correlation(2 * lag + $0) }.max()! > 0.2
        }
    }

    private static func resample(_ x: [Float], from fs: Double) throws -> [Float] {
        guard fs != rate else { return x }
        guard let a = AVAudioFormat(standardFormatWithSampleRate: fs, channels: 1),
              let b = AVAudioFormat(standardFormatWithSampleRate: rate, channels: 1),
              let converter = AVAudioConverter(from: a, to: b),
              let src = AVAudioPCMBuffer(pcmFormat: a, frameCapacity: AVAudioFrameCount(x.count)),
              let dst = AVAudioPCMBuffer(pcmFormat: b, frameCapacity: AVAudioFrameCount(Double(x.count) * rate / fs) + 64)
        else { throw CAError(what: "style resampler", code: 0) }
        src.floatChannelData![0].update(from: x, count: x.count)
        src.frameLength = AVAudioFrameCount(x.count)
        var fed = false
        var error: NSError?
        converter.convert(to: dst, error: &error) { _, status in
            status.pointee = fed ? .endOfStream : .haveData
            fed = true
            return src
        }
        if let error { throw error }
        return Array(UnsafeBufferPointer(start: dst.floatChannelData![0], count: Int(dst.frameLength)))
    }
}

/// Turns a stream of style readings into few, calm preset changes.
struct StylePicker {
    private(set) var style: String?   // what the music sounds like now, for the UI
    private(set) var preset: String?
    private var average: [Float] = []

    private var classicalReadings = 0

    /// One reading. Nil means silence or speech: the preset stays, and the next music starts from scratch.
    mutating func hear(_ reading: StyleModel.Reading?) {
        guard let reading else {
            average = []
            classicalReadings = 0
            style = nil
            return
        }
        let p = reading.scores
        // Ambient describes texture, not instrumentation. Wait through intros and breakdowns.
        guard let top = p.indices.max(by: { p[$0] < p[$1] }) else { return }
        let lead = StyleModel.styles[top]
        let classical = lead.preset == "classic" && p[top] >= 0.4 && !reading.danceBeat
        classicalReadings = classical ? classicalReadings + 1 : 0
        // Four tags vote for Dance but only two for Club. Trust a leading house or
        // techno reading backed by a regular kick instead of outvoting it by group size.
        if reading.danceBeat && lead.preset == "club" && p[top] >= 0.2 {
            average = p
            preset = "club"
            style = lead.name
            return
        }
        if lead.preset == nil || (lead.preset == "classic" && !classical) {
            average = []
            style = nil
            if reading.danceBeat && lead.preset == nil {
                preset = "club"
                style = "a dance beat"
            }
            return
        }
        if classical && classicalReadings < 2 { return }
        average = average.isEmpty ? p : zip(average, p).map { $0 * 0.7 + $1 * 0.3 }
        var score: [String: Float] = [:]
        for (s, v) in zip(StyleModel.styles, average) {
            guard let id = s.preset, id != "classic" || classicalReadings >= 2 else { continue }
            score[id, default: 0] += v
        }
        guard let best = score.max(by: { $0.value < $1.value }) else { return }
        // A challenger has to win clearly, or a song between two styles would keep changing the sound.
        if let current = preset, current != best.key, best.value <= score[current, default: 0] + 0.25,
           current != "classic" || classical { return }
        preset = best.key
        style = zip(StyleModel.styles, average).filter { $0.0.preset == preset }.max { $0.1 < $1.1 }?.0.name
    }
}
