import SwiftUI

/// SwiftUI's `@State` is a macro whose plugin ships only with Xcode; its struct works without it.
typealias LocalState<T> = SwiftUI.State<T>

// MARK: - Palette: neutral surfaces, hairlines, one accent

extension Color {
    private static func adaptive(_ light: CGFloat, _ dark: CGFloat) -> Color {
        Color(nsColor: NSColor(name: nil) { look in
            NSColor(white: look.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua ? dark : light, alpha: 1)
        })
    }
    static let canvas = adaptive(1, 0.045)
    static let sidebar = adaptive(0.972, 0.025)
    static let raised = adaptive(1, 0.115) // popovers: they must stand out from the canvas
    static let hairline = Color.primary.opacity(0.09)
    static let hover = Color.primary.opacity(0.055)
    static let selected = Color.primary.opacity(0.1)
    static let accent = Color(red: 1, green: 0.54, blue: 0.16) // the app icon's orange

    private static let bandColors: [Color] = [
        Color(red: 0.29, green: 0.62, blue: 1), Color(red: 0.75, green: 0.38, blue: 0.95), Color(red: 0.16, green: 0.78, blue: 0.62),
        Color(red: 0.97, green: 0.38, blue: 0.50), Color(red: 0.90, green: 0.74, blue: 0.20), Color(red: 0.45, green: 0.48, blue: 1),
    ]
    static func band(_ i: Int) -> Color { bandColors[i % bandColors.count] }
}

struct Hairline: View {
    var vertical = false
    var body: some View { Color.hairline.frame(width: vertical ? 1 : nil, height: vertical ? nil : 1) }
}

// MARK: - Buttons, switches, menus

/// Quiet button: an outline, filled under the pointer. Without `outline`, only the pointer shows it.
struct QuietButton: ButtonStyle {
    var outline = true

    func makeBody(configuration: Configuration) -> some View { Face(configuration: configuration, outline: outline) }

    private struct Face: View {
        let configuration: Configuration
        let outline: Bool
        @LocalState private var hover = false
        @Environment(\.isEnabled) private var enabled

        var body: some View {
            configuration.label
                .font(.system(size: 12, weight: .medium)).lineLimit(1)
                .foregroundStyle(configuration.role == .destructive && hover ? Color.red : .primary)
                .padding(.horizontal, outline ? 10 : 6).frame(minWidth: 26, minHeight: 26)
                .background(configuration.isPressed ? Color.selected : hover ? .hover : .clear, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                .overlay { if outline { RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(Color.primary.opacity(0.13)) } }
                .contentShape(Rectangle())
                .opacity(enabled ? 1 : 0.4)
                .onHover { hover = $0 }
        }
    }
}

struct SmallSwitch: ToggleStyle {
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        Button { withAnimation(.snappy(duration: 0.18)) { configuration.isOn.toggle() } } label: {
            Capsule().fill(configuration.isOn ? Color.accent : Color.primary.opacity(0.18))
                .frame(width: 32, height: 18)
                .overlay(alignment: configuration.isOn ? .trailing : .leading) {
                    Circle().fill(.white).shadow(color: .black.opacity(0.25), radius: 1, y: 0.5).padding(2)
                }
                .contentShape(Capsule())
        }
        .buttonStyle(.plain)
        .opacity(enabled ? 1 : 0.4)
        .accessibilityRepresentation { Toggle(isOn: configuration.$isOn) { configuration.label } }
    }
}

/// Pop-up menu that looks like QuietButton.
struct MenuPicker<Value: Hashable>: View {
    let label: String
    @Binding var selection: Value
    let options: [(value: Value, name: String)]
    var width: CGFloat?

    var body: some View {
        Menu {
            Picker(label, selection: $selection) {
                ForEach(options, id: \.value) { Text($0.name).tag($0.value) }
            }
            .pickerStyle(.inline).labelsHidden()
        } label: {
            HStack(spacing: 6) {
                Text(options.first { $0.value == selection }?.name ?? "—")
                if width != nil { Spacer(minLength: 0) }
                Image(systemName: "chevron.down").font(.system(size: 8, weight: .bold)).foregroundStyle(.secondary)
            }
            .frame(width: width)
        }
        .menuStyle(.button).buttonStyle(QuietButton()).menuIndicator(.hidden).fixedSize()
        .accessibilityLabel(label)
    }
}

// MARK: - Slider and knob

/// Value arithmetic and keyboard, shared by the slider and the knob. A double-click returns to `origin`.
private struct Dial {
    @Binding var value: Float
    let range: ClosedRange<Float>
    var step: Float?

    var span: Float { range.upperBound - range.lowerBound }
    func position(_ v: Float) -> CGFloat { CGFloat((min(max(v, range.lowerBound), range.upperBound) - range.lowerBound) / span) }
    func set(_ v: Float) {
        let s = step.map { (v / $0).rounded() * $0 } ?? v
        value = min(max(s, range.lowerBound), range.upperBound)
    }
    func move(_ dir: MoveCommandDirection) {
        let d = step ?? span / 20
        set(value + (dir == .right || dir == .up ? d : -d))
    }
}

