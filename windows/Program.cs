using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using WF = System.Windows.Forms;

namespace Bassment;

public static class Program
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--selftest") || args.Contains("--looptest"))
        {
            AttachConsole(-1); // a windowed app has no console of its own; borrow the caller's
            try { return args.Contains("--selftest") ? (SelfTest.Run() ? 0 : 1) : LoopTest.Run(); }
            catch (Exception e) { Console.WriteLine("FAIL " + e); return 1; }
        }

        if (args.Contains("--watch")) return Watchdog.Run(args);
        if (args.Contains("--snapshot")) return Snapshot(args);

        using var mutex = new Mutex(true, @"Local\Bassment", out bool first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Bassment.Show");
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Bassment.Quit");
        if (args.Contains("--quit")) { if (!first) quit.Set(); return 0; } // asks a running Bassment to quit cleanly
        if (!first) { show.Set(); return 0; } // already running: bring its window forward

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var c = new Controller();
        Theme.Apply(app, c.S.Theme);
        var window = new MainWindow(c);

        using var tray = new WF.NotifyIcon { Text = "Bassment", Visible = true };
        try { tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!); }
        catch { tray.Icon = System.Drawing.SystemIcons.Application; }
        var menu = new WF.ContextMenuStrip();
        tray.ContextMenuStrip = menu;

        void Quit()
        {
            window.Quitting = true;
            tray.Visible = false;
            c.Close();
            app.Shutdown();
        }

        menu.Opening += (_, e) =>
        {
            Theme.Apply(menu);
            menu.Items.Clear();
            WF.ToolStripMenuItem Item(string text, Action click, bool check = false)
            {
                var i = new WF.ToolStripMenuItem(text) { Checked = check };
                i.Click += (_, _) => click();
                menu.Items.Add(i);
                return i;
            }
            Item($"On  ({c.Status})", () => { c.Change(s => s.Enabled = !s.Enabled); c.Rebuild(); }, c.S.Enabled);
            menu.Items.Add(new WF.ToolStripSeparator());
            foreach (var id in c.Favorites) Item(c.NameOf(id), () => c.SelectStyle(id), c.S.Style == id);
            if (!c.Favorites.Contains(c.S.Style)) Item($"Now: {c.StyleName}", () => { }).Enabled = false;
            if (c.S.Style != "flat") Item("Flat", () => c.SelectStyle("flat"));
            menu.Items.Add(new WF.ToolStripSeparator());
            Item("Auto", () => { c.Change(s => s.Auto = !s.Auto); c.AutoToggled(); }, c.S.Auto);
            string sound = Enum.TryParse<SleepSound>(c.S.SleepSound, out var ss) ? ss.Label() : "Sound";
            Item(c.Sleeping ? $"Stop {sound}" : $"Play {sound}", c.ToggleSleep, c.Sleeping);
            menu.Items.Add(new WF.ToolStripSeparator());
            Item("Open Bassment", window.ShowFront);
            Item("Keep on top", () => c.Change(s => s.KeepOnTop = !s.KeepOnTop), c.S.KeepOnTop);
            Item("Quit", Quit);
            e.Cancel = false;
        };
        tray.MouseClick += (_, e) => { if (e.Button == WF.MouseButtons.Left) window.ShowFront(); };

        // A second launch asks the first to show itself, or (--quit) to quit.
        var waiter = new Thread(() =>
        {
            while (true)
            {
                if (WaitHandle.WaitAny(new WaitHandle[] { show, quit }) == 0) app.Dispatcher.InvokeAsync(window.ShowFront);
                else { app.Dispatcher.InvokeAsync(Quit); return; }
            }
        }) { IsBackground = true };
        waiter.Start();

        // Whatever ends the process, the default device goes back to the real output.
        app.SessionEnding += (_, _) => c.Close();
        app.Exit += (_, _) => c.Close();
        app.DispatcherUnhandledException += (_, e) => { Log.Write("crash: " + e.Exception); c.Close(); };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { Log.Write("crash: " + e.ExceptionObject); c.Close(); };

        if (!args.Contains("--tray")) window.Show();
        app.Run();
        return 0;
    }

    /// Renders the main window to a PNG to check layout: --snapshot <file.png> [custom]
    static int Snapshot(string[] args)
    {
        int i = Array.IndexOf(args, "--snapshot");
        if (i + 1 >= args.Length) return 2;
        Controller.Passive = true;
        var c = new Controller();
        // --snapshot <file.png> [custom] [light|dark]
        Theme.Apply(new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown },
                    args.Contains("light") ? "light" : args.Contains("dark") ? "dark" : c.S.Theme);
        if (args.Contains("custom")) c.Customize();
        // Something to draw in the spectrum: the built-in lo-fi generator stands in for music.
        var demo = new NoiseGen(48000) { Sound = SleepSound.lofi, Target = 1 };
        float[] dl = new float[48000 * 3], dr = new float[dl.Length];
        demo.Render(dl, dr, dl.Length);
        c.Analyzer.Write(dl, dr, dl.Length);
        var window = new MainWindow(c) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, ShowInTaskbar = false, Height = 1500 };
        window.Show();
        foreach (var x in LogicalChildren(window).OfType<System.Windows.Controls.Expander>()) x.IsExpanded = true;
        if (args.Contains("switch")) Theme.Set(Theme.P.Dark ? "light" : "dark"); // checks that a live change reaches everything
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var root = (FrameworkElement)window.Content;
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var back = new System.Windows.Media.DrawingVisual();
        using (var dc = back.RenderOpen()) dc.DrawRectangle(Theme.Solid(Theme.P.Base), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        bmp.Render(back);
        bmp.Render(root);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using (var f = System.IO.File.Create(args[i + 1])) enc.Save(f);
        // How long one settings change takes to reach every control: this is what a slider drag feels like.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int k = 0; k < 50; k++) c.Change(s => s.Bass = k % 2);
        c.Change(s => s.Bass = 0);
        AttachConsole(-1);
        Console.WriteLine($"window refresh: {watch.Elapsed.TotalMilliseconds / 51:0.00} ms per change");
        window.Quitting = true;
        window.Close();
        return 0;
    }

    static IEnumerable<DependencyObject> LogicalChildren(DependencyObject o)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(o).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var x in LogicalChildren(child)) yield return x;
        }
    }
}

