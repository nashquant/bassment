import Accelerate
import AVFoundation
import CoreML

/// Recognizes the style of the last seconds of music with a small neural network (EfficientAT mn10 plus our own last layer).
/// It runs on the CPU for a moment every few seconds, so it never competes with the voice split for the GPU.
final class StyleModel: @unchecked Sendable { // used by one task at a time, see Controller.runStyle
    static let rate = 32000.0, seconds = 10.0

    /// In the model's output order, with the preset that fits each style.
    static let styles: [(name: String, preset: String)] = [
        ("Classical", "classic"), ("Ambient", "classic"), ("Jazz", "jazz"), ("Folk", "jazz"), ("Blues", "rock"),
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

    /// Probability of each style, or nil when this is not music. `x` is `seconds` of mono sound at `fs`.
    func styles(in x: [Float], fs: Double) throws -> [Float]? {
        let y = try Self.resample(x, from: fs)
        let level = pow(10, -17 / 20) / max(vDSP.rootMeanSquare(y), 1e-6) // the answer must not depend on the app's volume
        input.withUnsafeMutableBufferPointer(ofType: Float.self) { p, _ in
            for i in 0..<p.count { p[i] = i < y.count ? y[i] * level : 0 }
        }
        let out = try model.prediction(from: MLDictionaryFeatureProvider(dictionary: ["sound": input]))
        guard let music = out.featureValue(for: "music")?.multiArrayValue, let p = out.featureValue(for: "styles")?.multiArrayValue,
              p.count == Self.styles.count else { throw CAError(what: "style model output", code: 0) }
        return music[0].floatValue < 0.3 ? nil : (0..<p.count).map { p[$0].floatValue }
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

    /// One reading. Nil means silence or speech: the preset stays, and the next music starts from scratch.
    mutating func hear(_ p: [Float]?) {
        guard let p else { average = []; return }
        average = average.isEmpty ? p : zip(average, p).map { $0 * 0.7 + $1 * 0.3 }
        var score: [String: Float] = [:]
        for (s, v) in zip(StyleModel.styles, average) { score[s.preset, default: 0] += v }
        guard let best = score.max(by: { $0.value < $1.value }) else { return }
        // A challenger has to win clearly, or a song between two styles would keep changing the sound.
        if preset == nil || best.value > score[preset!, default: 0] + 0.25 { preset = best.key }
        style = zip(StyleModel.styles, average).filter { $0.0.preset == preset }.max { $0.1 < $1.1 }?.0.name
    }
}
