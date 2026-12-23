import AVFoundation
import CoreAudio
import Foundation

struct AppProcess: Identifiable, Hashable {
    let id: AudioObjectID
    let pid: pid_t
    let bundle: String
    let playing: Bool

    static func all() -> [AppProcess] {
        let me = getpid()
        return CA.list(systemObject, kAudioHardwarePropertyProcessObjectList).compactMap { obj in
            let pid = CA.prop(obj, kAudioProcessPropertyPID, pid_t(0)) ?? 0
            guard pid != me, let b = CA.string(obj, kAudioProcessPropertyBundleID), !b.isEmpty else { return nil }
            let playing = (CA.prop(obj, kAudioProcessPropertyIsRunningOutput, UInt32(0)) ?? 0) != 0
            return AppProcess(id: obj, pid: pid, bundle: b, playing: playing)
        }
    }
}

/// One live audio graph: taps → aggregate device → IOProc (voice, bass, EQ) → AVAudioEngine (manual render: plugins, room, limiter) → output device.
/// Structural changes (output, tapped apps, plugin list) build a new Pipeline; parameters change live.
final class Pipeline {
    static let maxFrames = 4096
    static let maxTaps = 64

    let presetID: UUID
    let outputUID: String
    private(set) var sampleRate: Double = 48000
    private(set) var tapBundles: [String?] = []          // nil = global tap
    private(set) var tappedProcesses: Set<AudioObjectID> = []
    private(set) var plugins: [(id: UUID, unit: AVAudioUnit)] = []
    private(set) var failedPlugins: [String] = []
    private(set) var aggregate = AudioObjectID(0)

    private var taps: [AudioObjectID] = []
    private var tapUIDs: [String] = []
    private var procID: AudioDeviceIOProcID?
    private var lastRoom: Room?
    private let gains = UnsafeMutablePointer<Float>.allocate(capacity: maxTaps)
    private let engine = AVAudioEngine()
    private lazy var eq = EQStage(rate: sampleRate)
    private lazy var bass = BassStage(rate: sampleRate)
    private let reverb = AVAudioUnitReverb()
    private var voice: VoiceStage?
    var lateVoice: Int { voice?.missed.load(ordering: .relaxed) ?? 0 } // frames played without their split
    private let limiter = AVAudioUnitEffect(audioComponentDescription: AudioComponentDescription(
        componentType: kAudioUnitType_Effect, componentSubType: kAudioUnitSubType_PeakLimiter,
        componentManufacturer: kAudioUnitManufacturer_Apple, componentFlags: 0, componentFlagsMask: 0))
    private let inBuf = AudioBufferList.allocate(maximumBuffers: 2)
    private let outBuf = AudioBufferList.allocate(maximumBuffers: 2)

    @MainActor
    static func make(output: AudioObjectID, preset: Preset, appVolumes: [String: Float],
                     processes: [AppProcess], analyzer: Analyzer) async throws -> Pipeline {
        guard let uid = CA.string(output, kAudioDevicePropertyDeviceUID) else {
            throw CAError(what: "default output not found", code: 0)
        }
        let p = Pipeline(presetID: preset.id, outputUID: uid)
        do {
            // HAL calls can block for a long time (the first one waits on the permission prompt): keep them off the UI thread.
            try await Task.detached {
                try p.createTaps(appVolumes: appVolumes, processes: processes)
                try p.createAggregate()
            }.value
            await p.loadPlugins(preset.plugins)
            try await Task.detached {
                p.loadVoice(preset.voice)
                try p.startEngine(preset: preset)
                try p.startIO(analyzer: analyzer)
            }.value
        } catch {
            p.stop()
            throw error
        }
        return p
    }

    private init(presetID: UUID, outputUID: String) {
        self.presetID = presetID
        self.outputUID = outputUID
        gains.initialize(repeating: 1, count: Self.maxTaps)
        for buf in [inBuf, outBuf] {
            for i in 0..<2 {
                let data = UnsafeMutablePointer<Float>.allocate(capacity: Self.maxFrames)
                data.initialize(repeating: 0, count: Self.maxFrames)
                buf[i] = AudioBuffer(mNumberChannels: 1, mDataByteSize: UInt32(Self.maxFrames * 4), mData: data)
            }
        }
    }

    deinit {
        stop()
        gains.deallocate()
        for buf in [inBuf, outBuf] {
            for b in buf { b.mData?.deallocate() }
            free(buf.unsafeMutablePointer)
        }
    }

    // MARK: Build

