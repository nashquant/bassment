import SwiftUI

struct BassmentApp: App {
    @StateObject private var c: Controller

    /// The "B" from the app icon, as a template so macOS tints it for light/dark menu bars.
    static let menuBarIcon: NSImage = {
        let img = Bundle.main.image(forResource: "MenuBarIcon") ?? NSImage(systemSymbolName: "slider.vertical.3", accessibilityDescription: nil)!
        img.isTemplate = true
        img.accessibilityDescription = "Bassment"
        return img
    }()

    init() {
        // Created here, not lazily: with no window at launch, SwiftUI would otherwise build the
        // controller only when a menu or window opens, and audio would not be processed until then.
        let controller = Controller()
        _c = StateObject(wrappedValue: controller)
    }

    var body: some Scene {
        Window("Bassment", id: "main") {
            MainView(c: c)
                .onAppear { c.windowOpen = true }
                .onDisappear { c.windowOpen = false }
        }
        .windowStyle(.hiddenTitleBar) // the preset name is the title
        .defaultSize(width: 960, height: 740)
        .windowResizability(.contentMinSize)
        .defaultLaunchBehavior(.suppressed) // start quietly in the menu bar (login item)
        .restorationBehavior(.disabled)      // and do not reopen a window left open at quit
        .windowLevel(c.settings.keepOnTop ? .floating : .normal)
        .commands {
            CommandGroup(before: .windowArrangement) { Toggle("Keep on Top", isOn: $c.settings.keepOnTop) }
        }
        MenuBarExtra {
            QuickView(c: c)
        } label: {
            Image(nsImage: Self.menuBarIcon)
        }
        .menuBarExtraStyle(.window)
    }
}

// MARK: - Shared pieces

private func dB(_ v: Float) -> String { abs(v) < 0.05 ? "0 dB" : String(format: "%+.1f dB", locale: .current, v) }
private func percent(_ v: Float) -> String { "\(Int((v * 100).rounded()))%" }

extension Controller {
    var soundCaption: String {
        guard sleeping else { return "Plays next to your music, without the equalizer" }
        return sleepEnd.map { "Fades out and stops at \($0.formatted(date: .omitted, time: .shortened))" } ?? "Plays until you stop it"
    }
    var autoCaption: String {
        if flat { return "Flat plays without EQ" }
        return settings.auto ? "Bass \(dB(auto.bass)) · Treble \(dB(auto.treble))" : "Balances each track automatically"
    }
    var autoPresetCaption: String {
        guard settings.autoPreset else { return "Follows the music" }
        guard settings.enabled else { return "Waiting: Bassment is off" }
        return picker.style.map { "Sounds like \($0)" } ?? "Listening…"
    }
    /// Anything the user should act on or know about; nil in the normal states.
    var problem: String? { ["Active", "Off", "Starting", "Flat: same as off"].contains(status) ? nil : status }
}

struct PowerSwitch: View {
    @ObservedObject var c: Controller

    var body: some View {
        Toggle("Equalizer", isOn: $c.settings.enabled)
            .toggleStyle(SmallSwitch())
            .help(c.settings.enabled ? "Turn the equalizer off" : "Turn the equalizer on")
    }
}

/// Output device: name, correction in use, and a popover to fix both.
struct OutputButton: View {
    @ObservedObject var c: Controller
    @LocalState private var open = false

    var body: some View {
        Button { open.toggle() } label: {
            HStack(spacing: 8) {
                Image(systemName: c.device.kind == .headphones ? "headphones" : "hifispeaker").foregroundStyle(.secondary)
                Text(c.outputName)
                Text(c.optimization).fontWeight(.regular).foregroundStyle(.secondary)
                Image(systemName: "chevron.down").font(.system(size: 8, weight: .bold)).foregroundStyle(.secondary)
            }
        }
        .buttonStyle(QuietButton(outline: false))
        .help("Device type and headphone correction")
        .popover(isPresented: $open) {
            DeviceOptions(c: c).background(Color.raised.padding(-40)) // past the edges: the arrow too
        }
    }
}

