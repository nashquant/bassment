import AVFoundation
import BassmentCore
import Foundation

enum SleepSound: String, CaseIterable, Identifiable {
    case pink, brown, rain, ocean, breathe, ambient432, lofi
    var id: String { rawValue }
    var label: String {
        switch self {
        case .pink: "Pink noise"
        case .brown: "Brown noise"
        case .rain: "Rain"
        case .ocean: "Ocean"
        case .breathe: "Slow breathing"
        case .ambient432: "432 Hz ambient"
        case .lofi: "Lo-fi"
        }
    }
    var symbol: String {
        switch self {
        case .pink: "waveform"
        case .brown: "waveform.path"
        case .rain: "cloud.rain"
        case .ocean: "water.waves"
        case .breathe: "wind"
        case .ambient432: "tuningfork"
        case .lofi: "music.note"
        }
    }
}

/// Procedural sleep sounds, all made from noise and oscillators (no audio files). The generators are in
/// the C core (core/src/sounds.c), shared with the Windows app; this is the handle to one.
final class NoiseGen {
    let handle: OpaquePointer

    init(sampleRate: Float) { handle = bm_sound_new(sampleRate)! }
    deinit { bm_sound_free(handle) }

    /// Both are written by the UI while the audio thread renders; the volume is followed smoothly.
    /// Sounds are numbered in the order of SleepSound.allCases.
    var sound: SleepSound {
        get { SleepSound.allCases[Int(bm_sound_kind(handle))] }
        set { bm_sound_set_kind(handle, Int32(SleepSound.allCases.firstIndex(of: newValue)!)) }
    }
    var target: Float {
        get { bm_sound_volume(handle) }
        set { bm_sound_set_volume(handle, newValue) }
    }

    func render(l: UnsafeMutablePointer<Float>, r: UnsafeMutablePointer<Float>, frames: Int) {
        bm_sound_render(handle, l, r, Int32(frames))
    }

    static func breathPeriod(after seconds: Float) -> Float { bm_breath_period(seconds) }
}

/// Plays a NoiseGen on the default output with its own engine. Bassment's taps exclude its own
/// process, so these sounds skip the EQ and play even with the EQ off.
final class Ambience {
    private let engine = AVAudioEngine()
    private let reverb = AVAudioUnitReverb()
    private var gen = NoiseGen(sampleRate: 48000)

    var sound: SleepSound {
        get { gen.sound }
        set { gen.sound = newValue; setReverb(newValue) }
    }
    var gain: Float {
        get { gen.target }
        set { gen.target = newValue }
    }

    init(sound: SleepSound, gain: Float) throws {
        let sr = engine.outputNode.outputFormat(forBus: 0).sampleRate
        guard sr > 0, let fmt = AVAudioFormat(standardFormatWithSampleRate: sr, channels: 2) else {
            throw CAError(what: "no output for sleep sounds", code: 0)
        }
        gen = NoiseGen(sampleRate: Float(sr))
        gen.sound = sound
        gen.target = gain
        let g = gen.handle // the render thread calls the core directly: no Swift objects involved
        let src = AVAudioSourceNode(format: fmt) { _, _, frames, data in
            let b = UnsafeMutableAudioBufferListPointer(data)
            guard b.count >= 2, let l = b[0].mData?.assumingMemoryBound(to: Float.self),
                  let r = b[1].mData?.assumingMemoryBound(to: Float.self) else { return noErr }
            bm_sound_render(g, l, r, Int32(frames))
            return noErr
        }
        setReverb(sound)
        engine.attach(src)
        engine.attach(reverb)
        engine.connect(src, to: reverb, format: fmt)
        engine.connect(reverb, to: engine.mainMixerNode, format: fmt)
        try engine.start()
    }

    /// Cathedral for the ambient music, a small room for lo-fi; none for the noises (already diffuse).
    private func setReverb(_ s: SleepSound) {
        reverb.bypass = s != .ambient432 && s != .lofi
        reverb.loadFactoryPreset(s == .lofi ? .mediumRoom : .cathedral)
        reverb.wetDryMix = s == .lofi ? 15 : 45
    }

    deinit {
        engine.stop() // the render thread must stop before the generator is freed (when `gen` is released)
    }
}
