import SwiftUI

/// A frequency response: dB at log-spaced points from 20 Hz to 20 kHz. Animatable, so one curve can morph into another.
struct Response: VectorArithmetic {
    var db: [Double]

    init(_ bands: [Band], points: Int, fs: Double = 48000) {
        let p = Preset(name: "", bands: bands)
        db = (0..<points).map { responseDB(p, at: 20 * pow(1000, Double($0) / Double(points - 1)), fs: fs) }
    }
    private init(db: [Double]) { self.db = db }

    static let zero = Response(db: [])
    static func + (a: Response, b: Response) -> Response { combine(a, b, +) }
    static func - (a: Response, b: Response) -> Response { combine(a, b, -) }
    mutating func scale(by k: Double) { for i in db.indices { db[i] *= k } }
    var magnitudeSquared: Double { db.reduce(0) { $0 + $1 * $1 } }

    private static func combine(_ a: Response, _ b: Response, _ op: (Double, Double) -> Double) -> Response {
        Response(db: (0..<max(a.db.count, b.db.count)).map {
            op($0 < a.db.count ? a.db[$0] : 0, $0 < b.db.count ? b.db[$0] : 0)
        })
    }
}

/// The curve, or (filled) the area between it and 0 dB. ±range dB over the full height.
struct CurveShape: Shape {
    var response: Response
    var range: Double
    var filled = false

    var animatableData: AnimatablePair<Response, Double> {
        get { AnimatablePair(response, range) }
        set { response = newValue.first; range = newValue.second }
    }

    func path(in r: CGRect) -> Path {
        var p = Path()
        let n = response.db.count
        guard n > 1 else { return p }
        p.addLines(response.db.enumerated().map { i, g in
            CGPoint(x: r.minX + r.width * CGFloat(i) / CGFloat(n - 1), y: r.midY - CGFloat(g / range) * r.height / 2)
        })
        if filled {
            p.addLine(to: CGPoint(x: r.maxX, y: r.midY))
            p.addLine(to: CGPoint(x: r.minX, y: r.midY))
            p.closeSubpath()
        }
        return p
    }
}

/// Small picture of a preset's curve.
struct PresetThumb: View {
    @ObservedObject var c: Controller
    let id: String
    var selected = false

    private static let builtIn = Dictionary(uniqueKeysWithValues: Genre.all.map { ($0.id, overview($0.curve)) })

    /// Averaged over about an octave: at this size the graphic EQ's ripple is only noise.
    private static func overview(_ bands: [Band]) -> Response {
        var r = Response(bands, points: 40)
        let db = r.db
        for i in db.indices {
            let near = db[max(0, i - 2)...min(db.count - 1, i + 2)]
            r.db[i] = near.reduce(0, +) / Double(near.count)
        }
        return r
    }

    var body: some View {
        let r = Self.builtIn[id] ?? Self.overview(c.settings.presets.first { "custom:\($0.id.uuidString)" == id }?.bands.filter(\.on) ?? [])
        CurveShape(response: r, range: 18)
            .stroke(selected ? Color.accent : .primary.opacity(0.45), style: StrokeStyle(lineWidth: 1.5, lineCap: .round, lineJoin: .round))
            .frame(width: 28, height: 22)
            .clipped()
            .accessibilityHidden(true)
    }
}

/// Live spectrum with the applied curve on top, edge to edge. A custom preset's bands have a color each and can be dragged.
struct EQGraph: View {
    @ObservedObject var c: Controller
    @Environment(\.appearsActive) private var active
    @LocalState private var dragged: UUID?
    @LocalState private var dragging = false
    @LocalState private var heldRange: Double? // the scale must not move under the pointer
    private static let maxGain: Double = 18
    private static let axis: CGFloat = 24 // room for the frequencies under the plot