    private func createTaps(appVolumes: [String: Float], processes: [AppProcess]) throws {
        let own = CA.processObject(pid: getpid())
        // Without our own process object the global tap would capture our output: feedback.
        guard own != 0 else { throw CAError(what: "Bassment process not registered with Core Audio", code: 0) }
        var custom: [String: [AudioObjectID]] = [:]
        for p in processes where appVolumes[p.bundle] != nil { custom[p.bundle, default: []].append(p.id) }

        // Only exclude apps we can actually route. On macOS 26+ Core Audio can follow
        // replacement helpers itself, without tearing down the device and the voice delay.
        let routes = custom.keys.sorted().prefix(Self.maxTaps - 1)
        let global = CATapDescription(stereoGlobalTapButExcludeProcesses: [own] + routes.flatMap { custom[$0]! })
        if #available(macOS 26, *) {
            global.bundleIDs = Array(routes)
            global.isProcessRestoreEnabled = true
        }
        try addTap(global, bundle: nil, gain: 1)
        for bundle in routes {
            let objs = custom[bundle]!
            let tap = CATapDescription(stereoMixdownOfProcesses: objs)
            if #available(macOS 26, *) {
                tap.bundleIDs = [bundle]
                tap.isProcessRestoreEnabled = true
            }
            try addTap(tap, bundle: bundle, gain: appVolumes[bundle] ?? 1)
            tappedProcesses.formUnion(objs)
        }
    }

    static func needsTap(_ process: AppProcess, bundles: [String?], ids: Set<AudioObjectID>) -> Bool {
        guard process.playing, !ids.contains(process.id) else { return false }
        if #available(macOS 26, *), bundles.contains(process.bundle) { return false }
        return bundles.count < maxTaps || bundles.contains(process.bundle)
    }

    // Core Audio restores a replacement after exit, but can miss a second simultaneous helper.
    // Update existing descriptions in place so the aggregate device and delay lines survive.
    func refreshRoutes(_ processes: [AppProcess], volumes: [String: Float]) -> Bool {
        tappedProcesses.formIntersection(processes.map(\.id))
        let pending = processes.filter { $0.playing && volumes[$0.bundle] != nil && !tappedProcesses.contains($0.id) }
        if pending.contains(where: { Self.needsTap($0, bundles: tapBundles, ids: tappedProcesses) }) { return false }
        guard #available(macOS 26, *) else { return true }
        for process in pending {
            guard let index = tapBundles.firstIndex(of: process.bundle) else { continue }
            for tap in [taps[0], taps[index]] {
                var address = CA.addr(kAudioTapPropertyDescription)
                var description: Unmanaged<CATapDescription>?
                var size = UInt32(MemoryLayout.size(ofValue: description))
                guard AudioObjectGetPropertyData(tap, &address, 0, nil, &size, &description) == noErr,
                      let d = description?.takeRetainedValue() else { return false }
                if d.processes.contains(process.id) { continue }
                d.processes = d.processes + [process.id]
                var ref = Unmanaged.passUnretained(d)
                guard AudioObjectSetPropertyData(tap, &address, 0, nil, size, &ref) == noErr else { return false }
            }
            tappedProcesses.insert(process.id)
        }
        return true
    }

    private func addTap(_ d: CATapDescription, bundle: String?, gain: Float) throws {
        d.name = "Bassment"
        d.isPrivate = true
        d.muteBehavior = .mutedWhenTapped // apps sound normal again if Bassment stops reading
        var id = AudioObjectID(0)
        try CA.check(AudioHardwareCreateProcessTap(d, &id), "create tap")
        gains[taps.count] = gain
        taps.append(id)
        tapBundles.append(bundle)
        tapUIDs.append(d.uuid.uuidString)
    }

    private func createAggregate() throws {
        let dict: [String: Any] = [
            kAudioAggregateDeviceNameKey: "Bassment",
            kAudioAggregateDeviceUIDKey: "local.bassment.\(UUID().uuidString)",
            kAudioAggregateDeviceMainSubDeviceKey: outputUID,
            kAudioAggregateDeviceIsPrivateKey: true,
            kAudioAggregateDeviceIsStackedKey: false,
            kAudioAggregateDeviceTapAutoStartKey: true,
            kAudioAggregateDeviceSubDeviceListKey: [[kAudioSubDeviceUIDKey: outputUID]],
            kAudioAggregateDeviceTapListKey: tapUIDs.map {
                [kAudioSubTapUIDKey: $0, kAudioSubTapDriftCompensationKey: true] as [String: Any]
            },
        ]
        try CA.check(AudioHardwareCreateAggregateDevice(dict as CFDictionary, &aggregate), "create aggregate device")
        let sr = CA.prop(aggregate, kAudioDevicePropertyNominalSampleRate, Float64(0)) ?? 0
        if sr > 0 { sampleRate = sr }
    }

    @MainActor
    private func loadPlugins(_ list: [Plugin]) async {
        for p in list {
            do {
                let unit = try await AVAudioUnit.instantiate(with: p.desc, options: [])
                if let data = p.state,
                   let dict = try? PropertyListSerialization.propertyList(from: data, format: nil) as? [String: Any] {
                    unit.auAudioUnit.fullState = dict
                }
                plugins.append((p.id, unit))
            } catch {
                failedPlugins.append(p.name)
            }
        }
    }

    private func loadVoice(_ level: Float?) {
        guard let level else { return }
        do {
            voice = try VoiceStage(level: level, sampleRate: sampleRate, split: VoiceModel.shared().run)
        } catch {
            NSLog("Bassment: voice model: %@", "\(error)")
            failedPlugins.append("voice model")
        }
    }

    private func startEngine(preset: Preset) throws {
        guard let fmt = AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: 2) else {
            throw CAError(what: "audio format", code: 0)
        }
        try engine.enableManualRenderingMode(.realtime, format: fmt, maximumFrameCount: AVAudioFrameCount(Self.maxFrames))
        let inPtr = UnsafePointer(inBuf.unsafePointer)
        guard engine.inputNode.setManualRenderingInputPCMFormat(fmt, inputBlock: { _ in inPtr }) else {
            throw CAError(what: "engine input", code: 0)
        }
        let chain: [AVAudioNode] = plugins.map(\.unit) + [reverb, limiter]
        var prev: AVAudioNode = engine.inputNode
        for node in chain {
            engine.attach(node)
            engine.connect(prev, to: node, format: fmt)
            prev = node
        }
        engine.connect(prev, to: engine.mainMixerNode, format: fmt)
        engine.prepare() // before apply: preparing resets the reverb to its default, whatever room was loaded
        apply(preset)
        try engine.start()
    }

    private func startIO(analyzer: Analyzer) throws {
        let render = engine.manualRenderingBlock
        let tapCount = taps.count, gains = self.gains, inB = inBuf, outB = outBuf, voice = self.voice, bass = self.bass, eq = self.eq
        let ring = analyzer.ring, head = analyzer.head, maxFrames = Self.maxFrames
        let L = inB[0].mData!.assumingMemoryBound(to: Float.self)
        let R = inB[1].mData!.assumingMemoryBound(to: Float.self)

        try CA.check(AudioDeviceCreateIOProcIDWithBlock(&procID, aggregate, nil) { _, inData, _, outData, _ in
            let outs = UnsafeMutableAudioBufferListPointer(outData)
            guard outs.count > 0, outs[0].mNumberChannels > 0 else { return }
            let frames = Int(outs[0].mDataByteSize) / (4 * Int(outs[0].mNumberChannels))
            guard frames <= maxFrames else { writeOutput(outs, l: nil, r: nil, frames: 0); return }

            let ins = UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: inData))
            mixTaps(ins, count: tapCount, gains: gains, frames: frames, l: L, r: R)
            // The analyzer sees the music before voice and EQ: the graph shows the source, auto mode judges the source.
            Analyzer.write(ring: ring, head: head, l: L, r: R, frames: frames)
            voice?.process(l: L, r: R, frames: frames)
            bass.process(L, R, frames: frames)
            eq.process(L, R, frames: frames)
            let bytes = UInt32(frames * 4)
            for i in 0..<2 {
                inB[i].mDataByteSize = bytes
                outB[i].mDataByteSize = bytes
            }
            var err: OSStatus = noErr
            let ok = render(AVAudioFrameCount(frames), outB.unsafeMutablePointer, &err) == .success
            // If the engine fails, pass the mix through without plugins, room and limiter instead of going silent.
            let l = ok ? UnsafePointer(outB[0].mData!.assumingMemoryBound(to: Float.self)) : UnsafePointer(L)
            let r = ok ? UnsafePointer(outB[1].mData!.assumingMemoryBound(to: Float.self)) : UnsafePointer(R)
            writeOutput(outs, l: l, r: r, frames: frames)
        }, "create IOProc")
        try CA.check(AudioDeviceStart(aggregate, procID), "start audio")
    }

    // MARK: Live

    func apply(_ p: Preset) {
        if let level = p.voice { voice?.select(level: level) }
        bass.setActive(p.adaptiveBass == true)
        eq.play(p)
        if p.room != lastRoom {
            lastRoom = p.room
            if let r = p.room.preset { reverb.loadFactoryPreset(r) }
        }
        reverb.bypass = p.room == .off
        reverb.wetDryMix = p.room == .off ? 0 : p.roomMix
        for (id, unit) in plugins {
            unit.auAudioUnit.shouldBypassEffect = !(p.plugins.first { $0.id == id }?.on ?? true)
        }
    }

    func setGain(bundle: String, _ v: Float) {
        for (i, b) in tapBundles.enumerated() where b == bundle { gains[i] = v }
    }

    func pluginStates() -> [UUID: Data] {
        var out: [UUID: Data] = [:]
        for (id, unit) in plugins {
            if let s = unit.auAudioUnit.fullState,
               let d = try? PropertyListSerialization.data(fromPropertyList: s, format: .binary, options: 0) {
                out[id] = d
            }
        }
        return out
    }

    func stop() {
        if let procID {
            AudioDeviceStop(aggregate, procID)
            AudioDeviceDestroyIOProcID(aggregate, procID)
            self.procID = nil
        }
        voice?.stop()
        if engine.isRunning { engine.stop() }
        if aggregate != 0 {
            AudioHardwareDestroyAggregateDevice(aggregate)
            aggregate = 0
        }
        for t in taps { AudioHardwareDestroyProcessTap(t) }
        taps = []
    }
}