struct DeviceOptions: View {
    @ObservedObject var c: Controller

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(c.outputName).fontWeight(.semibold)
            // Detected automatically; the menu only fixes a wrong guess.
            HStack {
                Text("Type")
                Spacer()
                MenuPicker(label: "Type", selection: $c.device.kind, options: OutputKind.allCases.map { ($0, $0.label) })
            }
            Hairline()
            SwitchRow(title: "Headphone correction",
                      caption: c.device.correction.isEmpty ? "No profile for this device" : c.device.correctionSource,
                      isOn: $c.device.correctionOn)
                .disabled(c.device.correction.isEmpty || c.device.kind != .headphones)
            Button("Import AutoEQ Profile…", action: c.importCorrection).buttonStyle(QuietButton())
        }
        .font(.system(size: 12))
        .padding(14)
        .frame(width: 290)
    }
}

struct VolumeRow: View {
    @ObservedObject var c: Controller

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: "speaker.wave.2.fill", variableValue: Double(c.volume ?? 0)).foregroundStyle(.secondary).frame(width: 18)
            LevelSlider(label: "Output volume", value: c.volumeBinding, range: 0...1)
            Text(c.volume.map(percent) ?? "—").monospacedDigit().foregroundStyle(.secondary).frame(width: 36, alignment: .trailing)
        }
        .font(.system(size: 12))
        .disabled(c.volume == nil)
        .help(c.volume == nil ? "This output has no volume control" : "Output volume")
    }
}

struct TimerMenu: View {
    @ObservedObject var c: Controller

    var body: some View {
        MenuPicker(label: "Timer", selection: $c.settings.sleepMinutes, options:
            [(0, "No timer")] + [5, 10, 15, 30, 60, 90, 120, 180, 300, 480].map { ($0, $0 % 60 == 0 ? "\($0 / 60) h" : "\($0) min") })
            .onChange(of: c.settings.sleepMinutes) { c.restartSleepTimer() }
            .help("Fades out and stops after this time")
    }
}

struct SwitchRow: View {
    let title: String
    let caption: String
    @Binding var isOn: Bool

    var body: some View {
        HStack {
            VStack(alignment: .leading, spacing: 1) {
                Text(title).font(.system(size: 12, weight: .medium))
                Text(caption).font(.system(size: 11)).foregroundStyle(.secondary).monospacedDigit().lineLimit(1)
            }
            .accessibilityHidden(true)
            Spacer(minLength: 8)
            Toggle(title, isOn: $isOn).toggleStyle(SmallSwitch()).accessibilityHint(caption)
        }
    }
}

struct AutoToggle: View {
    @ObservedObject var c: Controller

    var body: some View {
        SwitchRow(title: "Auto balance", caption: c.autoCaption, isOn: $c.settings.auto)
            .onChange(of: c.settings.auto) { c.autoToggled() }
            .help("Adjusts bass and treble per track toward the balance you usually listen to")
            .disabled(c.flat)
    }
}

struct AutoPresetToggle: View {
    @ObservedObject var c: Controller

    var body: some View {
        SwitchRow(title: "Auto preset", caption: c.autoPresetCaption, isOn: $c.settings.autoPreset)
            .onChange(of: c.settings.autoPreset) { c.autoPresetToggled() }
            .help("Recognizes the style of the music and picks the preset. Picking one yourself turns it off.")
    }
}

struct ProblemBanner: View {
    let text: String

    var body: some View {
        Label { Text(text) } icon: { Image(systemName: text.hasPrefix("Downloading") ? "arrow.down.circle.fill" : "exclamationmark.triangle.fill").foregroundStyle(Color.accent) }
            .font(.system(size: 12))
            .fixedSize(horizontal: false, vertical: true)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 14).padding(.vertical, 9)
            .background(Color.accent.opacity(0.12))
    }
}

