import AVFoundation

/// The EQ. Values change in place; a preset with other filters fades in on a second EQ unit, because
/// switching a filter on or changing its type while sound goes through it makes a loud click.
final class EQStage {
    private let units = [AVAudioUnitEQ(numberOfBands: maxBands), AVAudioUnitEQ(numberOfBands: maxBands)]
    private let blend = AVAudioMixerNode()
    private var current = 0
    private var preamps: [Float] = [0, 0]
    private var filters: [String] = []     // in the current unit
    private var waiting: Preset?           // arrived during a fade
    private var step: Int?                 // 10 ms each while fading
    private var timer: DispatchSourceTimer?
    private let threaded: Bool
    private static let settle = 10, steps = 40 // the new unit runs silent for 100 ms, then 300 ms of fade

    /// `threaded: false` leaves the calls to `tick` to the caller (self-test).
    init(threaded: Bool = true) { self.threaded = threaded }

    /// Connects the engine's input to both units; returns the node that carries the result.
    func connect(in engine: AVAudioEngine, format: AVAudioFormat) -> AVAudioNode {
        engine.attach(blend)
        units.forEach(engine.attach)
        engine.connect(engine.inputNode, to: units.map { AVAudioConnectionPoint(node: $0, bus: 0) }, fromBus: 0, format: format)
        for (i, u) in units.enumerated() { engine.connect(u, to: blend, fromBus: 0, toBus: i, format: format) }
        return blend
    }

    func play(_ p: Preset) {
        let new = p.bands.map { "\($0.kind)\($0.on)" }
        let running = units[0].engine?.isRunning == true
        if running, new != filters {
            guard step == nil else { waiting = p; return }
            current = 1 - current
            step = 0
        }
        waiting = nil
        filters = new
        preamps[current] = p.preamp
        let top = Float(units[current].outputFormat(forBus: 0).sampleRate * 0.45)
        for (i, band) in units[current].bands.enumerated() {
            guard i < p.bands.count else { band.bypass = true; continue }
            let b = p.bands[i]
            band.filterType = b.kind.av
            band.frequency = min(max(b.freq, 10), top)
            band.gain = b.kind.hasGain ? b.gain : 0
            band.bandwidth = qToOctaves(b.q)
            band.bypass = !b.on
        }
        setLevels()
        guard step == 0, threaded else { return }
        let t = DispatchSource.makeTimerSource(queue: .main)
        t.schedule(deadline: .now() + 0.01, repeating: 0.01, leeway: .milliseconds(1))
        t.setEventHandler { [weak self] in self?.tick() }
        t.resume()
        timer = t
    }

    func tick() {
        guard let s = step else { return }
        step = s + 1 == Self.steps ? nil : s + 1
        setLevels()
        guard step == nil else { return }
        stop()
        if let p = waiting { play(p) }
    }

    func stop() {
        timer?.cancel()
        timer = nil
    }

    private func setLevels() {
        let k = step.map { max(0, Float($0 - Self.settle) / Float(Self.steps - Self.settle)) } ?? 1
        for (i, share) in [(current, k), (1 - current, 1 - k)] {
            units[i].globalGain = share > 0 ? max(-96, preamps[i] + 20 * log10(share)) : -96
        }
    }
}