/// A second, tiny Bassment process that outlives the first. If Bassment is killed or crashes while the
/// pass-through device is the Windows default, every app would go silent; this puts the real output back.
public static class Watchdog
{
    static System.Diagnostics.Process? running;

    public static void Start()
    {
        try
        {
            if (running is { HasExited: false }) return;
            running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
            {
                ArgumentList = { "--watch", Environment.ProcessId.ToString() },
                UseShellExecute = false, CreateNoWindow = true,
            });
        }
        catch (Exception e) { Log.Write("watchdog not started: " + e.Message); }
    }

    public static int Run(string[] args)
    {
        int i = Array.IndexOf(args, "--watch");
        if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out int pid)) return 2;
        try { System.Diagnostics.Process.GetProcessById(pid).WaitForExit(); } catch { /* already gone */ }
        try
        {
            var en = new MMDeviceEnumerator();
            var s = Settings.Load();
            var sink = Devices.FindSink(en, s.Sink);
            // A clean quit has already restored the default; so has a new Bassment that took over.
            if (sink == null || Devices.Default(en)?.ID != sink.ID) return 0;
            using (var mutex = new Mutex(false, @"Local\Bassment"))
            {
                try { if (!mutex.WaitOne(0)) return 0; } catch (AbandonedMutexException) { }
            }
            var dev = Devices.Find(en, s.Output) ?? Devices.Outputs(en).FirstOrDefault(d => d.ID != sink.ID && !Devices.IsVirtual(d));
            if (dev == null || dev.ID == sink.ID) return 0;
            Devices.SetDefault(dev.ID);
            Log.Write("watchdog: Bassment ended without cleaning up; default output restored");
        }
        catch (Exception e) { Log.Write("watchdog failed: " + e.Message); }
        return 0;
    }
}

