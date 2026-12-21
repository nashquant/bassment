import AppKit
import AVFoundation
import CoreAudio
import Foundation
import SwiftUI

if CommandLine.arguments.contains("--selftest") {
    exit(selfTest() ? 0 : 1)
}
if let i = CommandLine.arguments.firstIndex(of: "--snapshot"), i + 1 < CommandLine.arguments.count {
    MainActor.assumeIsolated { snapshot(prefix: CommandLine.arguments[i + 1]) }
    exit(0)
}

/// Writes PNGs of the menu bar panel and the main window, light and dark, with made-up sound in the graph.
/// The windows open behind all others, so they look inactive. Capturing them needs the screen recording permission.
@MainActor func snapshot(prefix: String) {
    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)
    Controller.passive = true
    let c = Controller()
    c.settings.enabled = true
    c.settings.sleepMinutes = 30
    c.settings.sleepLevel = 0 // silent while "playing"
    var brown: Float = 0
    for i in 0..<Analyzer.size { // brown noise: falls toward the treble like music
        brown = brown * 0.985 + Float.random(in: -0.035...0.035)
        c.analyzer.ring[i] = brown + Float.random(in: -0.02...0.02)
    }
    func render(_ name: String, _ view: some View, _ look: NSAppearance.Name, size: NSSize? = nil) {
        let host = NSHostingController(rootView: view)
        let window = NSWindow(contentViewController: host)
        window.styleMask = size == nil ? .borderless : [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView]
        window.titlebarAppearsTransparent = true
        window.titleVisibility = .hidden
        window.appearance = NSAppearance(named: look)
        window.setContentSize(size ?? host.view.fittingSize)
        window.center()
        window.orderBack(nil)
        RunLoop.main.run(until: Date().addingTimeInterval(1.2)) // layout, materials and animations settle
        let shot = Process()
        shot.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
        shot.arguments = ["-x", "-o", "-l\(window.windowNumber)", "\(prefix)-\(name).png"]
        try? shot.run()
        shot.waitUntilExit()
        window.orderOut(nil)
    }
    let canvas = Color.canvas
    let menu = QuickView(c: c)
    func main(_ tab: MainView.Tab = .mixer) -> some View { MainView(c: c, tab: tab) }
    let size = NSSize(width: 940, height: 740)
    c.settings.style = "superBass"
    render("menu-light", menu, .aqua)
    render("main-dark", main(), .darkAqua, size: size)
    render("main-light", main(.sounds), .aqua, size: size)
    render("main-small", main(), .darkAqua, size: NSSize(width: 900, height: 620))
    c.toggleSleep()
    render("menu-dark-playing", menu, .darkAqua)
    render("main-sounds", main(.sounds), .darkAqua, size: size)
    c.toggleSleep()
    c.customize()
    render("main-bands", main(.bands), .darkAqua, size: size)
    render("main-effects", main(.effects), .aqua, size: size)
    c.settings.style = "flat"
    render("main-flat", main(), .darkAqua, size: size)
    c.settings.enabled = false
    c.settings.style = "rock"
    render("main-off", main(.bands), .darkAqua, size: size)
    c.device.kind = .headphones
    c.device.correction = parseAutoEQ(knownCorrections[0].text)
    c.device.correctionSource = knownCorrections[0].source
    c.device.correctionOn = true
    render("device", DeviceOptions(c: c).background(canvas), .darkAqua)
    render("download", ProblemBanner(text: "Downloading the voice model (200 MB)…").frame(width: 500).background(canvas), .darkAqua)
    render("problem", ProblemBanner(text: "Quit eqMac first: two system EQs loop the audio").frame(width: 500).background(canvas), .darkAqua)
}
BassmentApp.main()