/// With `origin` the bar is colored and fills from that value.
struct LevelSlider: View {
    let label: String
    @Binding var value: Float
    let range: ClosedRange<Float>
    var origin: Float?
    var step: Float?
    var color = Color.accent
    var onEnd: () -> Void = {}
    @Environment(\.isEnabled) private var enabled
    private let knob: CGFloat = 12

    var body: some View {
        let dial = Dial(value: $value, range: range, step: step)
        GeometryReader { geo in
            let w = geo.size.width - knob, mid = geo.size.height / 2
            let x = dial.position(value) * w + knob / 2
            let x0 = origin.map { dial.position($0) * w + knob / 2 } ?? 0
            ZStack {
                Capsule().fill(Color.primary.opacity(0.14)).frame(height: 3)
                if origin != nil { Capsule().fill(Color.primary.opacity(0.3)).frame(width: 1.5, height: 9).position(x: x0, y: mid) }
                Capsule().fill(origin == nil ? Color.primary.opacity(0.75) : color)
                    .frame(width: max(abs(x - x0), 0.1), height: 3).position(x: (x + x0) / 2, y: mid)
                Circle().fill(.white)
                    .overlay(Circle().strokeBorder(Color.black.opacity(0.15), lineWidth: 0.5))
                    .shadow(color: .black.opacity(0.3), radius: 1.5, y: 0.5)
                    .frame(width: knob, height: knob).position(x: x, y: mid)
            }
            .contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0)
                .onChanged { dial.set(range.lowerBound + Float(($0.location.x - knob / 2) / max(w, 1)) * dial.span) }
                .onEnded { _ in onEnd() })
            .simultaneousGesture(TapGesture(count: 2).onEnded { if let origin { dial.set(origin) } })
        }
        .frame(height: 20)
        .opacity(enabled ? 1 : 0.35)
        .focusable(interactions: .activate)
        .onMoveCommand { dial.move($0); onEnd() }
        .accessibilityRepresentation {
            Slider(value: Binding(get: { value }, set: { dial.set($0); onEnd() }), in: range) { Text(label) }
        }
    }
}

/// Rotary control: drag up or right to raise, double-click for `origin`. 0 points straight up on a symmetric range.
struct Knob: View {
    let label: String
    @Binding var value: Float
    let range: ClosedRange<Float>
    var origin: Float = 0
    var step: Float?
    @Environment(\.isEnabled) private var enabled
    @LocalState private var start: Float?

    var body: some View {
        let dial = Dial(value: $value, range: range, step: step)
        let a = dial.position(origin), b = dial.position(value)
        ZStack {
            arc(0, 1).stroke(Color.primary.opacity(0.14), style: StrokeStyle(lineWidth: 3, lineCap: .round))
            arc(min(a, b), max(a, b)).stroke(Color.accent, style: StrokeStyle(lineWidth: 3, lineCap: .round))
                .opacity(a == b ? 0 : 1)
            Circle().fill(Color.primary.opacity(0.07)).overlay(Circle().strokeBorder(Color.primary.opacity(0.1))).padding(6)
            Capsule().fill(Color.primary.opacity(0.9)).frame(width: 2, height: 9).offset(y: -11)
                .rotationEffect(.degrees(Double(b) * 270 - 135))
        }
        .frame(width: 48, height: 48)
        .contentShape(Circle())
        .gesture(DragGesture(minimumDistance: 1)
            .onChanged { g in
                let s = start ?? value
                start = s
                dial.set(s + Float(g.translation.width - g.translation.height) / 180 * dial.span)
            }
            .onEnded { _ in start = nil })
        .simultaneousGesture(TapGesture(count: 2).onEnded { dial.set(origin) })
        .opacity(enabled ? 1 : 0.35)
        .focusable(interactions: .activate)
        .onMoveCommand { dial.move($0) }
        .accessibilityRepresentation {
            Slider(value: Binding(get: { value }, set: { dial.set($0) }), in: range) { Text(label) }
        }
        .help("Drag to change, double-click to reset")
    }

    /// 270°, open at the bottom.
    private func arc(_ from: CGFloat, _ to: CGFloat) -> some Shape {
        Circle().trim(from: from * 0.75, to: to * 0.75).rotation(.degrees(135))
    }
}

// MARK: - Play button

struct PlayButton: View {
    @ObservedObject var c: Controller

    var body: some View {
        Button { c.toggleSleep() } label: {
            Image(systemName: c.sleeping ? "stop.fill" : "play.fill")
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(c.sleeping ? Color.white : Color.canvas)
                .frame(width: 28, height: 28)
                .background(c.sleeping ? Color.accent : Color.primary.opacity(0.9), in: Circle())
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .help(c.sleeping ? "Stop" : "Play")
        .accessibilityLabel(c.sleeping ? "Stop sound" : "Play sound")
    }
}