    var body: some View {
        // Preamp excluded, so the shape reads around 0 dB.
        let response = Response(c.effective.bands, points: 240, fs: c.sampleRate)
        let range = heldRange ?? Self.fit(response)
        let bands = c.customIndex == nil ? [] : Array(c.custom.bands.enumerated())
        ZStack(alignment: .top) {
            Canvas { ctx, s in grid(ctx, s, range) }
            GeometryReader { geo in
                ZStack {
                    // Redraw only while the window is in front: a hidden graph costs CPU for nothing.
                    TimelineView(.animation(minimumInterval: 1.0 / 20, paused: !active)) { _ in
                        Canvas { ctx, s in spectrum(ctx, s) }
                    }
                    // The curves sit outside the 20 fps redraw; an effect around everything would redraw them too.
                    Group {
                        ForEach(bands, id: \.element.id) { i, b in
                            if b.on {
                                let one = Response([b], points: 240, fs: c.sampleRate)
                                CurveShape(response: one, range: range, filled: true).fill(Color.band(i).opacity(dragged == b.id ? 0.34 : 0.17))
                                CurveShape(response: one, range: range).stroke(Color.band(i).opacity(0.7), lineWidth: 1)
                            }
                        }
                        Group {
                            if bands.isEmpty {
                                CurveShape(response: response, range: range, filled: true)
                                    .fill(LinearGradient(colors: [.accent.opacity(0.30), .accent.opacity(0.02), .accent.opacity(0.30)], startPoint: .top, endPoint: .bottom))
                            }
                            CurveShape(response: response, range: range)
                                .stroke(Color.accent, style: StrokeStyle(lineWidth: 2, lineCap: .round, lineJoin: .round))
                        }
                        .animation(dragging ? nil : .smooth(duration: 0.35), value: response)
                        ForEach(bands, id: \.element.id) { i, b in handle(i, b).position(point(b, geo.size, range)) }
                    }
                    .saturation(c.settings.enabled ? 1 : 0).opacity(c.settings.enabled ? 1 : 0.45)
                }
                .contentShape(Rectangle())
                .gesture(DragGesture(minimumDistance: 0)
                    .onChanged { drag($0.location, geo.size, range) }
                    .onEnded { _ in dragged = nil; dragging = false; heldRange = nil },
                         including: bands.isEmpty ? .subviews : .all)
            }
            .clipped()
            .padding(.bottom, Self.axis)
        }
        .accessibilityElement()
        .accessibilityLabel("Equalizer curve and live spectrum")
    }

    /// The smallest scale that shows the whole curve.
    private static func fit(_ r: Response) -> Double {
        let top = r.db.map(abs).max() ?? 0
        return [12.0, 18, 24, 36, 48].first { top < $0 * 0.94 } ?? 60
    }

    private func x(_ f: Double, _ w: CGFloat) -> CGFloat { CGFloat(log(f / 20) / log(1000)) * w }
    private func point(_ b: Band, _ s: CGSize, _ range: Double) -> CGPoint {
        CGPoint(x: x(Double(b.freq), s.width), y: s.height / 2 * (1 - (b.kind.hasGain ? CGFloat(Double(b.gain) / range) : 0)))
    }

    private func handle(_ i: Int, _ b: Band) -> some View {
        Circle().fill(b.on ? Color.band(i) : .gray).padding(3)
            .background(Color.canvas, in: Circle())
            .overlay(Circle().strokeBorder(dragged == b.id ? Color.primary : .primary.opacity(0.75), lineWidth: 1.5))
            .frame(width: 16, height: 16)
            .scaleEffect(dragged == b.id ? 1.25 : 1)
    }

