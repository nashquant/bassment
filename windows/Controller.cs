using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Bassment;

/// Owns the settings and the audio graph. Everything here runs on the UI thread.
public sealed class Controller : IMMNotificationClient
{
    public Settings S { get; }
    public event Action? Changed;

    public string OutputName { get; private set; } = "—";
    public string OutputId { get; private set; } = "";
    public string SinkName { get; private set; } = "";
    /// Volume of the real output device; null when it has no volume control.
    public float? Volume { get; private set; }
    public bool Sleeping { get; private set; }
    public DateTime? SleepEnd { get; private set; }
    public string Status { get; private set; } = "Starting";
    public double SampleRate { get; private set; } = 48000;
    public AutoEq Auto { get; } = new();
    public Analyzer Analyzer { get; } = new();
    public List<string> Apps { get; private set; } = new();
    public Pipeline? Pipeline => pipeline;
    /// The app list costs a round of session queries; only refresh it when something uses it.
    public bool WindowOpen { get => windowOpen; set { windowOpen = value; if (value) { RefreshApps(); Fire(); } } }

    /// UI snapshots (--snapshot): no audio, no device switching, no settings writes.
    public static bool Passive;
    public const double FadeSeconds = 600; // the timer fades during its last 10 minutes

    readonly MMDeviceEnumerator en = new();
    readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    readonly DispatcherTimer timer, saveTimer;
    readonly int me = Environment.ProcessId;
    MMDevice? sink, output;
    AudioEndpointVolume? sinkVolume, outVolume;
    Pipeline? pipeline;
    Ambience? ambience;
    bool windowOpen, closed;
    string lastSetDefault = "";
    DateTime lastFailure = DateTime.MinValue;
    float sleepFade = 1;
    (AudioEndpointVolume dev, float v)? volumeBeforeFade;
    int ticks;