/// Checks the pure logic: EQ curve math, filters, resampler, limiter, settings round trip, sleep sounds.
public static class SelfTest
{
    public static bool Run()
    {
        bool ok = true;
        void Expect(bool cond, string what)
        {
            Console.WriteLine((cond ? "ok   " : "FAIL ") + what);
            ok = ok && cond;
        }
        Preset P(float preamp, params Band[] bands) => new() { Name = "t", Preamp = preamp, Bands = bands.ToList() };

        Expect(Math.Abs(Curve.ResponseDb(P(0, new Band(FilterKind.peak, 1000, 0, 1)), 1000, 48000)) < 1e-6, "0 dB peak is flat");
        Expect(Math.Abs(Curve.ResponseDb(P(0, new Band(FilterKind.peak, 1000, 6, 1)), 1000, 48000) - 6) < 0.01, "+6 dB peak at 1 kHz");
        var shelf = P(-3, new Band(FilterKind.lowShelf, 100, 6));
        Expect(Math.Abs(Curve.ResponseDb(shelf, 20, 48000) - 3) < 0.3, "low shelf +6 with -3 preamp = +3 dB at 20 Hz");
        Expect(Math.Abs(Curve.ResponseDb(shelf, 10000, 48000) + 3) < 0.1, "low shelf leaves 10 kHz alone");

        var boost = new Preset { Bands = Genre.GraphicBands(Genre.Find("bassBooster")!.Gains!) };
        double at32 = Curve.ResponseDb(boost, 32, 48000), at4k = Curve.ResponseDb(boost, 4000, 48000);
        Expect(at32 > 10.5 && at32 < 13 && Math.Abs(at4k) < 0.5, "Bass Booster: ~+11 dB at 32 Hz, flat at 4 kHz");
        Expect(Genre.BasicOffsets(5, 1, -2).SequenceEqual(new float[] { 5, 5, 5, 1, 1, 1, 1, -2, -2, -2 }), "Bass/Mid/Treble map 3/4/3 bands");

        // The filters that run on the audio match the drawn curve.
        float[] Sine(double f, double fs, int n, float amp) => Enumerable.Range(0, n).Select(i => amp * (float)Math.Sin(2 * Math.PI * f * i / fs)).ToArray();
        float PeakOf(float[] x, int from) => x.Skip(from).Max(Math.Abs);
        foreach (var (f, expected) in new[] { (1000.0, 6.0), (100.0, Curve.ResponseDb(P(0, new Band(FilterKind.peak, 1000, 6, 1)), 100, 48000)) })
        {
            var eq = new EqChain(48000);
            eq.Set(P(0, new Band(FilterKind.peak, 1000, 6, 1)));
            float[] l = Sine(f, 48000, 48000, 0.1f), r = (float[])l.Clone();
            eq.Process(l, r, l.Length);
            double db = 20 * Math.Log10(PeakOf(l, 24000) / 0.1);
            Expect(Math.Abs(db - expected) < 0.1 && l.SequenceEqual(r), $"EQ filter: {expected:+0.0;-0.0} dB at {f:0} Hz");
        }

        var lim = new Limiter(48000);
        float[] hot = Sine(200, 48000, 48000, 2f), hot2 = (float[])hot.Clone();
        lim.Process(hot, hot2, hot.Length);
        float[] quiet = Sine(200, 48000, 48000, 0.5f), quiet2 = (float[])quiet.Clone();
        new Limiter(48000).Process(quiet, quiet2, quiet.Length);
        Expect(hot.All(v => Math.Abs(v) <= 1) && PeakOf(hot, 24000) > 0.9f && Math.Abs(PeakOf(quiet, 24000) - 0.5f) < 0.001f,
               "limiter holds +6 dB over full scale under 0 dBFS and leaves quiet audio alone");

        foreach (double outRate in new[] { 48000.0, 44100.0 })
        {
            var bridge = new Bridge(48000, outRate);
            var src = new float[480 * 2];
            float[] l = new float[(int)(outRate / 100)], r = new float[l.Length];
            var got = new List<float>();
            long n = 0;
            for (int block = 0; block < 300; block++) // 3 s in 10 ms blocks, writer and reader in step
            {
                for (int i = 0; i < 480; i++, n++) src[i * 2] = src[i * 2 + 1] = 0.5f * (float)Math.Sin(2 * Math.PI * 1000 * n / 48000);
                bridge.Write(src, 480);
                bridge.Read(l, r, l.Length);
                got.AddRange(l);
            }
            var tail = got.Skip(got.Count / 2).ToArray();
            double amp = Tone.Amplitude(tail, 1000, outRate);
            Expect(Math.Abs(amp - 0.5) < 0.005 && tail.Max(Math.Abs) < 0.51 && bridge.Underruns == 0,
                   $"bridge 48000 → {outRate:0}: 1 kHz comes through at the same level, no dropouts");
        }

        var s = new Settings { Bass = 4, Style = "bassBooster" };
        s.AppVolumes["spotify"] = 0.5f;
        s.Presets.Add(new Preset { Name = "p", Room = Room.plate, Bands = { new Band(FilterKind.notch, 60) } });
        s.Devices["id"] = new DeviceProfile { Kind = OutputKind.headphones, CorrectionOn = true };
        var back = Settings.Parse(s.ToJson());
        Expect(back.AppVolumes["spotify"] == 0.5f && back.Presets[0].Room == Room.plate && back.Presets[0].Bands[0].Kind == FilterKind.notch
               && back.Bass == 4 && back.Style == "bassBooster" && back.Devices["id"].CorrectionOn
               && back.Devices["id"].Kind == OutputKind.headphones, "settings JSON round trip");
        var partial = Settings.Parse("{\"appVolumes\":{\"a\":0.3}}");
        Expect(partial.AppVolumes["a"] == 0.3f && partial.Enabled && !partial.AvoidClipping && !partial.KeepOnTop && partial.Style == "flat"
               && partial.Favorites.SequenceEqual(new[] { "superBass", "rnb", "dance2", "club", "rock", "rnb2", "vocalBooster" })
               && partial.Favorites.All(f => Genre.Find(f) != null), "missing settings fields fall back to defaults");
        // A settings.json written by the Mac app loads as is.
        var mac = Settings.Parse("{\"style\":\"custom:3F2504E0-4F89-11D3-9A0C-0305E82C3301\",\"presets\":[{\"id\":\"3F2504E0-4F89-11D3-9A0C-0305E82C3301\","
            + "\"name\":\"Mine\",\"preamp\":-2,\"room\":\"mediumHall\",\"roomMix\":20,\"plugins\":[{\"name\":\"x\",\"type\":1}],"
            + "\"bands\":[{\"id\":\"3F2504E0-4F89-11D3-9A0C-0305E82C3302\",\"kind\":\"lowShelf\",\"freq\":90,\"gain\":4,\"q\":1,\"on\":true}]}],"
            + "\"devices\":{\"uid\":{\"kind\":\"headphones\",\"correction\":[],\"correctionSource\":\"\",\"correctionOn\":false}}}");
        Expect(mac.Presets[0].Bands[0].Kind == FilterKind.lowShelf && mac.Presets[0].Room == Room.mediumHall
               && Controller.CustomId(mac.Presets[0]) == mac.Style, "reads the Mac app's settings.json");

        Expect(Genre.All.Length == 31 && Genre.All.All(g => g.Id != "" && g.Name != "" && (g.Gains != null
                   ? g.Filters == null && g.Gains.Length == Genre.Freqs.Length : g.Filters != null && g.Bands.Count == g.Filters.Length))
               && Genre.Find("flat")!.Gains!.All(v => v == 0) && Genre.Find("bassBooster")!.Gains![0] == 11 && Genre.GraphicQ == 2.87f,
               "presets.json: 31 presets, each with 10 gains or with filters that all parse");
        Expect(Genre.All.Count(g => g.Listed) == 13 && new Settings().Favorites.All(f => Genre.Find(f) is { Listed: true })
               && Genre.Find("trebleBooster") is { Hidden: true }, "hidden presets leave the grid but still resolve");
        Expect(AutoEqFile.Parse("Preamp: -6 dB\r\nFilter 1: ON HPQ Fc 30 Hz Q 0.7\nFilter 2: OFF PK Fc 100 Hz Gain 1 dB Q 1\nFilter 3: ON LS Fc 1e2 Hz Gain -1.5 dB\nFilter 4: ON PK Fc abc Hz Gain 1 dB Q 1")
               is { Count: 2 } two && two[0].Kind == FilterKind.highPass && two[0].Q == 0.7f && two[1].Kind == FilterKind.lowShelf
               && two[1].Freq == 100 && two[1].Gain == -1.5f && two[1].Q == 0.71f, "AutoEQ parser skips what it cannot use");
        var parsed = AutoEqFile.Parse(AutoEqFile.Known[0].Text);
        Expect(parsed.Count == 10 && parsed[0].Kind == FilterKind.lowShelf && parsed[1].Freq == 9465 && parsed[1].Q == 3.34f, "AutoEQ parse");

        var boosted = new List<Band> { new(FilterKind.lowShelf, 90, 9), new(FilterKind.peak, 3000, 4, 1) };
        float pre = Curve.AutoPreamp(boosted);
        double top = Enumerable.Range(0, 200).Max(i => Curve.ResponseDb(new Preset { Preamp = pre, Bands = boosted }, 20 * Math.Pow(1000, i / 199.0), 48000));
        Expect(pre < -8 && top <= 0.05, "avoid clipping keeps the peak at 0 dB");

        var steady = new AutoEq();
        for (int i = 0; i < 100; i++) steady.Update(-3, -12, 2);
        Expect(steady.Bass == 0 && steady.Treble == 0, "auto: a track like the usual leaves EQ alone");
        var boomy = steady.Clone();
        for (int i = 0; i < 5; i++) boomy.Update(3, -12, 2);
        Expect(boomy.Bass < 0 && boomy.Bass >= -5 && boomy.Treble == 0, "auto: bass-heavy track gets less bass, slowly");
        var fresh = new AutoEq();
        for (int i = 0; i < 29; i++) fresh.Update(i % 2 == 0 ? 6 : -6, -12, 2);
        Expect(fresh.Bass == 0 && Math.Abs(fresh.Reference![0]) < 0.5, "auto: no correction in the first minute; reference is the mean");
        for (int i = 0; i < 60; i++) boomy.Update(9, -12, 2);
        Expect(boomy.Bass >= -AutoEq.Limit - 0.001 && boomy.Bass < -4, "auto: correction capped at the limit");

        // A full-scale sine reads 0 dBFS on the graph, and a bass-heavy signal reads as bass-heavy.
        var an = new Analyzer();
        var full = Sine(1000, 48000, Analyzer.Size, 1);
        an.Write(full, full, full.Length);
        Expect(Math.Abs(an.Spectrum(200, 48000).Max()) < 1.5, "analyzer: full-scale 1 kHz sine reads ~0 dBFS");
        var mix = Sine(60, 48000, Analyzer.Size, 0.5f).Zip(Sine(1000, 48000, Analyzer.Size, 0.05f), (a, b) => a + b).ToArray();
        an.Write(mix, mix, mix.Length);
        Expect(an.Balance(48000) is { } bal && Math.Abs(bal.low - 20) < 1 && bal.high < -40, "analyzer: 60 Hz 20 dB over 1 kHz reads +20 dB low");
        an.Clear();
        Expect(an.Balance(48000) == null, "analyzer: silence is not judged");
        // The graph smooths over time, so read it the way the window does: many times a second.
        float Watch(int ms)
        {
            float top = -120;
            for (int t = 0; t < ms; t += 20) { top = an.Spectrum(200, 48000).Max(); Thread.Sleep(20); }
            return top;
        }
        float before = Watch(2500);
        an.WriteOwn(full, full, full.Length);
        float shown = Watch(160);
        Expect(before < -50 && Math.Abs(shown) < 1.5 && an.Balance(48000) == null, "analyzer: Bassment's own sounds show in the graph but are not judged");
        Expect(Watch(2500) < -50, "analyzer: a sound that stopped fades from the graph");

        {
            // Bass notes of the lo-fi sound, struck at every point of the wave: the level may never jump.
            float decay = MathF.Exp(-1 / (0.55f * 48000));
            (float jump, float loudest) Strike(float swell)
            {
                var voice = new Core.Bass();
                float last = 0, jump = 0, loudest = 0;
                for (int note = 0; note < 400; note++)
                {
                    Core.bm_bass_hit(ref voice, note % 2 == 0 ? 0.32f : 0.24f, (65 + note % 46) / 48000f);
                    for (int i = 0, len = 9000 + note * 37; i < len; i++)
                    {
                        float x = Core.bm_bass_next(ref voice, decay, swell);
                        jump = Math.Max(jump, Math.Abs(x - last));
                        loudest = Math.Max(loudest, Math.Abs(x));
                        last = x;
                    }
                }
                return (jump, loudest);
            }
            var (jump, loudest) = Strike(1 - MathF.Exp(-1 / (0.004f * 48000)));
            var (abrupt, _) = Strike(1); // no swell, as it used to be: this is the click
            Expect(jump < 0.01f && loudest > 0.25f && abrupt > 0.1f,
                   $"lo-fi: bass notes start without a click (largest step {jump:0.0000}; without the swell {abrupt:0.00})");
        }
        {
            // Changes while a low tone plays: the waveform may not jump. The bend (second difference) of a
            // smooth low tone is tiny, so a click stands out.
            const int n = 480;
            float[] a = new float[n], b = new float[n];
            Preset Of(Genre g) => new() { Preamp = g.Preamp, AdaptiveBass = g.AdaptiveBass, Bands = g.Id == "flat" ? new() : g.Gains != null ? Genre.GraphicBands(g.Gains) : g.Bands };
            // Plays 0.75 s, makes the changes 10 ms apart, plays on; returns how far the bend exceeds that of the calm parts.
            double Jump(Preset from, params Preset[] to)
            {
                var eq = new EqChain(48000);
                var room = new Reverb(48000);
                double x1 = 0, x2 = 0, calm = 0, moving = 0;
                eq.Set(from);
                room.Set(from.Room, from.RoomMix);
                for (int block = 0; block < 150; block++)
                {
                    if (block >= 75 && block - 75 < to.Length) { var p = to[block - 75]; eq.Set(p); room.Set(p.Room, p.RoomMix); }
                    for (int i = 0; i < n; i++) a[i] = b[i] = 0.2f * MathF.Sin(2 * MathF.PI * 55 * ((block * n + i + 137) % 48000) / 48000f);
                    eq.Process(a, b, n);
                    room.Process(a, b, n);
                    foreach (float x in a)
                    {
                        double bend = Math.Abs(x - 2 * x1 + x2);
                        x2 = x1; x1 = x;
                        if (block is >= 60 and < 75 or >= 135) calm = Math.Max(calm, bend);
                        else if (block is >= 75) moving = Math.Max(moving, bend);
                    }
                }
                return moving - calm;
            }
            var listed = Genre.All.Where(g => g.Listed).ToArray();
            var pairs = listed.SelectMany(f => listed.Where(t => t != f).Select(t => (jump: Jump(Of(f), Of(t)), name: $"{f.Name} to {t.Name}"))).ToArray();
            var loudestJump = pairs.MaxBy(x => x.jump);
            Expect(pairs.Length > 100 && loudestJump.jump < 0.001, $"changing the preset does not click ({pairs.Length} changes, largest jump {loudestJump.jump:0.00000}, {loudestJump.name})");
            double hasty = Jump(Of(listed[1]), listed.Select(Of).ToArray());
            Expect(hasty < 0.001, $"clicking through the presets quickly does not click ({hasty:0.00000})");
            double slide = Jump(new Preset { Bands = Genre.GraphicBands(new float[10]) }, Enumerable.Range(1, 24).Select(g => new Preset { Bands = Genre.GraphicBands(Enumerable.Repeat((float)g, 10).ToArray()) }).ToArray());
            Expect(slide < 0.001, $"dragging a slider does not click ({slide:0.00000})");
            var hall = new Preset { Room = Room.largeHall, RoomMix = 50 };
            double into = Jump(new Preset(), hall), outOf = Jump(hall, new Preset());
            Expect(into < 0.001 && outOf < 0.001, $"switching the room does not click ({into:0.00000}, {outOf:0.00000})");

            // The adaptive bass of Super Bass, with the checks of the Mac app's self-test.
            foreach (int rate in new[] { 44100, 48000 })
            {
                double Lift(float amplitude, float hz)
                {
                    var stage = new EqChain(rate);
                    float[] x = Enumerable.Range(0, rate).Select(i => amplitude * MathF.Sin(i * 2 * MathF.PI * hz / rate)).ToArray();
                    double Energy(float[] v) => v.Skip(rate / 2).Sum(q => (double)q * q);
                    stage.Set(new Preset { AdaptiveBass = true });
                    float[] c1 = (float[])x.Clone(), c2 = (float[])x.Clone();
                    stage.Process(c1, c2, rate);
                    double lift = Energy(c1) / Energy(x);
                    stage.Set(new Preset());
                    stage.Process(c1, c2, rate);
                    c1 = (float[])x.Clone(); c2 = (float[])x.Clone();
                    stage.Process(c1, c2, rate);
                    return c1.SequenceEqual(x) && c2.SequenceEqual(x) ? lift : -1;
                }
                double lean = Lift(0.02f, 74), loud = Lift(0.8f, 74);
                Expect(lean > 2 && loud > 1 && loud < 1.2 && Math.Abs(Lift(0.1f, 2000) - 1) < 0.02,
                       $"adaptive bass at {rate} Hz backs off on loud bass and leaves mids intact");
            }
            Expect(Genre.All.Where(g => g.AdaptiveBass).Select(g => g.Id).SequenceEqual(new[] { "superBass" }), "Super Bass has the adaptive bass");

            // After the fade the new preset is what plays, exactly.
            var faded = new EqChain(48000);
            var direct = new EqChain(48000);
            faded.Set(Of(listed[1]));
            direct.Set(Of(listed[2]));
            float gap = 0;
            for (int block = 0; block < 300; block++)
            {
                if (block == 20) faded.Set(Of(listed[2]));
                float[] c1 = new float[n], c2 = new float[n], d1 = new float[n], d2 = new float[n];
                for (int i = 0; i < n; i++) c1[i] = c2[i] = d1[i] = d2[i] = 0.1f * MathF.Sin(2 * MathF.PI * 55 * ((block * n + i) % 48000) / 48000f);
                faded.Process(c1, c2, n);
                direct.Process(d1, d2, n);
                if (block >= 250) for (int i = 0; i < n; i++) gap = Math.Max(gap, Math.Abs(c1[i] - d1[i]));
            }
            Expect(gap < 1e-5f, "after the fade the new preset plays in full");
        }
        Expect(NoiseGen.BreathPeriod(0) == 10 && Math.Abs(NoiseGen.BreathPeriod(600) - 11.65f) < 0.01f
               && NoiseGen.BreathPeriod(3600) == 13.3f, "breathing: 6/min, slowing to 4.5/min over 20 min");
        foreach (var sound in Enum.GetValues<SleepSound>())
        {
            bool music = sound is SleepSound.ambient432 or SleepSound.lofi; // ambient fades in for 9 s; music is partly shared by both ears
            var g = new NoiseGen(48000) { Sound = sound, Target = 1 };
            int n = 48000 * (music ? 30 : 5), from = music ? 48000 * 10 : 24000;
            float[] l = new float[n], r = new float[n];
            g.Render(l, r, n);
            double ll = 0, rr = 0, lr = 0;
            for (int i = from; i < n; i++) { ll += l[i] * l[i]; rr += r[i] * r[i]; lr += l[i] * r[i]; }
            double rms = Math.Sqrt(ll / (n - from)), corr = lr / Math.Sqrt(ll * rr);
            Expect(Math.Abs(l[0]) < 0.01 && l.All(v => float.IsFinite(v) && Math.Abs(v) <= 1)
                   && (music ? rms > 0.04 && rms < 0.14 : rms > 0.07 && rms < 0.16 && Math.Abs(corr) < 0.2),
                   $"sleep {sound}: fades in, level in range{(music ? "" : ", wide stereo")} (rms {rms:0.000})");
        }

        var rev = new Reverb(48000);
        rev.Set(Room.cathedral, 45);
        float[] click = new float[96000], click2 = new float[96000];
        click[0] = click2[0] = 1;
        rev.Process(click, click2, click.Length);
        Expect(click.All(float.IsFinite) && click.Skip(4800).Any(v => Math.Abs(v) > 1e-4) && click.Max(Math.Abs) <= 1,
               "room: an impulse rings on without blowing up");
        return ok;
    }
}

