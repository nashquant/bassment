import AudioToolbox
import AVFoundation

/// Turns the singer up or down before the EQ: Apple's voice isolation (AUSoundIsolation) extracts the voice, which is
/// then added to or subtracted from the music. Delays the sound by the unit's latency (~130 ms).
final class VoiceStage {
    private let unit: AUAudioUnit
    private let render: AURenderBlock
    private let pull: AURenderPullInputBlock
    private let voice = AudioBufferList.allocate(maximumBuffers: 2)
    private let dry: UnsafeMutablePointer<Float> // delay line: left, then right
    let delay: Int
    private(set) var working = false // the last isolation render succeeded
    private var pos = 0
    private var stamp = AudioTimeStamp()
    private let input: UnsafeMutablePointer<UnsafeMutablePointer<Float>?>
    private let maxFrames: Int
    private let gain: Float
    /// Peaking filter on the centre of the stereo image, where the lead voice sits: catches what the isolation misses.
    private let b0: Float, b1: Float, b2: Float, a2: Float
    private var z1: Float = 0, z2: Float = 0

    /// gain: isolated voice added to the music; -1 removes it. Do not boost with it: the isolation loses the singer for
    /// moments under a strong beat, and a large boost turns each loss into an audible cut.
    init(gain: Float, centerDB: Float = -20, sampleRate: Double, maxFrames: Int) throws {
        self.gain = gain
        self.maxFrames = maxFrames
        unit = try AUAudioUnit(componentDescription: AudioComponentDescription(
            componentType: kAudioUnitType_Effect, componentSubType: kAudioUnitSubType_AUSoundIsolation,
            componentManufacturer: kAudioUnitManufacturer_Apple, componentFlags: 0, componentFlagsMask: 0))
        guard let fmt = AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: 2),
              let tree = unit.parameterTree,
              let mix = tree.parameter(withAddress: AUParameterAddress(kAUSoundIsolationParam_WetDryMixPercent)),
              let type = tree.parameter(withAddress: AUParameterAddress(kAUSoundIsolationParam_SoundToIsolate)) else {
            throw CAError(what: "voice isolation", code: 0)
        }
        try unit.inputBusses[0].setFormat(fmt)
        try unit.outputBusses[0].setFormat(fmt)
        unit.inputBusses[0].isEnabled = true // off by default: rendering then fails with "no connection"
        unit.maximumFramesToRender = AUAudioFrameCount(maxFrames)
        type.value = AUValue(kAUSoundIsolationSoundType_HighQualityVoice)
        mix.value = 100
        try unit.allocateRenderResources()
        render = unit.renderBlock
        delay = Int((unit.latency * sampleRate).rounded(.down))
        dry = .allocate(capacity: max(delay, 1) * 2)
        dry.initialize(repeating: 0, count: max(delay, 1) * 2)
        for i in 0..<2 {
            let data = UnsafeMutablePointer<Float>.allocate(capacity: maxFrames)
            data.initialize(repeating: 0, count: maxFrames)
            voice[i] = AudioBuffer(mNumberChannels: 1, mDataByteSize: UInt32(maxFrames * 4), mData: data)
        }
        let src = UnsafeMutablePointer<UnsafeMutablePointer<Float>?>.allocate(capacity: 2)
        src.initialize(repeating: nil, count: 2)
        input = src
        pull = { _, _, frames, _, data in
            let out = UnsafeMutableAudioBufferListPointer(data)
            for i in 0..<min(2, out.count) {
                if let d = out[i].mData { memcpy(d, src[i]!, Int(frames) * 4) } else { out[i].mData = UnsafeMutableRawPointer(src[i]) }
                out[i].mDataByteSize = frames * 4
            }
            return noErr
        }
        stamp.mFlags = .sampleTimeValid
        let A = powf(10, centerDB / 40), w = 2 * Float.pi * 1100 / Float(sampleRate), al = sinf(w) / (2 * 0.4), a0 = 1 + al / A
        b0 = (1 + al * A) / a0; b1 = -2 * cosf(w) / a0; b2 = (1 - al * A) / a0; a2 = (1 - al / A) / a0 // a1 = b1
        // The first renders load the neural net and can overrun: do them here, on silence, not on the IO thread.
        let silence = UnsafeMutablePointer<Float>.allocate(capacity: maxFrames * 2)
        defer { silence.deallocate() }
        for _ in 0..<(Int(sampleRate) / maxFrames + 1) {
            silence.initialize(repeating: 0, count: maxFrames * 2)
            process(l: silence, r: silence + maxFrames, frames: maxFrames)
        }
    }

    deinit {
        unit.deallocateRenderResources()
        for b in voice { b.mData?.deallocate() }
        free(voice.unsafeMutablePointer)
        dry.deallocate()
        input.deallocate()
    }

    /// IO thread, in place. If the isolation fails, the delayed music passes unchanged.
    func process(l: UnsafeMutablePointer<Float>, r: UnsafeMutablePointer<Float>, frames: Int) {
        guard frames > 0, frames <= maxFrames else { return }
        input[0] = l
        input[1] = r
        for i in 0..<2 { voice[i].mDataByteSize = UInt32(frames * 4) }
        var flags = AudioUnitRenderActionFlags()
        let ok = render(&flags, &stamp, AUAudioFrameCount(frames), 0, voice.unsafeMutablePointer, pull) == noErr
        working = ok
        stamp.mSampleTime += Double(frames)
        let vl = voice[0].mData!.assumingMemoryBound(to: Float.self), vr = voice[1].mData!.assumingMemoryBound(to: Float.self)
        let k = ok ? gain : 0
        for i in 0..<frames {
            var x = l[i], y = r[i]
            if delay > 0 {
                swap(&x, &dry[pos])
                swap(&y, &dry[delay + pos])
                pos += 1
                if pos == delay { pos = 0 }
            }
            x += k * vl[i]
            y += k * vr[i]
            let side = (x - y) / 2
            var mid = (x + y) / 2
            if ok {
                let out = b0 * mid + z1
                z1 = b1 * mid - b1 * out + z2
                z2 = b2 * mid - a2 * out
                mid = out
            }
            l[i] = mid + side
            r[i] = mid - side
        }
    }
}