// MARK: - Menu bar

struct QuickView: View {
    @ObservedObject var c: Controller
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                Text(c.settings.enabled ? c.styleName : "Off · \(c.styleName)").font(.system(size: 13, weight: .semibold)).lineLimit(1)
                Spacer()
                PowerSwitch(c: c)
            }
            .padding(.horizontal, 14).padding(.vertical, 11)
            Hairline()
            if let p = c.problem { ProblemBanner(text: p) }
            AutoPresetToggle(c: c).padding(.horizontal, 14).padding(.vertical, 10)
            Hairline()
            favorites.padding(8)
            Hairline()
            VStack(alignment: .leading, spacing: 6) {
                OutputButton(c: c).padding(.horizontal, -6)
                VolumeRow(c: c)
            }
            .padding(.horizontal, 14).padding(.vertical, 10)
            Hairline()
            AutoToggle(c: c).padding(.horizontal, 14).padding(.vertical, 10)
            Hairline()
            sounds.padding(.horizontal, 14).padding(.vertical, 10)
            Hairline()
            HStack {
                Button("Open Bassment") {
                    openWindow(id: "main")
                    NSApp.activate()
                }
                Spacer()
                Button("Quit") { NSApp.terminate(nil) }
            }
            .buttonStyle(QuietButton(outline: false))
            .padding(8)
        }
        .frame(width: 310)
        .background(Color.canvas)
    }

    @ViewBuilder private var favorites: some View {
        if c.favorites.isEmpty {
            Text("Star a preset in the app to add it here.").font(.system(size: 11)).foregroundStyle(.secondary).padding(6)
        } else {
            LazyVGrid(columns: [GridItem(.flexible(), spacing: 2), GridItem(.flexible())], spacing: 2) {
                ForEach(c.favorites, id: \.self) { PresetRow(c: c, id: $0, starrable: false) }
            }
        }
    }

    private var sounds: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                PlayButton(c: c)
                MenuPicker(label: "Sound", selection: $c.settings.sleepSound, options: SleepSound.allCases.map { ($0.rawValue, $0.label) }, width: 124)
                Spacer(minLength: 0)
                TimerMenu(c: c)
            }
            if c.sleeping {
                LevelSlider(label: "Sound level", value: $c.settings.sleepLevel, range: 0...1)
                Text(c.soundCaption).font(.system(size: 11)).foregroundStyle(.secondary)
            }
        }
    }
}

// MARK: - Main window

struct MainView: View {
    @ObservedObject var c: Controller
    @LocalState var tab = Tab.mixer

    enum Tab: String, CaseIterable { case mixer = "Mixer", sounds = "Sounds", bands = "Bands", effects = "Effects" }

    var body: some View {
        HStack(spacing: 0) {
            PresetList(c: c).frame(width: 212)
            Hairline(vertical: true)
            VStack(spacing: 0) {
                PresetHeader(c: c) { c.customize(); tab = .bands }
                Hairline()
                if let p = c.problem { ProblemBanner(text: p) }
                EQGraph(c: c).frame(minHeight: 180)
                Hairline()
                ToneStrip(c: c)
                Hairline()
                tabs
                panel.frame(height: 176)
                Hairline()
                HStack(spacing: 24) {
                    OutputButton(c: c)
                    Spacer(minLength: 0)
                    VolumeRow(c: c).frame(width: 230)
                }
                .padding(.leading, 10).padding(.trailing, 16).frame(height: 42)
            }
        }
        .background(Color.canvas)
        .ignoresSafeArea()
        .frame(minWidth: 900, minHeight: 620)
        // AppKit gives the focus to the first text field: a custom preset would open with its name selected.
        .onAppear { DispatchQueue.main.async { NSApp.keyWindow?.makeFirstResponder(nil) } }
    }

