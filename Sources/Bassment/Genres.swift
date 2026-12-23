import BassmentCore
import Foundation

// MARK: - Built-in presets (data shared with the Windows app)

/// core/presets.json: the graphic EQ's bands, the one-click presets and the known headphone corrections.
struct PresetData: Decodable {
    struct Graphic: Decodable {
        let freqs: [Float]
        let q: Float
    }
    struct Correction: Decodable {
        let match: String       // substring of the output device name
        let source: String
        let filters: [String]   // lines of an AutoEQ ParametricEQ.txt
    }
    let graphic: Graphic
    let genres: [Genre]
    let corrections: [Correction]

    static let shared: PresetData = {
        // In the app bundle (scripts/bundle.sh copies it there); in the checkout when run with `swift run`.
        let checkout = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().appendingPathComponent("core/presets.json")
        let url = Bundle.main.url(forResource: "presets", withExtension: "json") ?? checkout
        do {
            return try JSONDecoder().decode(PresetData.self, from: Data(contentsOf: url))
        } catch {
            fatalError("Bassment: cannot read \(url.path): \(error)")
        }
    }()
}

// MARK: - Graphic EQ

/// 10 peak bands, bandwidth 0.5 octave, no global gain compensation.
let graphicFreqs: [Float] = PresetData.shared.graphic.freqs
let graphicQ: Float = PresetData.shared.graphic.q // 2.87 = 0.5 octave

func graphicBands(_ gains: [Float]) -> [Band] {
    zip(graphicFreqs, gains).map { Band(kind: .peak, freq: $0, gain: $1, q: graphicQ) }
}

/// Bass/Mid/Treble map onto the 10 bands: 3 low, 4 mid, 3 high.
func basicOffsets(bass: Float, mid: Float, treble: Float) -> [Float] {
    [bass, bass, bass, mid, mid, mid, mid, treble, treble, treble]
}

/// Built-in one-click presets.
struct Genre: Identifiable, Decodable {
    let id: String
    let name: String
    let gains: [Float]?      // on the graphic EQ
    let filters: [String]?   // AutoEQ lines, for curves the graphic EQ cannot draw
    let preamp: Float?
    let voice: Float?        // see Preset.voice
    let adaptiveBass: Bool?  // see BassStage
    let hidden: Bool? // true: left out of the preset grid, still works for whoever saved it

    /// Owner ID for the pipeline when a built-in preset (which has no plugins) is active.
    static let ownerID = UUID(uuidString: "00000000-0000-0000-0000-000000000001")!

    static var visible: [Genre] { all.filter { $0.hidden != true } }

    var bands: [Band] { filters.map { parseAutoEQ($0.joined(separator: "\n")) } ?? [] }

    /// The whole curve as bands, graphic EQ included.
    var curve: [Band] { gains.map(graphicBands) ?? bands }

    static func find(_ id: String) -> Genre? { all.first { $0.id == id } }

    /// The values are in core/presets.json. Third-party preset values: see NOTICE.
    static let all: [Genre] = PresetData.shared.genres
}

// MARK: - Headphone correction (AutoEQ)

/// Parses an AutoEQ "ParametricEQ.txt" (the core does it). The file's own preamp is ignored.
func parseAutoEQ(_ text: String) -> [Band] {
    var raw = [bm_band](repeating: bm_band(), count: maxBands)
    let n = Int(bm_parse_autoeq(text, &raw, Int32(raw.count)))
    return raw.prefix(n).map { Band(kind: FilterKind.allCases[Int($0.kind)], freq: $0.freq, gain: $0.gain, q: $0.q) }
}

struct KnownCorrection {
    let match: String   // substring of the output device name
    let source: String
    let text: String
}

/// Offered (off by default) the first time a matching device shows up. Listed in core/presets.json.
let knownCorrections = PresetData.shared.corrections.map {
    KnownCorrection(match: $0.match, source: $0.source, text: $0.filters.joined(separator: "\n"))
}