    public Controller()
    {
        Log.Write("controller init");
        S = Settings.Load();
        Auto.Reference = S.AutoReference;
        Auto.Samples = S.AutoSamples;
        saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); Save(); };
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => Tick();
        timer.Start();
        en.RegisterEndpointNotificationCallback(this);
        Rebuild();
    }

    void Fire() => Changed?.Invoke();

    /// Every settings edit goes through here: applied live, saved shortly after.
    public void Change(Action<Settings> edit)
    {
        edit(S);
        SettingsChanged();
    }

    // MARK: Output device profile

    public DeviceProfile Device => S.Devices.TryGetValue(OutputId, out var p) ? p : new DeviceProfile();

    static DeviceProfile MakeProfile(MMDevice d, string name)
    {
        var p = new DeviceProfile { Kind = Devices.GuessKind(d) };
        var known = AutoEqFile.Known.FirstOrDefault(k => name.Contains(k.Match, StringComparison.OrdinalIgnoreCase));
        if (known != null)
        {
            p.Correction = AutoEqFile.Parse(known.Text);
            p.CorrectionSource = known.Source;
            p.CorrectionOn = true;
        }
        return p;
    }

    /// One line for the UI: what is being done for this device.
    public string Optimization
    {
        get
        {
            if (Flat) return "Flat · no EQ";
            var d = Device;
            if (d.Kind == OutputKind.headphones && d.CorrectionOn && d.Correction.Count > 0) return $"Optimized: {d.CorrectionSource}";
            return d.Kind == OutputKind.headphones ? "Headphones · no correction profile" : "Speakers · no correction profile";
        }
    }

    public void ImportCorrection(string path)
    {
        List<Band> bands;
        try { bands = AutoEqFile.Parse(File.ReadAllText(path)); }
        catch { bands = new(); }
        if (bands.Count == 0) { Status = "No AutoEQ filters in that file"; Fire(); return; }
        if (!S.Devices.ContainsKey(OutputId)) return;
        Change(_ =>
        {
            var d = Device;
            d.Correction = bands;
            d.CorrectionSource = Path.GetFileNameWithoutExtension(path);
            d.CorrectionOn = true;
        });
    }

    // MARK: Styles

    public static string CustomId(Preset p) => "custom:" + p.Id.ToString("D").ToUpperInvariant();

    public int? CustomIndex
    {
        get
        {
            if (!S.Style.StartsWith("custom:") || !Guid.TryParse(S.Style.Substring(7), out var id)) return null;
            int i = S.Presets.FindIndex(p => p.Id == id);
            return i >= 0 ? i : null;
        }
    }

    public Preset? Custom => CustomIndex is int i ? S.Presets[i] : null;

    public string StyleName => NameOf(S.Style);

    public string NameOf(string id)
    {
        if (id.StartsWith("custom:"))
            return S.Presets.FirstOrDefault(p => string.Equals(CustomId(p), id, StringComparison.OrdinalIgnoreCase))?.Name ?? "?";
        return Genre.Find(id)?.Name ?? "?";
    }

    /// Favorites that still exist (a deleted custom preset drops out).
    public List<string> Favorites => S.Favorites.Where(f => NameOf(f) != "?").ToList();

    public void ToggleFavorite(string id) => Change(s => { if (!s.Favorites.Remove(id)) s.Favorites.Add(id); });

    /// Flat is no EQ at all: sliders, auto mode and device correction are off too.
    public bool Flat => S.Style == "flat";

    /// What actually plays: headphone correction + 10-band graphic EQ (preset + Bass/Mid/Treble) + custom bands.
    public Preset Effective
    {
        get
        {
            if (Flat) return new Preset { Name = "Flat" };
            var d = Device;
            Preset p;
            var gains = new float[10];
            if (Custom is { } c) p = c.Clone();
            else
            {
                var g = Genre.Find(S.Style) ?? Genre.All[0];
                p = new Preset { Name = g.Name, Preamp = g.Preamp, Bands = g.Bands, AdaptiveBass = g.AdaptiveBass };
                if (g.Gains != null) gains = (float[])g.Gains.Clone();
            }
            var offsets = Genre.BasicOffsets(S.Bass + (S.Auto ? Auto.Bass : 0), S.Mid, S.Treble + (S.Auto ? Auto.Treble : 0));
            for (int k = 0; k < 10; k++) gains[k] += offsets[k];
            var correction = d.Kind == OutputKind.headphones && d.CorrectionOn ? d.Correction : new List<Band>();
            p.Bands = correction.Concat(Genre.GraphicBands(gains)).Concat(p.Bands.Where(b => b.On)).Take(Curve.MaxBands).ToList();
            if (S.AvoidClipping)
            {
                p.AdaptiveBass = false;
                p.Preamp = Math.Min(p.Preamp, 0) + Curve.AutoPreamp(p.Bands);
            }
            return p;
        }
    }

    public void SelectStyle(string id)
    {
        if (id != S.Style) Change(s => s.Style = id);
    }

    /// Copies the current curve into a new editable style.
    public void Customize()
    {
        Preset p;
        if (Custom is { } c)
        {
            p = c.Clone();
            p.Id = Guid.NewGuid();
            foreach (var b in p.Bands) b.Id = Guid.NewGuid();
            p.Name += " copy";
        }
        else
        {
            var g = Genre.Find(S.Style) ?? Genre.All[0];
            p = new Preset { Name = $"My {g.Name}", Preamp = g.Preamp, Bands = g.Gains != null ? Genre.GraphicBands(g.Gains) : g.Bands, AdaptiveBass = g.AdaptiveBass };
        }
        Change(s => { s.Presets.Add(p); s.Style = CustomId(p); });
    }

    public void DeleteCustom()
    {
        if (CustomIndex is not int i) return;
        Change(s => { s.Favorites.Remove(s.Style); s.Presets.RemoveAt(i); s.Style = "flat"; });
    }

    public void AddBand()
    {
        if (Custom is { } c && c.Bands.Count < Curve.MaxBands - 20) Change(_ => c.Bands.Add(new Band()));
    }

    public void RemoveBand(Guid id)
    {
        if (Custom is { } c) Change(_ => c.Bands.RemoveAll(b => b.Id == id));
    }

    // MARK: Apps (Windows keeps a volume per app and device; these are the sessions on the pass-through device)

    IEnumerable<(string name, AudioSessionControl session)> Sessions(MMDevice? device)
    {
        if (device == null) yield break;
        SessionCollection? sessions = null;
        try
        {
            var mgr = device.AudioSessionManager;
            mgr.RefreshSessions();
            sessions = mgr.Sessions;
        }
        catch { }
        if (sessions == null) yield break;
        for (int i = 0; i < sessions.Count; i++)
        {
            string? name = null;
            var s = sessions[i];
            try
            {
                int pid = (int)s.GetProcessID;
                if (pid != 0 && pid != me && !s.IsSystemSoundsSession) name = Process.GetProcessById(pid).ProcessName;
            }
            catch { }
            if (name != null) yield return (name, s);
        }
    }

    void RefreshApps()
    {
        var rows = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, s) in Sessions(pipeline != null ? sink : null))
        {
            try
            {
                bool custom = S.AppVolumes.TryGetValue(name, out float v);
                if (custom && Math.Abs(s.SimpleAudioVolume.Volume - v) > 0.005f) s.SimpleAudioVolume.Volume = v;
                if (custom || s.State == AudioSessionState.AudioSessionStateActive) rows.Add(name);
            }
            catch { }
        }
        foreach (var name in S.AppVolumes.Keys) rows.Add(name);
        var list = rows.ToList();
        if (!list.SequenceEqual(Apps)) { Apps = list; Fire(); }
    }

    public float AppVolume(string name) => S.AppVolumes.TryGetValue(name, out float v) ? v : 1;

    public void SetAppVolume(string name, float v)
    {
        S.AppVolumes[name] = v;
        SettingsChanged();
    }

    public void ResetAppVolume(string name)
    {
        S.AppVolumes.Remove(name);
        foreach (var (n, s) in Sessions(sink))
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) try { s.SimpleAudioVolume.Volume = 1; } catch { }
        SettingsChanged();
        RefreshApps();
    }

    bool AnythingPlaying() =>
        Sessions(pipeline != null ? sink : output).Any(x =>
        {
            try { return x.session.State == AudioSessionState.AudioSessionStateActive; } catch { return false; }
        });

    // MARK: Engine

    // Asking Windows for the device list takes hundreds of milliseconds, and the window refreshes on every
    // slider tick: the list is read when devices change, never per refresh.
    List<(string id, string name)> outputs = new();

    void RefreshDevices()
    {
        try { outputs = Devices.Outputs(en).Select(d => (d.ID, Devices.Name(d))).ToList(); }
        catch { outputs = new(); }
    }

    /// Candidates for the pass-through device: every active output except the one being listened on.
    public List<(string id, string name)> SinkChoices() => outputs.Where(d => d.id != OutputId).ToList();

    public List<(string id, string name)> OutputChoices() => outputs.Where(d => d.id != sink?.ID).ToList();

    public void ChooseSink(string id)
    {
        RestoreDefault(); // off the old pass-through device before switching to the new one
        S.Sink = id;
        Rebuild();
        SettingsChanged();
    }

    public void ChooseOutput(string id)
    {
        if (id == OutputId) return;
        S.Output = id;
        if (!S.Enabled || sink == null) Devices.SetDefault(id);
        else if (Devices.Default(en)?.ID != sink.ID) SetDefault(sink.ID); // so Rebuild takes S.Output, not the old default
        Rebuild();
        SettingsChanged();
    }

    void SetDefault(string id)
    {
        lastSetDefault = id;
        Devices.SetDefault(id);
    }

    /// Hands the Windows default back to the real output.
    void RestoreDefault()
    {
        try
        {
            if (sink != null && output != null && Devices.Default(en)?.ID == sink.ID) SetDefault(output.ID);
        }
        catch (Exception e) { Log.Write("restore default failed: " + e.Message); }
    }

    /// The device the user listens on: the Windows default, unless that is our pass-through device
    /// (we set it, or crashed before restoring it), in which case the one we remembered.
    MMDevice? ResolveOutput()
    {
        var def = Devices.Default(en);
        if (def != null && def.ID != sink?.ID) return def;
        if (Devices.Find(en, S.Output) is { } saved && saved.ID != sink?.ID) return saved;
        var others = Devices.Outputs(en).Where(d => d.ID != sink?.ID).ToList();
        return others.FirstOrDefault(d => !Devices.IsVirtual(d)) ?? others.FirstOrDefault();
    }

    public void Rebuild()
    {
        if (closed) return;
        RefreshDevices();
        if (Passive)
        {
            sink = Devices.FindSink(en, S.Sink);
            SinkName = sink != null ? Devices.Name(sink) : "";
            SetOutput(ResolveOutput());
            Status = "Active";
            HookVolume();
            Fire();
            return;
        }
        pipeline?.Dispose();
        pipeline = null;
        Analyzer.Clear();
        try
        {
            sink = Devices.FindSink(en, S.Sink);
            SinkName = sink != null ? Devices.Name(sink) : "";
            var dev = ResolveOutput();
            SetOutput(dev);
            if (!S.Enabled) { RestoreDefault(); Status = "Off"; }
            else if (dev == null) Status = "No output device";
            else if (sink == null) Status = "Choose a pass-through device (see Windows setup)";
            else
            {
                Log.Write($"rebuild: sink={SinkName} output={OutputName}");
                Save(); // the watchdog reads the real output from disk if we die
                Watchdog.Start();
                SetDefault(sink.ID);
                pipeline = new Pipeline(sink, dev, Effective, Analyzer, Math.Clamp(S.BufferMs, Bridge.DefaultMs, 60), exclusive: S.LowDelay);
                pipeline.Failed += e => ui.InvokeAsync(() => PipelineFailed(e));
                SampleRate = pipeline.SampleRate;
                Status = "Active";
                Log.Write($"active: sr={SampleRate:0} buffer={pipeline.Bridge.TargetMs:0} ms{(pipeline.Exclusive ? $", low delay ({pipeline.WaveFormat.BitsPerSample}-bit)" : "")}");
            }
        }
        catch (Exception e)
        {
            pipeline?.Dispose();
            pipeline = null;
            RestoreDefault();
            Status = "Error: " + e.Message;
            Log.Write("rebuild failed: " + e);
        }
        HookVolume();
        // The sleep sounds either have their own stream or ride in the pipeline (low delay): start them
        // again where they now belong. Taking the output for ourselves also ends their own stream.
        if (Sleeping && output != null && (ambience == null || ambience.Hosted || LowDelayActive || (S.SoundsThroughEq && pipeline != null)))
        {
            ambience?.Dispose();
            try { ambience = new Ambience(output, pipeline, SleepSoundValue, S.SleepLevel * sleepFade, Analyzer, S.SoundsThroughEq); }
            catch { ambience = null; StopSleep(false); }
        }
        RefreshApps();
        Fire();
    }

    /// "Low delay" is on and the output accepted it.
    public bool LowDelayActive => pipeline?.Exclusive == true;

    /// Whether the built-in sounds are equalized. They are whenever they ride in the pipeline before its EQ,
    /// which needs the EQ to be on; with it off they play as they are.
    public bool SoundsShaped => ambience is { Hosted: true } && pipeline?.ExtraThroughEq == true;

    public void SetSoundsThroughEq(bool on)
    {
        if (S.SoundsThroughEq == on) return;
        S.SoundsThroughEq = on;
        Save();
        if (Sleeping && output != null) // move the playing sound to where it now belongs
        {
            ambience?.Dispose();
            try { ambience = new Ambience(output, pipeline, SleepSoundValue, S.SleepLevel * sleepFade, Analyzer, on); }
            catch { ambience = null; StopSleep(false); }
        }
        Fire();
    }

    public void SetLowDelay(bool on)
    {
        if (S.LowDelay == on) return;
        S.LowDelay = on;
        Save();
        Rebuild();
    }

    void PipelineFailed(Exception e)
    {
        Log.Write("pipeline failed: " + e.Message);
        if (closed) return;
        // A device vanished or changed format: rebuild once. Twice in a row means it will not work.
        if (DateTime.Now - lastFailure < TimeSpan.FromSeconds(10))
        {
            pipeline?.Dispose();
            pipeline = null;
            RestoreDefault();
            Status = "Error: " + e.Message;
            Fire();
            return;
        }
        lastFailure = DateTime.Now;
        Rebuild();
    }

    void SetOutput(MMDevice? dev)
    {
        output = dev;
        string id = dev?.ID ?? "", name = dev != null ? Devices.Name(dev) : "—";
        bool moved = id != OutputId;
        OutputId = id;
        OutputName = name;
        if (dev == null) return;
        S.Output = id;
        if (!S.Devices.ContainsKey(id)) S.Devices[id] = MakeProfile(dev, name);
        if (moved && Sleeping) // the sleep stream stays on the old device: move it
        {
            RestoreVolume();
            ambience?.Dispose();
            try { ambience = new Ambience(dev, pipeline, SleepSoundValue, S.SleepLevel * sleepFade, Analyzer, S.SoundsThroughEq); }
            catch { ambience = null; StopSleep(false); }
        }
    }

    // MARK: Volume
    // Volume keys act on the Windows default device, which is the pass-through device while the EQ is on.
    // Its volume and mute are mirrored onto the real output (and back), so the keys keep working as usual.
    // Windows applies a software volume before the loopback capture, so the pipeline undoes that one:
    // the level is then set once, by the real device.

    void HookVolume()
    {
        if (sinkVolume != null) sinkVolume.OnVolumeNotification -= SinkVolumeChanged;
        if (outVolume != null) outVolume.OnVolumeNotification -= OutVolumeChanged;
        sinkVolume = outVolume = null;
        try { outVolume = output?.AudioEndpointVolume; } catch { }
        try { sinkVolume = pipeline != null ? sink?.AudioEndpointVolume : null; } catch { }
        if (outVolume != null) outVolume.OnVolumeNotification += OutVolumeChanged;
        if (sinkVolume != null) sinkVolume.OnVolumeNotification += SinkVolumeChanged;
        RefreshVolume();
    }

    void RefreshVolume()
    {
        try
        {
            Volume = outVolume?.MasterVolumeLevelScalar;
            if (outVolume != null && sinkVolume != null) Mirror(outVolume, sinkVolume);
        }
        catch { Volume = null; }
        Compensate();
    }

    void Compensate()
    {
        if (pipeline == null) return;
        float gain = 1;
        try
        {
            if (sinkVolume != null && !Devices.HasHardwareVolume(sinkVolume) && !sinkVolume.Mute)
                gain = MathF.Pow(10, Math.Clamp(-sinkVolume.MasterVolumeLevel, 0, 60) / 20);
        }
        catch { }
        pipeline.InputGain = gain;
        // In low delay Windows' volume control for the output is skipped along with its mixer. A device
        // with its own volume control still obeys; for any other, the pipeline sets the level.
        float volume = 1;
        try
        {
            if (pipeline.Exclusive && outVolume != null && !Devices.HasHardwareVolume(outVolume))
                volume = outVolume.Mute ? 0 : MathF.Pow(10, Math.Clamp(outVolume.MasterVolumeLevel, -96, 0) / 20);
        }
        catch { }
        pipeline.OutputGain = volume;
    }

    static void Mirror(AudioEndpointVolume from, AudioEndpointVolume to)
    {
        try
        {
            if (Math.Abs(to.MasterVolumeLevelScalar - from.MasterVolumeLevelScalar) > 0.004f)
                to.MasterVolumeLevelScalar = from.MasterVolumeLevelScalar;
            if (to.Mute != from.Mute) to.Mute = from.Mute;
        }
        catch { }
    }

    void OutVolumeChanged(AudioVolumeNotificationData d) => ui.InvokeAsync(() => { RefreshVolume(); Fire(); });

    void SinkVolumeChanged(AudioVolumeNotificationData d) => ui.InvokeAsync(() =>
    {
        if (outVolume != null && sinkVolume != null) Mirror(sinkVolume, outVolume);
        Compensate();
    });

    public void SetVolume(float v)
    {
        try
        {
            if (outVolume == null) return;
            outVolume.MasterVolumeLevelScalar = v;
            Volume = v;
        }
        catch { }
    }

    // MARK: Sleep sounds

    SleepSound SleepSoundValue => Enum.TryParse<SleepSound>(S.SleepSound, out var s) ? s : SleepSound.brown;

    public void ToggleSleep()
    {
        if (Sleeping) { StopSleep(true); Fire(); return; }
        try
        {
            if (output == null) throw new InvalidOperationException("no output device");
            ambience = new Ambience(output, pipeline, SleepSoundValue, S.SleepLevel, Analyzer, S.SoundsThroughEq);
            Sleeping = true;
            RestartSleepTimer();
        }
        catch (Exception e)
        {
            Status = "Sleep sounds: " + e.Message;
        }
        Fire();
    }

    public void RestartSleepTimer()
    {
        RestoreVolume();
        sleepFade = 1;
        if (ambience != null) ambience.Gain = S.SleepLevel;
        SleepEnd = Sleeping && S.SleepMinutes > 0 ? DateTime.Now.AddMinutes(S.SleepMinutes) : null;
        Fire();
    }

    void StopSleep(bool restore)
    {
        ambience?.Dispose();
        ambience = null;
        Sleeping = false;
        SleepEnd = null;
        sleepFade = 1;
        if (restore) RestoreVolume(); else volumeBeforeFade = null;
    }

    void RestoreVolume()
    {
        if (volumeBeforeFade is { } saved) try { saved.dev.MasterVolumeLevelScalar = saved.v; } catch { }
        volumeBeforeFade = null;
    }

    /// Fades the sleep sound and the output volume (music too) to zero by the end of the timer.
    void RunSleepTimer()
    {
        if (ambience == null || SleepEnd is not { } end) return;
        double left = (end - DateTime.Now).TotalSeconds;
        sleepFade = (float)Math.Clamp(left / Math.Min(FadeSeconds, S.SleepMinutes * 60.0), 0, 1);
        ambience.Gain = S.SleepLevel * sleepFade;
        if (sleepFade < 1 && volumeBeforeFade == null && outVolume != null && Volume is { } v) volumeBeforeFade = (outVolume, v);
        if (volumeBeforeFade is { } saved) try { saved.dev.MasterVolumeLevelScalar = saved.v * sleepFade; } catch { }
        if (left <= 0)
        {
            // Bring the volume back only if nothing else plays: music still on stays silent until morning.
            StopSleep(!AnythingPlaying());
            Fire();
        }
    }

    // MARK: Auto mode

    public void AutoToggled()
    {
        if (!S.Auto)
        {
            Auto.Bass = 0;
            Auto.Treble = 0;
            pipeline?.Apply(Effective);
        }
    }

    void RunAuto()
    {
        if (!S.Auto || pipeline == null || Analyzer.Balance(SampleRate) is not { } b) return;
        Auto.Update(b.low, b.high, 2);
        if (Log.Debug) Log.Write($"auto low={b.low:0.0} high={b.high:0.0} -> bass {Auto.Bass:+0.0;-0.0} treble {Auto.Treble:+0.0;-0.0}");
        pipeline.Apply(Effective);
        if (++ticks % 30 == 0) // persist the learned balance every minute
        {
            S.AutoReference = Auto.Reference;
            S.AutoSamples = Auto.Samples;
            saveTimer.Stop();
            saveTimer.Start();
        }
        Fire();
    }

    void Tick()
    {
        if (closed) return;
        RunAuto();
        RunSleepTimer();
        if (windowOpen || S.AppVolumes.Count > 0) RefreshApps();
        if (pipeline is { } live && live.Bridge.TargetMs > Math.Max(S.BufferMs, Bridge.DefaultMs) + 0.5)
        {
            // A dropout made the buffer longer. Remember it, so this machine does not have to find out again.
            S.BufferMs = Math.Round(live.Bridge.TargetMs);
            Log.Write($"dropout: buffer is now {S.BufferMs:0} ms");
            Save();
        }
        if (Log.Debug && pipeline is { } p)
            Log.Write($"peak={Analyzer.Peak():0.0000} fill={p.Bridge.FillMs:0.0}/{p.Bridge.TargetMs:0} ms adj={p.Bridge.Adjust * 1e6:0} ppm underruns={p.Bridge.Underruns} late={p.LateReads} maxgap={p.MaxReadGapMs:0.0} ms");
    }

    void SettingsChanged()
    {
        if (ambience != null)
        {
            ambience.Sound = SleepSoundValue;
            ambience.Gain = S.SleepLevel * sleepFade;
        }
        pipeline?.Apply(Effective);
        saveTimer.Stop();
        saveTimer.Start();
        Fire();
    }

    void Save()
    {
        if (Passive) return;
        try { S.Save(); } catch (Exception e) { Log.Write("save failed: " + e.Message); }
    }

    /// Stops audio and gives the default device back. Safe to call more than once (quit, crash, logoff).
    public void Close()
    {
        if (closed) return;
        closed = true;
        timer.Stop();
        saveTimer.Stop();
        try { en.UnregisterEndpointNotificationCallback(this); } catch { }
        RestoreVolume();
        ambience?.Dispose();
        pipeline?.Dispose();
        pipeline = null;
        RestoreDefault();
        Save();
        Log.Write("closed");
    }

    // MARK: Device notifications (arrive on a COM thread)

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow != DataFlow.Render || role != Role.Multimedia) return;
        ui.InvokeAsync(() =>
        {
            if (closed || defaultDeviceId == lastSetDefault || defaultDeviceId == sink?.ID) return;
            // The user (or Windows, after plugging something in) picked another output: follow it.
            Log.Write("default output changed");
            Rebuild();
        });
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        ui.InvokeAsync(() =>
        {
            if (closed) return;
            bool lost = newState != DeviceState.Active && (deviceId == OutputId || deviceId == sink?.ID);
            bool waiting = newState == DeviceState.Active && S.Enabled && pipeline == null;
            if (lost || waiting) Rebuild();
            else { RefreshDevices(); Fire(); } // device lists in the UI
        });
    }

    public void OnDeviceAdded(string pwstrDeviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
}