/// Checks the pure logic: Q conversion, EQ curve math, tap mixing, settings round trip.
func selfTest() -> Bool {
    var ok = true
    func expect(_ cond: Bool, _ what: String) {
        print(cond ? "ok   \(what)" : "FAIL \(what)")
        ok = ok && cond
    }

    expect(abs(qToOctaves(1.4142) - 1) < 0.01, "Q 1.414 = 1 octave")
    expect(abs(qToOctaves(graphicQ) - 0.5) < 0.01, "graphic band Q = 0.5 octave")

    let idle = AppProcess(id: 12, pid: 123, bundle: "helper", playing: false)
    let active = AppProcess(id: 13, pid: 124, bundle: "helper", playing: true)
    expect(!Pipeline.needsTap(idle, bundles: [nil, "helper"], ids: [11]), "idle helpers never interrupt playback")
    expect(Pipeline.needsTap(active, bundles: [nil], ids: []), "first active app with saved volume needs routing")
    if #available(macOS 26, *) {
        expect(!Pipeline.needsTap(active, bundles: [nil, "helper"], ids: [11]), "replacing a helper keeps audio and voice buffers running")
    }

    let flat = Preset(name: "t", bands: [Band(kind: .peak, freq: 1000, gain: 0, q: 1)])
    expect(abs(responseDB(flat, at: 1000, fs: 48000)) < 1e-6, "0 dB peak is flat")
    let peak = Preset(name: "t", bands: [Band(kind: .peak, freq: 1000, gain: 6, q: 1)])
    expect(abs(responseDB(peak, at: 1000, fs: 48000) - 6) < 0.01, "+6 dB peak at 1 kHz")
    let shelf = Preset(name: "t", preamp: -3, bands: [Band(kind: .lowShelf, freq: 100, gain: 6)])
    expect(abs(responseDB(shelf, at: 20, fs: 48000) - 3) < 0.3, "low shelf +6 with -3 preamp = +3 dB at 20 Hz")
    expect(abs(responseDB(shelf, at: 10000, fs: 48000) + 3) < 0.1, "low shelf leaves 10 kHz alone")

    let boost = Preset(name: "t", bands: graphicBands(Genre.find("bassBooster")!.gains!))
    let at32 = responseDB(boost, at: 32, fs: 48000), at4k = responseDB(boost, at: 4000, fs: 48000)
    expect(at32 > 10.5 && at32 < 13 && abs(at4k) < 0.5, "Bass Booster: ~+11 dB at 32 Hz, flat at 4 kHz")
    expect(basicOffsets(bass: 5, mid: 1, treble: -2) == [5, 5, 5, 1, 1, 1, 1, -2, -2, -2], "Bass/Mid/Treble map 3/4/3 bands")

    // Two stereo taps, interleaved, gains 1 and 0.5.
    let frames = 4
    let abl = AudioBufferList.allocate(maximumBuffers: 2)
    let a = UnsafeMutablePointer<Float>.allocate(capacity: 8), b = UnsafeMutablePointer<Float>.allocate(capacity: 8)
    for i in 0..<8 { a[i] = i % 2 == 0 ? 1 : 2; b[i] = 4 }
    abl[0] = AudioBuffer(mNumberChannels: 2, mDataByteSize: 32, mData: a)
    abl[1] = AudioBuffer(mNumberChannels: 2, mDataByteSize: 32, mData: b)
    let gains = UnsafeMutablePointer<Float>.allocate(capacity: 2)
    gains[0] = 1; gains[1] = 0.5
    let l = UnsafeMutablePointer<Float>.allocate(capacity: frames), r = UnsafeMutablePointer<Float>.allocate(capacity: frames)
    mixTaps(abl, count: 2, gains: gains, frames: frames, l: l, r: r)
    expect((0..<frames).allSatisfy { l[$0] == 3 && r[$0] == 4 }, "mixTaps sums taps with gain")

    let out = UnsafeMutablePointer<Float>.allocate(capacity: 8)
    let outABL = AudioBufferList.allocate(maximumBuffers: 1)
    outABL[0] = AudioBuffer(mNumberChannels: 2, mDataByteSize: 32, mData: out)
    writeOutput(outABL, l: l, r: r, frames: frames)
    expect(out[0] == 3 && out[1] == 4 && out[6] == 3 && out[7] == 4, "writeOutput interleaves L/R")

    var s = Settings()
    s.appVolumes["com.spotify.client"] = 0.5
    s.presets = [Preset(name: "p", plugins: [Plugin(name: "x", type: 1, subType: 2, manufacturer: 3)])]
    var prof = DeviceProfile(kind: .headphones)
    prof.correctionOn = true
    s.devices["uid"] = prof
    s.bass = 4
    s.style = "bassBooster"
    let back = try? JSONDecoder().decode(Settings.self, from: JSONEncoder().encode(s))
    expect(back?.appVolumes["com.spotify.client"] == 0.5 && back?.presets[0].plugins.first?.subType == 2
           && back?.bass == 4 && back?.style == "bassBooster"
           && back?.devices["uid"]?.correctionOn == true && back?.devices["uid"]?.kind == .headphones,
           "settings JSON round trip")
    let partial = try? JSONDecoder().decode(Settings.self, from: Data(#"{"appVolumes":{"a":0.3}}"#.utf8))
    expect(partial?.appVolumes["a"] == 0.3 && partial?.enabled == true && partial?.avoidClipping == false
           && partial?.style == "flat" && partial?.favorites == ["superBass", "rnb", "dance2", "club", "rock", "rnb2", "vocalOnly"]
           && partial!.favorites.allSatisfy { Genre.find($0) != nil },
           "missing settings fields fall back to defaults")

    expect(Genre.visible.count == 14 && Set(Genre.visible.map(\.name)).count == 14
           && Settings().favorites.allSatisfy { id in Genre.visible.contains { $0.id == id } }
           && Genre.find("trebleBooster")?.gains?.last == 11, "hidden presets leave the grid but still resolve")

    expect(Genre.all.count == 31 && Genre.all.allSatisfy { g in
               g.gains.map { $0.count == 10 && g.filters == nil } ?? (g.filters != nil && g.bands.count == g.filters!.count) }
           && Genre.find("club")?.bands.first?.kind == .highPass && Genre.find("noVocals")?.voice == -1,
           "presets.json: 31 presets, each with 10 gains or with filters that all parse")

    MainActor.assumeIsolated {
        Controller.passive = true
        let c = Controller()
        c.settings.bass = 6; c.settings.mid = 3
        c.device.kind = .headphones; c.device.correctionOn = true; c.device.correction = [Band(gain: 5)]
        c.settings.style = "flat"
        let off = c.effective
        c.settings.style = "rock"
        expect(off.bands.isEmpty && off.preamp == 0 && c.effective.bands.count == 11, "Flat applies no EQ: no sliders, no device correction")
        c.settings.enabled = false
        c.settings.autoPreset = true
        c.selectStyle("flat")
        expect(!c.settings.enabled && !c.settings.autoPreset, "Flat leaves the engine off")
        for (id, voice) in [("dance2", nil), ("vocalOnly", Float(1)), ("noVocals", Float(-1))] {
            c.settings.enabled = false
            c.selectStyle(id)
            let first = c.settings.enabled && c.settings.style == id && c.effective.voice == voice
            c.settings.enabled = false
            c.selectStyle(id)
            expect(first && c.settings.enabled && c.effective.voice == voice, "selecting or reselecting \(id) from Off enables its effect")
        }
        c.settings.enabled = false
        c.customize()
        expect(!c.settings.enabled, "editing a copy does not start playback")
    }

    // Two presets with other filters, tones through the real EQ units: the change must not click and must end on the new preset.
    func tones(from a: Preset, to b: Preset, impulse: Bool = false) -> [Float] {
        let fmt = AVAudioFormat(standardFormatWithSampleRate: 44100, channels: 2)!, n = 441
        let engine = AVAudioEngine(), eq = EQStage(threaded: false)
        let src = AVAudioPCMBuffer(pcmFormat: fmt, frameCapacity: 441)!, dst = AVAudioPCMBuffer(pcmFormat: fmt, frameCapacity: 441)!
        src.frameLength = 441; dst.frameLength = 441
        var t = 0, y: [Float] = [], err: OSStatus = 0
        try! engine.enableManualRenderingMode(.realtime, format: fmt, maximumFrameCount: 441)
        _ = engine.inputNode.setManualRenderingInputPCMFormat(fmt) { _ in UnsafePointer(src.audioBufferList) }
        engine.connect(eq.connect(in: engine, format: fmt), to: engine.mainMixerNode, format: fmt)
        engine.prepare()
        eq.play(a)
        try! engine.start()
        for block in 0..<300 {
            if block == 150 { eq.play(b) }
            for i in 0..<n {
                let s = Double(t + i) / 44100 * 2 * .pi
                let x: Float = impulse ? (t + i == 44100 ? 0.01 : 0) : Float(0.1 * sin(s * 55) + 0.05 * sin(s * 220))
                src.floatChannelData![0][i] = x; src.floatChannelData![1][i] = x
            }
            t += n
            _ = engine.manualRenderingBlock(441, dst.mutableAudioBufferList, &err)
            eq.tick()
            y += UnsafeBufferPointer(start: dst.floatChannelData![0], count: n)
        }
        return y
    }
    func curve(_ id: String) -> Preset { let g = Genre.find(id)!; return Preset(name: "", preamp: g.preamp ?? 0, bands: g.curve) }
    let change = tones(from: curve("rnb"), to: curve("superBass")), plain = tones(from: curve("superBass"), to: curve("superBass"))
    let sharp = zip(zip(change, change.dropFirst()), zip(change.dropFirst(2), change.dropFirst(3))).map { abs($1.1 - 3 * $1.0 + 3 * $0.1 - $0.0) }
    expect(sharp[44100...].max()! < 1e-3 && zip(change, plain).suffix(22050).allSatisfy { abs($0 - $1) < 1e-3 },
           "changing presets does not click and ends on the new one")

    func reading(_ scores: [String: Float], beat: Bool = false) -> StyleModel.Reading {
        .init(scores: StyleModel.styles.map { scores[$0.name] ?? 0 }, danceBeat: beat)
    }
    expect(StyleModel.styles.allSatisfy { s in s.name == "Ambient" || Genre.visible.contains { $0.id == s.preset } }, "mapped styles use visible presets")
    let hum = (0..<441000).map { sinf(Float($0 % 44100) / 44100 * 2 * .pi * 50) * 0.1 }
    expect((try? StyleModel().styles(in: hum, fs: 44100)) == .some(nil), "style model loads and does not take a hum for music")
    let dance = curve("dance2")
    let response = tones(from: dance, to: dance, impulse: true)
    func energy(_ samples: ArraySlice<Float>) -> Float { samples.reduce(0) { $0 + $1 * $1 } }
    let total = energy(response[...])
    expect(total > 0 && energy(response[46305...]) < total * 1e-5, "Dance tail after 50 ms is below -50 dB")
    for rate in [44100, 48000] {
        func boost(_ amplitude: Float, _ hz: Float) -> Float {
            let stage = BassStage(rate: Double(rate))
            stage.setActive(true)
            let x = (0..<rate).map { amplitude * sinf(Float($0) * 2 * .pi * hz / Float(rate)) }
            var l = x, r = x
            stage.process(&l, &r, frames: rate)
            let gain = energy(l[(rate / 2)...]) / energy(x[(rate / 2)...])
            stage.setActive(false)
            stage.process(&l, &r, frames: rate)
            l = x; r = x
            stage.process(&l, &r, frames: rate)
            guard l == x, r == x else { return -1 }
            return gain
        }
        let lean = boost(0.02, 74), loud = boost(0.8, 74)
        expect(lean > 2 && loud > 1 && loud < 1.2 && abs(boost(0.1, 2000) - 1) < 0.02,
               "adaptive bass at \(rate) Hz backs off on loud bass and leaves mids intact")
    }
    var intro = StylePicker()
    intro.hear(reading(["Ambient": 0.8, "Classical": 0.2]))
    expect(intro.preset == nil, "ambient intro does not select Classical")
    intro.hear(reading(["Ambient": 0.8, "House": 0.2], beat: true))
    expect(intro.preset == "club", "ambient texture with a dance beat selects Club")
    intro.hear(reading(["Classical": 0.95]))
    expect(intro.preset == "club", "one classical reading cannot switch the preset")
    intro.hear(reading(["Classical": 0.95]))
    expect(intro.preset == "classic", "confirmed classical music can switch the preset")
    intro.hear(reading(["House": 0.31, "Dance": 0.16, "Disco": 0.15, "Latin": 0.14, "Pop": 0.1], beat: true))
    expect(intro.preset == "club" && intro.style == "House", "a house beat beats the grouped dance tags")
    let kick = (0..<320000).map { i -> Float in
        let t = Float(i % 16000) / 32000
        return sin(2 * .pi * 65 * t) * exp(-25 * t)
    }
    expect(StyleModel.hasDanceBeat(kick) && !StyleModel.hasDanceBeat(Array(hum.prefix(320000))), "repeating kick versus steady bass")
    var picker = StylePicker()
    picker.hear(nil)
    expect(picker.preset == nil, "auto preset: no music, no choice")
    picker.hear(reading(["Rock": 0.5, "Metal": 0.2, "Jazz": 0.3]))
    expect(picker.preset == "rock" && picker.style == "Rock", "auto preset: first music picks at once")
    picker.hear(reading(["House": 0.9]))
    expect(picker.preset == "rock", "auto preset: one odd reading changes nothing")
    for _ in 0..<3 { picker.hear(reading(["House": 0.9])) }
    expect(picker.preset == "club" && picker.style == "House", "auto preset: a new style takes over")
    picker.hear(nil)
    expect(picker.preset == "club", "auto preset: a pause keeps the preset")

    // A fake network that calls everything voice: "only voice" gives the music back, later; "no voice" gives silence.
    for (level, fs) in [(Float(1), 44100.0), (-1, 44100), (1, 48000)] {
        guard let v = try? VoiceStage(level: level, sampleRate: fs, threaded: false, split: { l, r, vocals in
            let silence = [Float](repeating: 0, count: l.count)
            return vocals ? (l, r) : (silence, silence)
        }) else { expect(false, "voice stage loads"); break }
        let n = Int(fs * 3) / 512 * 512, src = (0..<n).map { sinf(Float($0) * 0.05) * 0.3 }
        var l = src, r = src.map { -$0 / 2 }
        l.withUnsafeMutableBufferPointer { a in r.withUnsafeMutableBufferPointer { b in
            for i in stride(from: 0, to: n, by: 512) { v.process(l: a.baseAddress! + i, r: b.baseAddress! + i, frames: 512); v.work() }
        } }
        let k: Float = level > 0 ? 1 : 0
        expect(v.missed.load(ordering: .relaxed) == 0
               && (v.delay..<n).allSatisfy { abs(l[$0] - k * src[$0 - v.delay]) < 1e-3 && abs(r[$0] + k * src[$0 - v.delay] / 2) < 1e-3 },
               "voice stage at \(Int(fs)) Hz: \(level > 0 ? "only voice" : "no voice") stays in step, nothing missed")
    }
    for vocals in [true, false] {
        var bins: [Float] = [1, 2, 0, 0, 0.01, 0, 1, 0, 0, 0]
        let mix: [Float] = [1, 2, 3, 4, 1.01, 0, 1.01, 0, 0, 0]
        mix.withUnsafeBufferPointer { VoiceModel.selectStem(&bins, mix: $0, vocals: vocals) }
        let pure: [Float] = vocals ? [1, 2, 0, 0] : [0, 0, 3, 4]
        expect(Array(bins.prefix(4)) == pure && bins[vocals ? 4 : 6] < 0.0001 && bins.suffix(2) == [0, 0],
               "stem selection preserves isolated bins and suppresses leakage (vocals: \(vocals))")
    }
    if let switching = try? VoiceStage(level: 1, sampleRate: 44100, threaded: false, split: { l, r, vocals in
        vocals ? (l, r) : (r, l)
    }) {
        var l = [Float](repeating: 0.25, count: 441), r = l, continuous = true
        for block in 0..<350 {
            if block == 150 { switching.select(level: -1) }
            for i in l.indices { l[i] = 0.25; r[i] = 0.5 }
            switching.process(l: &l, r: &r, frames: l.count)
            switching.work()
            if block >= 100 { continuous = continuous && l.allSatisfy { $0 >= 0.249 && $0 <= 0.501 } }
            if block == 140 { continuous = continuous && l[0] == 0.25 }
        }
        expect(continuous && l[0] == 0.5 && switching.missed.load(ordering: .relaxed) == 0,
               "switching voice stems keeps the delay full without gaps")
    }
    if let stalled = try? VoiceStage(level: -1, sampleRate: 44100, threaded: false, split: { l, r, _ in (l, r) }) {
        var l = [Float](repeating: 0.5, count: stalled.delay + 512), r = l
        stalled.process(l: &l, r: &r, frames: stalled.delay + 512)
        expect(stalled.missed.load(ordering: .relaxed) == 512 && l.allSatisfy { $0 == 0 } && r.allSatisfy { $0 == 0 },
               "No Vocals never plays the original mix when prediction is late")
    }
    let spectrum = STFT(), tone = (0..<VoiceModel.length).map { sinf(Float($0) * 0.05) * 0.3 + sinf(Float($0) * 1.1) * 0.1 }
    var bins = [Float](repeating: 0, count: STFT.bins * 2 * STFT.frames * 2)
    spectrum.forward(tone, into: &bins, ear: 1)
    expect(zip(spectrum.inverse(bins, ear: 1), tone).allSatisfy { abs($0 - $1) < 1e-4 }, "voice spectrum and back gives the same sound")

    let parsed = parseAutoEQ(knownCorrections[0].text)
    expect(parsed.count == 10 && parsed[0].kind == .lowShelf && parsed[1].freq == 9465 && parsed[1].q == 3.34,
           "AutoEQ parse")


    let boosted = [Band(kind: .lowShelf, freq: 90, gain: 9), Band(kind: .peak, freq: 3000, gain: 4, q: 1)]
    let pre = autoPreamp(boosted)
    let top = (0..<200).map { responseDB(Preset(name: "", preamp: pre, bands: boosted),
                                         at: 20 * pow(1000, Double($0) / 199), fs: 48000) }.max()!
    expect(pre < -8 && top <= 0.05, "avoid clipping keeps the peak at 0 dB")
    var steady = AutoEQ()
    for _ in 0..<100 { steady.update(low: -3, high: -12, dt: 2) }
    expect(steady.bass == 0 && steady.treble == 0, "auto: a track like the usual leaves EQ alone")
    var boomy = steady
    for _ in 0..<5 { boomy.update(low: 3, high: -12, dt: 2) }
    expect(boomy.bass < 0 && boomy.bass >= -5 && boomy.treble == 0, "auto: bass-heavy track gets less bass, slowly")
    var fresh = AutoEQ()
    for i in 0..<29 { fresh.update(low: i % 2 == 0 ? 6 : -6, high: -12, dt: 2) }
    expect(fresh.bass == 0 && abs(fresh.reference![0]) < 0.5, "auto: no correction in the first minute; reference is the mean")
    for _ in 0..<60 { boomy.update(low: 9, high: -12, dt: 2) }
    expect(boomy.bass >= -AutoEQ.limit - 0.001 && boomy.bass < -4, "auto: correction capped at the limit")
    expect(NoiseGen.breathPeriod(after: 0) == 10 && abs(NoiseGen.breathPeriod(after: 600) - 11.65) < 0.01
           && NoiseGen.breathPeriod(after: 3600) == 13.3, "breathing: 6/min, slowing to 4.5/min over 20 min")
    for sound in SleepSound.allCases {
        let music = sound == .ambient432 || sound == .lofi // ambient fades in for 9 s; music is partly shared by both ears
        var g = NoiseGen(sampleRate: 48000)
        g.sound = sound
        g.target = 1
        let n = 48000 * (music ? 30 : 5), from = music ? 48000 * 10 : 24000
        let l = UnsafeMutablePointer<Float>.allocate(capacity: n), r = UnsafeMutablePointer<Float>.allocate(capacity: n)
        defer { l.deallocate(); r.deallocate() }
        g.render(l: l, r: r, frames: n)
        var ll = 0.0, rr = 0.0, lr = 0.0
        for i in from..<n { ll += Double(l[i] * l[i]); rr += Double(r[i] * r[i]); lr += Double(l[i] * r[i]) }
        let rms = (ll / Double(n - from)).squareRoot(), corr = lr / (ll * rr).squareRoot()
        expect(abs(l[0]) < 0.01 && (0..<n).allSatisfy { l[$0].isFinite && abs(l[$0]) <= 1 }
               && (music ? rms > 0.04 && rms < 0.14 : rms > 0.07 && rms < 0.16 && abs(corr) < 0.2),
               "sleep \(sound.rawValue): fades in, level in range\(music ? "" : ", wide stereo")")
    }
    return ok
}