    private var tabs: some View {
        HStack(spacing: 4) {
            ForEach(Tab.allCases, id: \.self) { t in
                Button { tab = t } label: {
                    HStack(spacing: 5) {
                        Text(t.rawValue).font(.system(size: 12, weight: .medium)).foregroundStyle(tab == t ? .primary : .secondary)
                        if t == .sounds && c.sleeping { Circle().fill(Color.accent).frame(width: 5, height: 5) }
                    }
                    .padding(.horizontal, 10).frame(height: 24)
                    .background(tab == t ? Color.selected : .clear, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(tab == t ? .isSelected : [])
            }
            Spacer()
            if tab == .bands && c.customIndex != nil {
                Button { c.addBand() } label: { Label("Add band", systemImage: "plus") }.buttonStyle(QuietButton(outline: false))
            }
        }
        .padding(.horizontal, 10).padding(.top, 8).padding(.bottom, 4)
    }

    @ViewBuilder private var panel: some View {
        switch tab {
        case .mixer: ScrollView { MixerPanel(c: c).padding(.horizontal, 20).padding(.vertical, 6) }
        case .sounds: SoundsPanel(c: c).padding(.horizontal, 20)
        case .bands, .effects:
            if c.customIndex == nil {
                VStack(spacing: 10) {
                    Text("\(c.styleName) is built in. Make a copy to edit its \(tab == .bands ? "bands" : "room and plugins").")
                        .font(.system(size: 12)).foregroundStyle(.secondary)
                    Button("Customize", action: c.customize).buttonStyle(QuietButton())
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else if tab == .bands {
                ScrollView { BandsPanel(c: c).padding(.horizontal, 20).padding(.vertical, 6) }
            } else {
                ScrollView { EffectsPanel(c: c).padding(.horizontal, 20).padding(.vertical, 10) }
            }
        }
    }
}

struct PresetList: View {
    @ObservedObject var c: Controller

    var body: some View {
        let favorites = c.favorites
        let mine = c.settings.presets.map { "custom:\($0.id.uuidString)" }.filter { !favorites.contains($0) }
        let builtIn = Genre.visible.map(\.id).filter { !favorites.contains($0) }
        let order = favorites + mine + builtIn
        ScrollView {
            VStack(alignment: .leading, spacing: 1) {
                AutoPresetToggle(c: c).padding(.horizontal, 8).padding(.top, 10)
                section("Favorites", favorites)
                section("My presets", mine)
                section("Presets", builtIn)
            }
            .padding(.horizontal, 8).padding(.bottom, 12)
        }
        .scrollIndicators(.never)
        .padding(.top, 34) // the window buttons
        .background(Color.sidebar)
        .focusable().focusEffectDisabled()
        .onMoveCommand { dir in
            guard let i = order.firstIndex(of: c.settings.style) else { return }
            let next = dir == .up ? i - 1 : dir == .down ? i + 1 : i
            if order.indices.contains(next) { c.selectStyle(order[next]) }
        }
    }

    @ViewBuilder private func section(_ title: String, _ ids: [String]) -> some View {
        if !ids.isEmpty {
            Text(title).font(.system(size: 11, weight: .medium)).foregroundStyle(.secondary)
                .padding(.horizontal, 8).padding(.top, 12).padding(.bottom, 4)
                .accessibilityAddTraits(.isHeader)
            ForEach(ids, id: \.self) { PresetRow(c: c, id: $0) }
        }
    }
}

struct PresetRow: View {
    @ObservedObject var c: Controller
    let id: String
    var starrable = true
    @LocalState private var hover = false

    var body: some View {
        let selected = c.settings.enabled && c.settings.style == id
        Button { c.selectStyle(id) } label: {
            HStack(spacing: 10) {
                PresetThumb(c: c, id: id, selected: selected)
                Text(c.name(of: id)).font(.system(size: 13, weight: selected ? .medium : .regular))
                    .foregroundStyle(selected ? .primary : Color.primary.opacity(0.75)).lineLimit(1)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 8).frame(height: 28)
            .background(selected ? Color.selected : hover ? .hover : .clear, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(selected ? .isSelected : [])
        .overlay(alignment: .trailing) { if hover && starrable { FavoriteButton(c: c, id: id).padding(.trailing, 2) } }
        .onHover { hover = $0 }
        .contextMenu {
            Button(c.settings.favorites.contains(id) ? "Remove from Favorites" : "Add to Favorites") { c.toggleFavorite(id) }
        }
    }
}

struct FavoriteButton: View {
    @ObservedObject var c: Controller
    let id: String

    var body: some View {
        let on = c.settings.favorites.contains(id)
        Button { c.toggleFavorite(id) } label: {
            Image(systemName: on ? "star.fill" : "star").foregroundStyle(on ? Color.accent : .secondary)
        }
        .buttonStyle(QuietButton(outline: false))
        .help(on ? "Remove from the menu bar favorites" : "Add to the menu bar favorites")
        .accessibilityLabel(on ? "Remove from Favorites" : "Add to Favorites")
    }
}

struct PresetHeader: View {
    @ObservedObject var c: Controller
    let customize: () -> Void

    var body: some View {
        HStack(spacing: 8) {
            if c.customIndex != nil {
                TextField("Name", text: $c.custom.name).textFieldStyle(.plain).font(.system(size: 14, weight: .semibold))
                    .fixedSize().help("Click to rename")
                Text("Custom").foregroundStyle(.secondary)
            } else {
                Text(c.styleName).font(.system(size: 14, weight: .semibold))
                Text("Built-in").foregroundStyle(.secondary)
            }
            FavoriteButton(c: c, id: c.settings.style)
            Spacer()
            if c.customIndex == nil {
                Button("Customize", action: customize).buttonStyle(QuietButton()).help("Make an editable copy of this preset")
            } else {
                Button("Duplicate", action: customize).buttonStyle(QuietButton())
                Button("Delete", role: .destructive, action: c.deleteCustom).buttonStyle(QuietButton())
            }
            Hairline(vertical: true).frame(height: 18).padding(.horizontal, 6)
            Text(c.settings.enabled ? "On" : "Off").foregroundStyle(.secondary).accessibilityHidden(true)
            PowerSwitch(c: c)
        }
        .font(.system(size: 12))
        .padding(.horizontal, 16)
        .frame(height: 44) // no taller toolbar to center the window buttons: it would take this row's clicks
        .background(Color.canvas)
        .gesture(WindowDragGesture()) // there is no title bar to move the window by
    }
}

struct ToneStrip: View {
    @ObservedObject var c: Controller

    var body: some View {
        HStack(spacing: 0) {
            Group {
                tone("Bass", $c.settings.bass)
                Hairline(vertical: true)
                tone("Mid", $c.settings.mid)
                Hairline(vertical: true)
                tone("Treble", $c.settings.treble)
            }
            .disabled(c.flat)
            Hairline(vertical: true)
            VStack(spacing: 10) {
                AutoToggle(c: c)
                SwitchRow(title: "Avoid clipping", caption: "Lowers the volume to fit boosts", isOn: $c.settings.avoidClipping)
            }
            .padding(.horizontal, 16)
            .frame(width: 258)
        }
        .frame(height: 88)
    }

    private func tone(_ label: String, _ v: Binding<Float>) -> some View {
        HStack(spacing: 12) {
            Knob(label: label, value: v, range: -24...24, step: 0.5)
            VStack(alignment: .leading, spacing: 2) {
                Text(label).font(.system(size: 11)).foregroundStyle(.secondary).fixedSize()
                Text(dB(v.wrappedValue)).font(.system(size: 14, weight: .semibold)).monospacedDigit().lineLimit(1).fixedSize()
            }
            .opacity(c.flat ? 0.4 : 1)
            Spacer(minLength: 0)
        }
        .padding(.leading, 16)
        .frame(maxWidth: .infinity)
    }
}

// MARK: - Panels

struct MixerPanel: View {
    @ObservedObject var c: Controller

    var body: some View {
        let rows = c.appRows
        VStack(spacing: 6) {
            if rows.isEmpty {
                Text("No app is playing right now.").foregroundStyle(.secondary).frame(maxWidth: .infinity).padding(.top, 56)
            } else if c.flat {
                Text("Flat plays every app at its own volume.").foregroundStyle(.secondary).frame(maxWidth: .infinity, alignment: .leading)
            }
            ForEach(rows) { row in
                let changed = c.settings.appVolumes[row.bundle] != nil
                HStack(spacing: 10) {
                    Image(nsImage: row.icon).resizable().frame(width: 22, height: 22)
                    Text(row.name).lineLimit(1).frame(width: 150, alignment: .leading)
                    LevelSlider(label: "\(row.name) volume", value: c.volume(row.bundle), range: 0...1) { c.volumeCommitted(row.bundle) }
                    Text(percent(c.settings.appVolumes[row.bundle] ?? 1)).monospacedDigit().foregroundStyle(.secondary)
                        .frame(width: 40, alignment: .trailing)
                    Button { c.resetVolume(row.bundle) } label: { Image(systemName: "arrow.uturn.backward") }
                        .buttonStyle(QuietButton(outline: false))
                        .opacity(changed ? 1 : 0).disabled(!changed)
                        .help("Back to normal volume")
                        .accessibilityLabel("Reset \(row.name) volume")
                }
                .frame(height: 30)
            }
            .disabled(c.flat)
        }
        .font(.system(size: 12))
    }
}

struct SoundsPanel: View {
    @ObservedObject var c: Controller

    var body: some View {
        VStack(spacing: 16) {
            HStack(spacing: 6) { ForEach(SleepSound.allCases) { tile($0) } }
            HStack(spacing: 10) {
                PlayButton(c: c)
                Text(c.soundCaption).foregroundStyle(.secondary).lineLimit(1)
                Spacer()
                Image(systemName: "speaker.wave.2.fill").foregroundStyle(.secondary)
                LevelSlider(label: "Sound level", value: $c.settings.sleepLevel, range: 0...1).frame(width: 130)
                TimerMenu(c: c).padding(.leading, 6)
            }
            Spacer(minLength: 0)
        }
        .font(.system(size: 12))
        .padding(.top, 10)
    }

    private func tile(_ s: SleepSound) -> some View {
        let selected = c.settings.sleepSound == s.rawValue
        return Button { c.settings.sleepSound = s.rawValue } label: {
            VStack(spacing: 7) {
                Image(systemName: s.symbol).font(.system(size: 16)).frame(height: 20).foregroundStyle(selected ? Color.accent : .secondary)
                Text(s.label).font(.system(size: 11)).foregroundStyle(selected ? .primary : .secondary).lineLimit(1).minimumScaleFactor(0.8)
            }
            .frame(maxWidth: .infinity).frame(height: 68).padding(.horizontal, 2)
            .background(selected ? Color.selected : .clear, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 9, style: .continuous).strokeBorder(Color.hairline))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

struct BandsPanel: View {
    @ObservedObject var c: Controller

    var body: some View {
        VStack(spacing: 2) {
            if c.custom.bands.isEmpty { Text("No bands yet.").foregroundStyle(.secondary).padding(.top, 56) }
            ForEach(Array($c.custom.bands.enumerated()), id: \.element.id) { i, $b in band(i, $b) }
        }
        .font(.system(size: 12))
    }

    private func band(_ i: Int, _ b: Binding<Band>) -> some View {
        let v = b.wrappedValue
        return HStack(spacing: 10) {
            Button { b.wrappedValue.on.toggle() } label: {
                Circle().fill(v.on ? Color.band(i) : .clear).overlay(Circle().strokeBorder(Color.band(i), lineWidth: 1.5))
                    .frame(width: 12, height: 12).frame(width: 22, height: 26).contentShape(Rectangle())
            }
            .buttonStyle(.plain).help(v.on ? "Turn this band off" : "Turn this band on")
            .accessibilityLabel("Band \(i + 1)").accessibilityValue(v.on ? "On" : "Off")
            Group {
                MenuPicker(label: "Type", selection: b.kind, options: FilterKind.allCases.map { ($0, $0.label) }, width: 82)
                field("Hz", b.freq, digits: 0, width: 46)
                LevelSlider(label: "Band \(i + 1) gain", value: b.gain, range: -18...18, origin: 0, step: 0.1, color: .band(i))
                    .opacity(v.kind.hasGain ? 1 : 0).disabled(!v.kind.hasGain)
                Text(dB(v.gain)).monospacedDigit().foregroundStyle(.secondary).frame(width: 58, alignment: .trailing)
                    .opacity(v.kind.hasGain ? 1 : 0)
                field("Q", b.q, digits: 2, width: 34).opacity(v.kind.hasQ ? 1 : 0).disabled(!v.kind.hasQ)
            }
            .opacity(v.on ? 1 : 0.5)
            RemoveButton(label: "Remove band \(i + 1)") { c.removeBand(v.id) }
        }
        .frame(height: 32)
    }

    private func field(_ unit: String, _ v: Binding<Float>, digits: Int, width: CGFloat) -> some View {
        HStack(spacing: 4) {
            TextField(unit, value: v, format: .number.precision(.fractionLength(digits)).grouping(.never))
                .textFieldStyle(.plain).multilineTextAlignment(.trailing).monospacedDigit().frame(width: width)
            Text(unit).font(.system(size: 11)).foregroundStyle(.secondary)
        }
        .padding(.horizontal, 8).frame(height: 26)
        .background(Color.hover, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
    }
}

struct EffectsPanel: View {
    @ObservedObject var c: Controller

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            row("Room") {
                MenuPicker(label: "Room", selection: $c.custom.room, options: Room.allCases.map { ($0, $0.label) }, width: 100)
                LevelSlider(label: "Room amount", value: $c.custom.roomMix, range: 0...100).disabled(c.custom.room == .off)
                Text("\(Int(c.custom.roomMix))%").monospacedDigit().foregroundStyle(.secondary).frame(width: 40, alignment: .trailing)
            }
            Hairline()
            ForEach($c.custom.plugins) { $p in
                row(p.name) {
                    Spacer()
                    Button("Open") { c.openPlugin(p.id) }.buttonStyle(QuietButton())
                    Toggle(p.name, isOn: $p.on).toggleStyle(SmallSwitch())
                    RemoveButton(label: "Remove \(p.name)") { c.removePlugin(p.id) }
                }
            }
            row("Plugins") {
                Menu("Add Audio Unit") {
                    ForEach(c.components, id: \.self) { comp in
                        Button("\(comp.manufacturerName) · \(comp.name)") { c.addPlugin(comp) }
                    }
                }
                .menuStyle(.button).buttonStyle(QuietButton()).menuIndicator(.hidden).fixedSize()
                Spacer()
            }
        }
        .font(.system(size: 12))
    }

    private func row(_ title: String, @ViewBuilder _ content: () -> some View) -> some View {
        HStack(spacing: 10) {
            Text(title).lineLimit(1).frame(width: 110, alignment: .leading)
            content()
        }
        .frame(minHeight: 26)
    }
}

struct RemoveButton: View {
    let label: String
    let action: () -> Void

    var body: some View {
        Button(action: action) { Image(systemName: "xmark").font(.system(size: 10, weight: .medium)).foregroundStyle(.secondary) }
            .buttonStyle(QuietButton(outline: false)).help(label).accessibilityLabel(label)
    }
}