/// A test tone, and a measure of how loud one frequency is in a recording.
public sealed class Tone : IWaveProvider
{
    readonly double freq, rate;
    readonly int channels;
    long n;
    public volatile float Level;
    public WaveFormat WaveFormat { get; }

    public Tone(WaveFormat format, double freq, float level)
    {
        WaveFormat = format;
        (int r, channels) = Devices.FloatFormat(format, "tone");
        rate = r;
        this.freq = freq;
        Level = level;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        var dst = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, count));
        for (int i = 0; i < dst.Length / channels; i++, n++)
        {
            float v = Level * (float)Math.Sin(2 * Math.PI * freq * n / rate);
            for (int k = 0; k < channels; k++) dst[i * channels + k] = k < 2 ? v : 0;
        }
        return count;
    }

    /// Amplitude of `freq` in x. Read in 50 ms pieces and averaged, so the tiny pitch change the
    /// clock correction makes does not lower the reading.
    public static double Amplitude(float[] x, double freq, double rate)
    {
        int seg = (int)(rate * 0.05), count = x.Length / seg;
        double power = 0;
        for (int s = 0; s < count; s++)
        {
            double re = 0, im = 0;
            for (int i = 0; i < seg; i++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / seg); // Hann: other sounds leak less into the reading
                re += x[s * seg + i] * w * Math.Cos(2 * Math.PI * freq * i / rate);
                im += x[s * seg + i] * w * Math.Sin(2 * Math.PI * freq * i / rate);
            }
            double a = 4 * Math.Sqrt(re * re + im * im) / seg;
            power += a * a;
        }
        return Math.Sqrt(power / Math.Max(count, 1));
    }
}