    private func grid(_ ctx: GraphicsContext, _ s: CGSize, _ range: Double) {
        let h = s.height - Self.axis
        func line(_ a: CGPoint, _ b: CGPoint, _ opacity: Double) {
            ctx.stroke(Path { $0.move(to: a); $0.addLine(to: b) }, with: .color(.primary.opacity(opacity)), lineWidth: 1)
        }
        func label(_ t: String, _ p: CGPoint, _ anchor: UnitPoint) {
            ctx.draw(Text(t).font(.system(size: 10)).monospacedDigit().foregroundStyle(.secondary), at: p, anchor: anchor)
        }
        for decade in [10.0, 100, 1000, 10000] {
            for k in 1...9 {
                let f = decade * Double(k)
                guard f > 20, f < 20000 else { continue }
                let px = x(f, s.width).rounded() + 0.5
                line(CGPoint(x: px, y: 0), CGPoint(x: px, y: h), k == 1 ? 0.12 : 0.04)
            }
        }
        for (f, t) in [(50.0, "50"), (100, "100"), (200, "200"), (500, "500"), (1000, "1k"), (2000, "2k"), (5000, "5k"), (10000, "10k")] {
            label(t, CGPoint(x: x(f, s.width), y: h + Self.axis / 2), .center)
        }
        let step: Double = range <= 18 ? 6 : 12
        for g in stride(from: -range + step, to: range, by: step) {
            let py = (h / 2 * (1 - CGFloat(g / range))).rounded() + 0.5
            line(CGPoint(x: 0, y: py), CGPoint(x: s.width, y: py), g == 0 ? 0.22 : 0.06)
            label(g == 0 ? "0" : String(format: "%+.0f", g), CGPoint(x: s.width - 10, y: py - 3), .bottomTrailing)
        }
        label("dB", CGPoint(x: s.width - 10, y: h + Self.axis / 2), .trailing)
        label("Hz", CGPoint(x: 12, y: h + Self.axis / 2), .leading)
        line(CGPoint(x: 0, y: h + 0.5), CGPoint(x: s.width, y: h + 0.5), 0.09)
    }

    /// -90…0 dBFS over the full height.
    private func spectrum(_ ctx: GraphicsContext, _ s: CGSize) {
        let spec = c.analyzer.spectrum(points: 160, fs: c.sampleRate)
        let pts = spec.enumerated().map { i, db in
            CGPoint(x: s.width * CGFloat(i) / CGFloat(spec.count - 1), y: s.height * (1 - CGFloat(min(max((db + 90) / 90, 0), 1))))
        }
        var top = Path()
        top.move(to: pts[0])
        for (a, b) in zip(pts, pts.dropFirst()) { // through the midpoints: no corners
            top.addQuadCurve(to: CGPoint(x: (a.x + b.x) / 2, y: (a.y + b.y) / 2), control: a)
        }
        top.addLine(to: pts.last!)
        var area = top
        area.addLine(to: CGPoint(x: s.width, y: s.height))
        area.addLine(to: CGPoint(x: 0, y: s.height))
        ctx.fill(area, with: .linearGradient(Gradient(colors: [.primary.opacity(0.17), .primary.opacity(0.03)]),
                                             startPoint: CGPoint(x: 0, y: s.height * 0.2), endPoint: CGPoint(x: 0, y: s.height)))
        ctx.stroke(top, with: .color(.primary.opacity(0.28)), lineWidth: 1)
    }

    private func drag(_ loc: CGPoint, _ s: CGSize, _ range: Double) {
        func dist(_ b: Band) -> CGFloat { let p = point(b, s, range); return hypot(p.x - loc.x, p.y - loc.y) }
        if !dragging {
            dragging = true
            heldRange = range
            dragged = c.custom.bands.min { dist($0) < dist($1) }.flatMap { dist($0) < 20 ? $0.id : nil }
            return // the press only picks a point; moving it starts with the drag
        }
        guard let id = dragged, let i = c.custom.bands.firstIndex(where: { $0.id == id }) else { return }
        var b = c.custom.bands[i]
        b.freq = Float(min(max(20 * pow(1000, Double(loc.x / s.width)), 20), 20000)).rounded()
        if b.kind.hasGain {
            b.gain = Float(min(max(Double(1 - loc.y / (s.height / 2)) * range, -Self.maxGain), Self.maxGain) * 10).rounded() / 10
        }
        c.custom.bands[i] = b
    }
}