/// Records one channel of a device's loopback with a time for every sample.
sealed class Recorder : IDisposable
{
    public readonly List<float> X = new();
    public double Start = double.MaxValue; // wall-clock time of sample 0
    public readonly double Rate;
    readonly EventLoopback capture;
    readonly System.Diagnostics.Stopwatch clock;
    readonly int ch;
    long frames;

    public Recorder(MMDevice device, System.Diagnostics.Stopwatch clock)
    {
        this.clock = clock;
        capture = new EventLoopback(device, true);
        (int rate, ch) = Devices.FloatFormat(capture.WaveFormat, "loopback");
        Rate = rate;
        capture.DataAvailable += (_, e) =>
        {
            double now = clock.Elapsed.TotalSeconds;
            var f = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
            lock (X)
            {
                for (int i = 0; i + ch <= f.Length; i += ch) X.Add(f[i]);
                frames += f.Length / ch;
                // A packet can only arrive late, never early: the earliest estimate is the true start.
                Start = Math.Min(Start, now - frames / Rate);
            }
        };
        capture.StartRecording();
    }

    public void Dispose() { try { capture.StopRecording(); } catch { } capture.Dispose(); }
}

/// Quiet white noise: its own echo is easy to find even while other sounds play.
sealed class Hiss : IWaveProvider
{
    readonly int channels;
    uint seed = 0x1234_5678;
    public WaveFormat WaveFormat { get; }
    public Hiss(WaveFormat format) { WaveFormat = format; (_, channels) = Devices.FloatFormat(format, "noise"); }

    public int Read(byte[] buffer, int offset, int count)
    {
        var dst = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, count));
        for (int i = 0; i < dst.Length / channels; i++)
        {
            seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
            float v = (int)seed * (0.02f / 2147483648f);
            for (int k = 0; k < channels; k++) dst[i * channels + k] = k < 2 ? v : 0;
        }
        return count;
    }
}

/// End to end on the real devices: plays a quiet 1 kHz tone into the pass-through device, records what
/// reaches the real output, and checks that a +6 dB EQ band makes it 6 dB louder there.
public static class LoopTest
{
    /// "--exclusive": the "Low delay" path. Takes the output for itself, plays a quiet tone and a sleep
    /// sound through it for a few seconds, and reports what the device granted. The delay itself cannot be
    /// measured here: Windows offers no loopback of a device that is in exclusive use.
    static int ExclusiveTest(MMDevice sink, MMDevice dev)
    {
        using var pipeline = new Pipeline(sink, dev, new Preset(), new Analyzer(), 24, exclusive: true);
        var volume = dev.AudioEndpointVolume;
        Console.WriteLine($"exclusive granted: {pipeline.Exclusive}; format {pipeline.WaveFormat.SampleRate} Hz, {pipeline.WaveFormat.BitsPerSample}-bit, {pipeline.WaveFormat.Channels} ch; device buffer {Pipeline.ExclusiveMs} ms");
        Console.WriteLine($"output has its own volume control: {Devices.HasHardwareVolume(volume)}");
        if (!pipeline.Exclusive) { Console.WriteLine("FAIL the output did not allow exclusive use"); return 1; }
        WaveFormat sinkFormat;
        using (var client = sink.AudioClient) sinkFormat = client.MixFormat;
        using var play = new WasapiOut(sink, AudioClientShareMode.Shared, true, 50);
        play.Init(new Tone(sinkFormat, 1000, 0.03f));
        play.Play();
        Thread.Sleep(4000); // Windows' meter does not see an exclusive stream: listen for the tone
        var q = pipeline.Bridge;
        Console.WriteLine($"tone: buffer {q.FillMs:0.0}/{q.TargetMs:0} ms, underruns {q.Underruns}, start slips {q.StartSlips}");
        using (var sleep = new Ambience(dev, pipeline, SleepSound.brown, 0.05f))
        {
            Console.WriteLine($"sleep sound mixed into the pipeline: {sleep.Hosted}");
            Thread.Sleep(1500);
        }
        bool other;
        try { using var second = new WasapiOut(dev, AudioClientShareMode.Shared, true, 50); WaveFormat mix; using (var c = dev.AudioClient) mix = c.MixFormat; second.Init(new Tone(mix, 1000, 0)); second.Play(); Thread.Sleep(300); other = second.PlaybackState == PlaybackState.Playing; }
        catch (Exception e) { other = false; Console.WriteLine($"a second stream on the output is refused, as expected: {e.Message.Split('\n')[0]}"); }
        play.Stop();
        bool ok = q.Underruns <= 1 && !other;
        Console.WriteLine(ok ? "ok   low delay path runs" : "FAIL");
        return ok ? 0 : 1;
    }

    /// "--sounds": the "Apply the equalizer to these sounds" setting. Plays pink noise from the built-in
    /// sounds while the equalizer turns everything down by 12 dB, and records the real output: the noise
    /// must come out 12 dB quieter with the setting on, and untouched with it off.
    static int SoundsTest(MMDevice sink, MMDevice dev)
    {
        using var pipeline = new Pipeline(sink, dev, new Preset { Preamp = -12 }, new Analyzer());
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double Level(bool throughEq)
        {
            using var sound = new Ambience(dev, pipeline, SleepSound.pink, 0.15f, null, throughEq);
            Thread.Sleep(1200); // the sound glides in
            using var rec = new Recorder(dev, clock);
            Thread.Sleep(2500);
            float[] x;
            lock (rec.X) x = rec.X.ToArray();
            double sum = 0;
            foreach (float v in x) sum += v * v;
            Console.WriteLine($"equalized: {throughEq,-5}  in the pipeline: {sound.Hosted,-5}  level {10 * Math.Log10(Math.Max(sum / Math.Max(x.Length, 1), 1e-12)):0.0} dB");
            return 10 * Math.Log10(Math.Max(sum / Math.Max(x.Length, 1), 1e-12));
        }
        double quiet;
        using (var rec = new Recorder(dev, clock))
        {
            Thread.Sleep(1500);
            float[] x;
            lock (rec.X) x = rec.X.ToArray();
            double sum = 0;
            foreach (float v in x) sum += v * v;
            quiet = 10 * Math.Log10(Math.Max(sum / Math.Max(x.Length, 1), 1e-12));
        }
        if (quiet > -55)
        {
            Console.WriteLine($"SKIP other sound is playing on the output ({quiet:0.0} dB) and would drown the test noise: pause it and run again");
            return 2;
        }
        double plain = Level(false);
        Thread.Sleep(500);
        double shaped = Level(true);
        bool ok = Math.Abs(shaped - plain + 12) < 1.5;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} the equalizer's -12 dB reaches the sound only with the setting on (difference {shaped - plain:0.0} dB)");
        return ok ? 0 : 1;
    }

    /// "--delay": how much later a sound reaches the real output than it reached the pass-through device.
    /// Plays quiet noise, records both devices against one clock, and finds the shift that lines them up.
    /// "--buffer <ms>" and "--out <ms>" try other buffer sizes.
    static int Delay(MMDevice sink, MMDevice dev, string[] args)
    {
        double Arg(string name, double fallback)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length && double.TryParse(args[i + 1], out double v) ? v : fallback;
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var pipeline = args.Contains("--buffer") || args.Contains("--out")
            ? new Pipeline(sink, dev, new Preset(), new Analyzer(), Arg("--buffer", Bridge.DefaultMs), (int)Arg("--out", 10))
            : new Pipeline(sink, dev, new Preset(), new Analyzer());
        WaveFormat sinkFormat;
        using (var client = sink.AudioClient) sinkFormat = client.MixFormat;
        using var play = new WasapiOut(sink, AudioClientShareMode.Shared, true, 50);
        play.Init(new Hiss(sinkFormat));
        using var a = new Recorder(sink, clock);
        using var b = new Recorder(dev, clock);
        if (a.Rate != b.Rate) { Console.WriteLine("FAIL the two devices run at different rates; delay not measured"); return 2; }
        play.Play();
        int seconds = (int)Arg("--seconds", 6);
        Thread.Sleep(seconds * 1000);
        play.Stop();
        float[] xa, xb;
        double startA, startB;
        lock (a.X) { xa = a.X.ToArray(); startA = a.Start; }
        lock (b.X) { xb = b.X.ToArray(); startB = b.Start; }
        double rate = a.Rate;
        int offset = (int)Math.Round((startA - startB) * rate); // same instant: xa[i] and xb[i + offset]
        var delays = new List<double>();
        for (double from = 1.5; from + 1 <= seconds - 0.5; from += 1) // one reading per second of noise
        {
            int i0 = (int)(from * rate), len = (int)rate;
            double best = 0;
            int bestLag = 0;
            for (int lag = -(int)(0.01 * rate); lag <= (int)(0.15 * rate); lag++)
            {
                int j0 = i0 + offset + lag;
                if (j0 < 0 || j0 + len > xb.Length || i0 + len > xa.Length) continue;
                double sum = 0;
                for (int i = 0; i < len; i += 5) sum += xa[i0 + i] * xb[j0 + i];
                if (Math.Abs(sum) > best) { best = Math.Abs(sum); bestLag = lag; }
            }
            delays.Add(bestLag * 1000.0 / rate);
        }
        if (delays.Count == 0) { Console.WriteLine("FAIL nothing recorded"); return 1; }
        delays.Sort();
        var q = pipeline.Bridge;
        Console.WriteLine($"added delay: {delays[delays.Count / 2]:0.0} ms  (readings {string.Join(" ", delays.Select(d => d.ToString("0.0")))})");
        Console.WriteLine($"buffer {q.FillMs:0.0}/{q.TargetMs:0} ms, underruns {q.Underruns}, start slips {q.StartSlips}");
        return 0;
    }

    public static int Run()
    {
        var en = new MMDeviceEnumerator();
        var s = Settings.Load();
        // "--sink <part of a name>" tries another pass-through device.
        var args = Environment.GetCommandLineArgs();
        int named = Array.IndexOf(args, "--sink");
        var sink = named >= 0 && named + 1 < args.Length
            ? Devices.Outputs(en).FirstOrDefault(d => Devices.Name(d).Contains(args[named + 1], StringComparison.OrdinalIgnoreCase))
            : Devices.FindSink(en, s.Sink);
        var def = Devices.Default(en);
        var dev = def != null && def.ID != sink?.ID ? def : Devices.Find(en, s.Output);
        Console.WriteLine($"pass-through: {(sink != null ? Devices.Name(sink) : "none")}");
        Console.WriteLine($"output:       {(dev != null ? Devices.Name(dev) : "none")}");
        if (sink == null || dev == null || sink.ID == dev.ID) { Console.WriteLine("FAIL need a pass-through device and a different output"); return 2; }

        if (args.Contains("--exclusive")) return ExclusiveTest(sink, dev);
        if (args.Contains("--sounds")) return SoundsTest(sink, dev);
        if (args.Contains("--delay")) return Delay(sink, dev, args);
        var recorded = new List<float>();
        using var pipeline = new Pipeline(sink, dev, new Preset(), new Analyzer());
        using var record = new WasapiLoopbackCapture(dev);
        int ch = record.WaveFormat.Channels;
        double rate = record.WaveFormat.SampleRate;
        Devices.FloatFormat(record.WaveFormat, "loopback");
        record.DataAvailable += (_, e) =>
        {
            var f = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
            lock (recorded) for (int i = 0; i + ch <= f.Length; i += ch) recorded.Add(f[i]);
        };
        WaveFormat sinkFormat;
        using (var client = sink.AudioClient) sinkFormat = client.MixFormat;
        using var play = new WasapiOut(sink, AudioClientShareMode.Shared, true, 50);
        // "--soak <seconds>": a long, very quiet run that only watches the buffer for dropouts.
        int soakArg = Array.IndexOf(args, "--soak");
        int soak = soakArg >= 0 && soakArg + 1 < args.Length && int.TryParse(args[soakArg + 1], out int secs) ? secs : 0;
        play.Init(new Tone(sinkFormat, 1000, soak > 0 ? 0.001f : 0.03f));
        if (soak > 0)
        {
            play.Play();
            int early = 0; // dropouts while the buffer was still finding its length
            for (int t = 0; t < soak; t += 5)
            {
                Thread.Sleep(5000);
                var q = pipeline.Bridge;
                if (t + 5 <= soak / 3) early = q.Underruns;
                Console.WriteLine($"{t + 5,4} s  buffer {q.FillMs:0.0}/{q.TargetMs:0} ms, clock correction {q.Adjust * 1e6:0} ppm, underruns {q.Underruns}");
            }
            play.Stop();
            int late = pipeline.Bridge.Underruns - early;
            Console.WriteLine(late > 0 ? "FAIL dropouts" : early > 0 ? $"ok   no dropouts once the buffer had grown to {pipeline.Bridge.TargetMs:0} ms" : "ok   no dropouts");
            return late == 0 ? 0 : 1;
        }

        var volume = sink.AudioEndpointVolume;
        float before = volume.MasterVolumeLevelScalar;
        bool muted = volume.Mute;
        float other = before > 0.5f ? 0.2f : 1f;
        float beforeDb = volume.MasterVolumeLevel, otherDb = beforeDb;
        try
        {
            record.StartRecording();
            play.Play();
            Thread.Sleep(2000);
            pipeline.Apply(new Preset { Bands = { new Band(FilterKind.peak, 1000, 6, 1) } });
            Thread.Sleep(2000);
            volume.MasterVolumeLevelScalar = other; // does the pass-through device's own volume reach the capture?
            otherDb = volume.MasterVolumeLevel;
            Thread.Sleep(1500);
        }
        finally
        {
            volume.MasterVolumeLevelScalar = before;
            volume.Mute = muted;
            play.Stop();
            record.StopRecording();
        }
        Thread.Sleep(200);

        float[] all;
        lock (recorded) all = recorded.ToArray();
        double Db(double from, double to)
        {
            int a = (int)(from * rate), b = Math.Min((int)(to * rate), all.Length);
            return b - a < rate / 4 ? double.NaN : 20 * Math.Log10(Math.Max(Tone.Amplitude(all[a..b], 1000, rate), 1e-9));
        }
        double flat = Db(1.0, 1.8), boosted = Db(3.0, 3.8), turned = Db(4.6, 5.3);
        var b = pipeline.Bridge;
        Console.WriteLine($"recorded {all.Length / rate:0.0} s at the output");
        Console.WriteLine($"1 kHz flat:      {flat:0.0} dBFS (sent -30.5)");
        Console.WriteLine($"1 kHz +6 dB EQ:  {boosted:0.0} dBFS  (change {boosted - flat:+0.00;-0.00} dB)");
        Console.WriteLine($"pass-through volume {before:0.00} → {other:0.00}: change {turned - boosted:+0.00;-0.00} dB"
                          + $" (device reports {otherDb - beforeDb:+0.00;-0.00} dB, hardware volume: {Devices.HasHardwareVolume(volume)})");
        Console.WriteLine($"buffer {b.FillMs:0.0}/{b.TargetMs:0} ms, clock correction {b.Adjust * 1e6:0} ppm, underruns {b.Underruns}");
        bool ok = flat > -45 && Math.Abs(boosted - flat - 6) < 0.5;
        Console.WriteLine(ok ? "ok   audio passes through and the EQ is applied" : "FAIL");
        return ok ? 0 : 1;
    }
}
