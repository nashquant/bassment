using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Bassment;

/// The main window, built in code: one column of sections, like the Mac app.
public sealed class MainWindow : Window
{
    readonly Controller c;
    bool updating;
    public bool Quitting;

    // Colors are named, not held: a named color follows the theme when it changes.
    const string Orange = "Peach", Dim = "Subtext";

    static T Tint<T>(T element, string color) where T : FrameworkElement
    {
        element.SetResourceReference(element is Control ? Control.ForegroundProperty : TextBlock.ForegroundProperty, color);
        return element;
    }
    static readonly int[] TimerMinutes = { 0, 5, 10, 15, 30, 60, 90, 120, 180, 300, 480 };

    readonly CheckBox enabled = new() { Content = "On", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock status = Text("", 11);
    readonly TextBlock outName = Text("", 13, true), outInfo = Text("", 11, false, Dim);
    readonly ComboBox kind = new() { Width = 110, VerticalAlignment = VerticalAlignment.Center };
    readonly Slider volume = new() { Minimum = 0, Maximum = 1 };
    readonly TextBlock volumeText = Text("", 12);
    readonly UniformGrid presets = new() { Columns = 4 };
    readonly Slider bass = Db(), mid = Db(), treble = Db();
    readonly TextBlock bassText = Text(""), midText = Text(""), trebleText = Text("");
    readonly CheckBox avoid = new() { Content = "Avoid clipping (lowers volume by the largest boost)", Margin = new Thickness(0, 6, 0, 0) };
    readonly CheckBox auto = new() { Content = "Auto", Margin = new Thickness(0, 6, 0, 0), ToolTip = "Adjusts bass and treble per track toward the balance you usually listen to" };
    readonly TextBlock autoText = Text("", 11, false, Dim);
    readonly EqGraph graph;
    readonly ComboBox sleepSound = new() { Width = 170 }, sleepTimer = new() { Width = 110, Margin = new Thickness(8, 0, 0, 0) };
    readonly Button sleepPlay = new() { Width = 70, Margin = new Thickness(8, 0, 0, 0) };
    readonly Slider sleepLevel = new() { Minimum = 0, Maximum = 1, Width = 200 };
    readonly TextBlock sleepText = Text("", 11, false, Dim);
    readonly StackPanel sleepPlaying = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
    readonly CheckBox correctionOn = new() { VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel editor = new(), apps = new();
    readonly ComboBox sinkBox = new() { Width = 330 }, outputBox = new() { Width = 330 }, themeBox = new() { Width = 170 };
    readonly CheckBox autostart = new() { Content = "Start with Windows (in the tray)", Margin = new Thickness(0, 8, 0, 0) };
    readonly CheckBox soundsEq = new() { Content = "Apply the equalizer to these sounds", Margin = new Thickness(0, 8, 0, 0) };
    readonly CheckBox keepOnTop = new() { Content = "Keep this window on top", Margin = new Thickness(0, 8, 0, 0) };
    readonly CheckBox lowDelay = new() { Content = "Low delay", Margin = new Thickness(0, 8, 0, 0) };
    readonly TextBlock lowDelayNote = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(24, 2, 0, 0) };
    readonly Expander setup;
    string presetKey = "", editorKey = "", appsKey = "";
    bool autostartOn = Autostart.IsOn;
    readonly List<Action> editorRefresh = new(), appsRefresh = new();

    public MainWindow(Controller controller)
    {
        c = controller;
        Title = "Bassment";
        Width = 600;
        Height = 820;
        MinWidth = 480;
        MinHeight = 400;
        SetResourceReference(BackgroundProperty, "Base");
        SetResourceReference(ForegroundProperty, "Text");
        SourceInitialized += (_, _) => Theme.TitleBar(this);
        Theme.Changed += () => Theme.TitleBar(this);
        graph = new EqGraph(c) { Height = 200, Margin = new Thickness(0, 14, 0, 0) };

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(Dock(enabled, status));
        root.Children.Add(Dock(new StackPanel { Children = { outName, outInfo } }, kind, 10));
        root.Children.Add(Row(Text("Volume"), volume, volumeText, 10));

        root.Children.Add(Heading("Preset"));
        root.Children.Add(presets);
        root.Children.Add(Heading("Bass · Mid · Treble"));
        root.Children.Add(Row(Text("Bass"), bass, bassText));
        root.Children.Add(Row(Text("Mid"), mid, midText));
        root.Children.Add(Row(Text("Treble"), treble, trebleText));
        root.Children.Add(avoid);
        root.Children.Add(auto);
        root.Children.Add(autoText);
        root.Children.Add(graph);

        root.Children.Add(Heading("Sounds"));
        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { sleepSound, sleepTimer, sleepPlay } });
        sleepPlaying.Children.Add(Text("Level  "));
        sleepPlaying.Children.Add(sleepLevel);
        root.Children.Add(sleepPlaying);
        root.Children.Add(sleepText);
        root.Children.Add(soundsEq);

        root.Children.Add(Tint(new TextBlock
        {
            Text = "Preset and sliders apply to every output. Each device gets its own correction automatically. Right-click a preset to add it to the tray menu favorites.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 12, 0, 6),
        }, Dim));

        var import = new Button { Content = "Import AutoEQ…", Padding = new Thickness(8, 2, 8, 2) };
        import.Click += (_, _) => ImportCorrection();
        root.Children.Add(Section("Device correction", Dock(correctionOn, import)));
        root.Children.Add(Section("Edit preset", editor));
        root.Children.Add(Section("App volume", apps));
        setup = Section("Windows setup", SetupPanel());
        root.Children.Add(setup);

        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Fill();
        Wire();

        c.Changed += Refresh;
        Refresh();
        if (c.SinkName == "") setup.IsExpanded = true; // nothing works until a pass-through device is chosen

        // Redraw the graph with the display, only while the window can be seen: a hidden graph costs CPU for nothing.
        void Frame(object? sender, EventArgs e) { if (WindowState != WindowState.Minimized) graph.InvalidateVisual(); }
        IsVisibleChanged += (_, _) =>
        {
            c.WindowOpen = IsVisible;
            CompositionTarget.Rendering -= Frame;
            if (IsVisible) CompositionTarget.Rendering += Frame;
        };
    }

    // MARK: Small builders

    static TextBlock Text(string s, double size = 12, bool bold = false, string? color = null)
    {
        var t = new TextBlock { Text = s, FontSize = size, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (bold) t.FontWeight = FontWeights.SemiBold;
        if (color != null) Tint(t, color);
        return t;
    }

    static TextBlock Heading(string s) => new() { Text = s, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 6) };

    static Slider Db() => new() { Minimum = -24, Maximum = 24, TickFrequency = 0.5, IsSnapToTickEnabled = true };

    static Expander Section(string title, UIElement body)
    {
        var holder = new Border { Child = body, Margin = new Thickness(4, 6, 0, 6) };
        return new Expander { Header = title, Content = holder, Margin = new Thickness(0, 4, 0, 0) };
    }

    /// Left element fills, right element hugs the edge.
    static DockPanel Dock(UIElement left, UIElement right, double top = 0)
    {
        var d = new DockPanel { Margin = new Thickness(0, top, 0, 0) };
        DockPanel.SetDock(right, System.Windows.Controls.Dock.Right);
        d.Children.Add(right);
        d.Children.Add(left);
        return d;
    }

    /// Label (60) · stretching control · value (70).
    static Grid Row(FrameworkElement label, FrameworkElement control, FrameworkElement value, double top = 2)
    {
        var g = new Grid { Margin = new Thickness(0, top, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        value.HorizontalAlignment = HorizontalAlignment.Right;
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        Grid.SetColumn(value, 2);
        g.Children.Add(label);
        g.Children.Add(control);
        g.Children.Add(value);
        return g;
    }

    UIElement SetupPanel()
    {
        var p = new StackPanel();
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10), Children = { Fixed("Theme", 90), themeBox } });
        p.Children.Add(Tint(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 0, 0, 8),
            Text = "Windows cannot change the sound of other apps directly. While Bassment is on, it makes a silent pass-through "
                 + "device the Windows default, listens to it, and plays the result on your real output. Pick a pass-through device "
                 + "that makes no sound of its own: a virtual one (Steam Streaming Speakers, VB-CABLE) or an output with nothing plugged in.",
        }, Dim));
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { Fixed("Pass-through", 90), sinkBox } });
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0), Children = { Fixed("Play on", 90), outputBox } });
        p.Children.Add(lowDelay);
        p.Children.Add(Tint(lowDelayNote, Dim));
        p.Children.Add(keepOnTop);
        p.Children.Add(autostart);
        return p;
    }

    static TextBlock Fixed(string s, double width)
    {
        var t = Text(s);
        t.Width = width;
        return t;
    }

    // MARK: Static content and events

    void Fill()
    {
        foreach (var k in Enum.GetValues<OutputKind>()) kind.Items.Add(new ComboBoxItem { Content = k.Label(), Tag = k });
        foreach (var s in Enum.GetValues<SleepSound>()) sleepSound.Items.Add(new ComboBoxItem { Content = s.Label(), Tag = s.ToString() });
        foreach (var (id, label) in Theme.Modes) themeBox.Items.Add(new ComboBoxItem { Content = label, Tag = id });
        foreach (int m in TimerMinutes)
            sleepTimer.Items.Add(new ComboBoxItem { Content = m == 0 ? "No timer" : m % 60 == 0 ? $"{m / 60} h" : $"{m} min", Tag = m });
    }

    void Wire()
    {
        enabled.Click += (_, _) => { c.Change(s => s.Enabled = enabled.IsChecked == true); c.Rebuild(); };
        kind.SelectionChanged += (_, _) => { if (!updating && kind.SelectedItem is ComboBoxItem i) c.Change(_ => c.Device.Kind = (OutputKind)i.Tag); };
        volume.ValueChanged += (_, e) => { if (!updating) { c.SetVolume((float)e.NewValue); volumeText.Text = $"{Math.Round(e.NewValue * 100)}%"; } };
        bass.ValueChanged += (_, e) => { if (!updating) c.Change(s => s.Bass = (float)e.NewValue); };
        mid.ValueChanged += (_, e) => { if (!updating) c.Change(s => s.Mid = (float)e.NewValue); };
        treble.ValueChanged += (_, e) => { if (!updating) c.Change(s => s.Treble = (float)e.NewValue); };
        avoid.Click += (_, _) => c.Change(s => s.AvoidClipping = avoid.IsChecked == true);
        auto.Click += (_, _) => { c.Change(s => s.Auto = auto.IsChecked == true); c.AutoToggled(); };
        sleepSound.SelectionChanged += (_, _) => { if (!updating && sleepSound.SelectedItem is ComboBoxItem i) c.Change(s => s.SleepSound = (string)i.Tag); };
        sleepTimer.SelectionChanged += (_, _) =>
        {
            if (updating || sleepTimer.SelectedItem is not ComboBoxItem i) return;
            c.Change(s => s.SleepMinutes = (int)i.Tag);
            c.RestartSleepTimer();
        };
        sleepPlay.Click += (_, _) => c.ToggleSleep();
        sleepLevel.ValueChanged += (_, e) => { if (!updating) c.Change(s => s.SleepLevel = (float)e.NewValue); };
        correctionOn.Click += (_, _) => c.Change(_ => c.Device.CorrectionOn = correctionOn.IsChecked == true);
        sinkBox.SelectionChanged += (_, _) => { if (!updating && sinkBox.SelectedItem is ComboBoxItem i) c.ChooseSink((string)i.Tag); };
        outputBox.SelectionChanged += (_, _) => { if (!updating && outputBox.SelectedItem is ComboBoxItem i) c.ChooseOutput((string)i.Tag); };
        themeBox.SelectionChanged += (_, _) =>
        {
            if (updating || themeBox.SelectedItem is not ComboBoxItem i) return;
            c.Change(s => s.Theme = (string)i.Tag);
            Theme.Set(c.S.Theme);
        };
        soundsEq.Click += (_, _) => c.SetSoundsThroughEq(soundsEq.IsChecked == true);
        lowDelay.Click += (_, _) => c.SetLowDelay(lowDelay.IsChecked == true);
        void OnTop(object o, RoutedEventArgs e) { if (!updating) c.Change(s => s.KeepOnTop = keepOnTop.IsChecked == true); }
        keepOnTop.Checked += OnTop; // not Click: screen readers switch a checkbox without one
        keepOnTop.Unchecked += OnTop;
        autostart.Click += (_, _) => { Autostart.Set(autostart.IsChecked == true); autostartOn = Autostart.IsOn; };
    }

    void ImportCorrection()
    {
        var dlg = new OpenFileDialog { Title = "Choose an AutoEQ ParametricEQ.txt file", Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*" };
        if (dlg.ShowDialog(this) == true) c.ImportCorrection(dlg.FileName);
    }

    public void ShowFront()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!Quitting) // closing the window leaves Bassment running in the tray
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    // MARK: Refresh (controller → controls)

    static void Select(ComboBox box, Func<object, bool> match)
    {
        if (box.IsDropDownOpen) return;
        foreach (ComboBoxItem i in box.Items)
            if (match(i.Tag)) { box.SelectedItem = i; return; }
        box.SelectedItem = null;
    }

    static void FillDevices(ComboBox box, List<(string id, string name)> items, string selected)
    {
        if (box.IsDropDownOpen) return;
        string key = string.Join("|", items.Select(i => i.id));
        if ((string?)box.Tag != key)
        {
            box.Tag = key;
            box.Items.Clear();
            foreach (var (id, name) in items) box.Items.Add(new ComboBoxItem { Content = name, Tag = id });
        }
        Select(box, t => (string)t == selected);
    }

    void Refresh()
    {
        updating = true;
        try
        {
            var s = c.S;
            var d = c.Device;
            enabled.IsChecked = s.Enabled;
            status.Text = c.Status;
            Tint(status, c.Status == "Active" ? Dim : Orange);
            Select(themeBox, t => (string)t == s.Theme);
            outName.Text = c.OutputName;
            outInfo.Text = c.Optimization;
            Select(kind, t => (OutputKind)t == d.Kind);
            volume.IsEnabled = c.Volume != null;
            if (!volume.IsMouseCaptureWithin) volume.Value = c.Volume ?? 0;
            volumeText.Text = c.Volume is { } v ? $"{Math.Round(v * 100)}%" : "—";

            RefreshPresets();
            bass.IsEnabled = mid.IsEnabled = treble.IsEnabled = auto.IsEnabled = !c.Flat;
            bass.Value = s.Bass; mid.Value = s.Mid; treble.Value = s.Treble;
            bassText.Text = $"{s.Bass:+0.0;-0.0} dB"; midText.Text = $"{s.Mid:+0.0;-0.0} dB"; trebleText.Text = $"{s.Treble:+0.0;-0.0} dB";
            avoid.IsChecked = s.AvoidClipping;
            auto.IsChecked = s.Auto;
            autoText.Text = c.Flat ? "Flat plays without EQ. Pick another preset to adjust the sound." : s.Auto ? $"Bass {c.Auto.Bass:+0.0;-0.0} dB · Treble {c.Auto.Treble:+0.0;-0.0} dB" : "Balances each track automatically";

            Select(sleepSound, t => (string)t == s.SleepSound);
            Select(sleepTimer, t => (int)t == s.SleepMinutes);
            sleepPlay.Content = c.Sleeping ? "■ Stop" : "▶ Play";
            sleepPlaying.Visibility = sleepText.Visibility = c.Sleeping ? Visibility.Visible : Visibility.Collapsed;
            sleepLevel.Value = s.SleepLevel;
            sleepText.Text = c.SleepEnd is { } end ? $"Fades out and stops at {end:t}" : "Plays until you stop it";

            correctionOn.IsEnabled = d.Correction.Count > 0;
            correctionOn.IsChecked = d.CorrectionOn && d.Correction.Count > 0;
            correctionOn.Content = d.Correction.Count == 0 ? "No correction for this device" : $"Headphone correction: {d.CorrectionSource}";

            RefreshEditor();
            RefreshApps();

            var sinks = c.SinkChoices();
            sinks.Insert(0, ("", c.S.Sink == "" && c.SinkName != "" ? $"Automatic ({c.SinkName})" : "Automatic"));
            FillDevices(sinkBox, sinks, s.Sink);
            FillDevices(outputBox, c.OutputChoices(), c.OutputId);
            autostart.IsChecked = autostartOn;
            keepOnTop.IsChecked = Topmost = s.KeepOnTop;
            lowDelay.IsChecked = s.LowDelay;
            soundsEq.IsChecked = s.SoundsThroughEq;
            lowDelayNote.Text = s.LowDelay && c.Pipeline != null && !c.LowDelayActive
                ? $"{c.OutputName} did not allow it, so it plays the normal way. Check \"Allow applications to take exclusive control of this device\" in its Windows sound properties."
                : "Sound arrives sooner: Bassment takes the output for itself and skips the Windows mixer. Apps set to play to that device by name (instead of the Windows default) go silent while the EQ is on.";
        }
        finally { updating = false; }
    }

    void RefreshPresets()
    {
        var items = Genre.All.Where(g => g.Listed).Select(g => (id: g.Id, name: g.Name))
            .Concat(c.S.Presets.Select(p => (id: Controller.CustomId(p), name: p.Name))).ToList();
        string key = string.Join("|", items.Select(i => i.id + i.name + c.S.Favorites.Contains(i.id)));
        if (key != presetKey)
        {
            presetKey = key;
            presets.Children.Clear();
            foreach (var (id, name) in items)
            {
                bool fav = c.S.Favorites.Contains(id);
                var b = new ToggleButton
                {
                    Content = Text((fav ? "★ " : "") + name), Tag = id, Margin = new Thickness(2), Padding = new Thickness(4, 4, 4, 4),
                    ContextMenu = new ContextMenu(),
                };
                var item = new MenuItem { Header = fav ? "Remove from Favorites" : "Add to Favorites" };
                item.Click += (_, _) => c.ToggleFavorite(id);
                b.ContextMenu.Items.Add(item);
                b.Click += (_, _) => { c.SelectStyle(id); b.IsChecked = true; };
                presets.Children.Add(b);
            }
        }
        foreach (ToggleButton b in presets.Children) b.IsChecked = (string)b.Tag == c.S.Style;
    }

    // MARK: Preset editor

    void RefreshEditor()
    {
        var custom = c.Custom;
        string key = custom == null ? "builtin:" + c.S.Style
            : c.S.Style + string.Join(",", custom.Bands.Select(b => $"{b.Id}{b.Kind}"));
        if (key != editorKey)
        {
            editorKey = key;
            BuildEditor(custom);
        }
        foreach (var r in editorRefresh) r();
    }

    void BuildEditor(Preset? custom)
    {
        editor.Children.Clear();
        editorRefresh.Clear();
        if (custom == null)
        {
            var copy = new Button { Content = "Make editable copy", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 0, 0) };
            copy.Click += (_, _) => c.Customize();
            var label = Text("", 12, false, Dim);
            editorRefresh.Add(() => label.Text = $"{c.StyleName} is built in.");
            editor.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { label, copy } });
            return;
        }

        var name = new TextBox { Width = 200, Text = custom.Name };
        Commit(name, () => c.Change(_ => custom.Name = name.Text));
        var dup = new Button { Content = "Duplicate", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 0, 0) };
        dup.Click += (_, _) => c.Customize();
        var del = new Button { Content = "Delete", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 0, 0) };
        del.Click += (_, _) => c.DeleteCustom();
        editor.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { name, dup, del } });
        editor.Children.Add(Tint(new TextBlock { Text = "Drag the points on the graph, or edit the bands:", FontSize = 11, Margin = new Thickness(0, 6, 0, 4) }, Dim));

        foreach (var band in custom.Bands) editor.Children.Add(BandRow(band));

        var add = new Button { Content = "+ Add band", Padding = new Thickness(8, 2, 8, 2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 8) };
        add.Click += (_, _) => c.AddBand();
        editor.Children.Add(add);

        var room = new ComboBox { Width = 150 };
        foreach (var r in Enum.GetValues<Room>()) room.Items.Add(new ComboBoxItem { Content = r.Label(), Tag = r });
        room.SelectionChanged += (_, _) => { if (!updating && room.SelectedItem is ComboBoxItem i) c.Change(_ => custom.Room = (Room)i.Tag); };
        var mix = new Slider { Minimum = 0, Maximum = 100 };
        mix.ValueChanged += (_, e) => { if (!updating) c.Change(_ => custom.RoomMix = (float)e.NewValue); };
        var mixText = Text("");
        var row = Row(Text("Room"), new DockPanel { Children = { room, mix } }, mixText);
        mix.Margin = new Thickness(8, 0, 0, 0);
        mix.VerticalAlignment = VerticalAlignment.Center;
        editor.Children.Add(row);
        editorRefresh.Add(() =>
        {
            Select(room, t => (Room)t == custom.Room);
            mix.Value = custom.RoomMix;
            mix.IsEnabled = custom.Room != Room.off;
            mixText.Text = $"{(int)custom.RoomMix}%";
        });
    }

    UIElement BandRow(Band band)
    {
        var on = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
        on.Click += (_, _) => c.Change(_ => band.On = on.IsChecked == true);
        var kindBox = new ComboBox { Width = 96, Margin = new Thickness(6, 0, 0, 0) };
        foreach (var k in Enum.GetValues<FilterKind>()) kindBox.Items.Add(new ComboBoxItem { Content = k.Label(), Tag = k });
        kindBox.SelectionChanged += (_, _) => { if (!updating && kindBox.SelectedItem is ComboBoxItem i) c.Change(_ => band.Kind = (FilterKind)i.Tag); };
        var freq = new TextBox { Width = 58, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Frequency (Hz)" };
        Commit(freq, () => { if (Number(freq.Text) is { } f) c.Change(_ => band.Freq = Math.Clamp(f, 10, 22000)); });
        var gain = new Slider { Minimum = -18, Maximum = 18, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        gain.ValueChanged += (_, e) => { if (!updating) c.Change(_ => band.Gain = (float)Math.Round(e.NewValue, 1)); };
        var gainText = Text("");
        gainText.Width = 38;
        gainText.TextAlignment = TextAlignment.Right;
        var q = new TextBox { Width = 50, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Q" };
        Commit(q, () => { if (Number(q.Text) is { } v) c.Change(_ => band.Q = Math.Clamp(v, 0.1f, 30)); });
        var remove = new Button { Content = "–", Width = 22, Padding = new Thickness(0), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Remove band" };
        remove.Click += (_, _) => c.RemoveBand(band.Id);

        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        foreach (var left in new UIElement[] { on, kindBox, freq })
        {
            DockPanel.SetDock(left, System.Windows.Controls.Dock.Left);
            row.Children.Add(left);
        }
        foreach (var right in new UIElement[] { remove, q, gainText })
        {
            DockPanel.SetDock(right, System.Windows.Controls.Dock.Right);
            row.Children.Add(right);
        }
        row.Children.Add(gain);

        editorRefresh.Add(() =>
        {
            on.IsChecked = band.On;
            Select(kindBox, t => (FilterKind)t == band.Kind);
            if (!freq.IsKeyboardFocused) freq.Text = band.Freq.ToString("0", CultureInfo.InvariantCulture);
            if (!q.IsKeyboardFocused) q.Text = band.Q.ToString("0.00", CultureInfo.InvariantCulture);
            gain.Value = band.Gain;
            gain.Visibility = gainText.Visibility = band.Kind.HasGain() ? Visibility.Visible : Visibility.Hidden;
            gainText.Text = band.Gain.ToString("+0.0;-0.0", CultureInfo.InvariantCulture);
            q.Visibility = band.Kind.HasQ() ? Visibility.Visible : Visibility.Hidden;
        });
        return row;
    }

    static float? Number(string s) =>
        float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v) ? v : null;

    /// Text boxes apply on Enter or when focus leaves.
    static void Commit(TextBox box, Action apply)
    {
        box.LostKeyboardFocus += (_, _) => apply();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { apply(); Keyboard.ClearFocus(); } };
    }

    // MARK: App volume

    void RefreshApps()
    {
        string key = string.Join("|", c.Apps) + (c.Pipeline != null);
        if (key != appsKey)
        {
            appsKey = key;
            apps.Children.Clear();
            appsRefresh.Clear();
            if (c.Apps.Count == 0)
                apps.Children.Add(Text(c.Pipeline != null ? "No app is playing right now." : "Available while the EQ is on.", 11, false, Dim));
            foreach (var name in c.Apps)
            {
                var slider = new Slider { Minimum = 0, Maximum = 1, Margin = new Thickness(0, 0, 6, 0) };
                slider.ValueChanged += (_, e) => { if (!updating) c.SetAppVolume(name, (float)e.NewValue); };
                var value = Text("");
                var reset = new Button { Content = "↺", Width = 24, Padding = new Thickness(0), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Back to normal volume" };
                reset.Click += (_, _) => c.ResetAppVolume(name);
                var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { value, reset } };
                value.Width = 36;
                value.TextAlignment = TextAlignment.Right;
                var label = Text(name);
                var row = Row(label, slider, right);
                row.ColumnDefinitions[0].Width = new GridLength(150);
                apps.Children.Add(row);
                appsRefresh.Add(() =>
                {
                    float v = c.AppVolume(name);
                    slider.Value = v;
                    value.Text = $"{(int)Math.Round(v * 100)}%";
                    reset.IsEnabled = c.S.AppVolumes.ContainsKey(name);
                });
            }
        }
        foreach (var r in appsRefresh) r();
    }
}

/// Spectrum of the source, the final EQ curve, and draggable points for a custom preset's bands.
public sealed class EqGraph : FrameworkElement
{
    const double Range = 18;
    readonly Controller c;
    Guid? dragId;

    Brush Back = null!, SpectrumFill = null!, PointOn = null!, PointOff = null!, Label = null!, PointText = null!;
    Pen GridPen = null!, SpectrumPen = null!, CurvePen = null!;
    static readonly Typeface Face = new("Segoe UI");

    /// The graph is drawn by hand, so it takes its colors from the theme itself.
    void LoadColors()
    {
        var p = Theme.P;
        Back = Theme.Solid(p.Mantle);
        PointOn = Theme.Solid(p.Peach);
        PointOff = Label = Theme.Solid(p.Overlay);
        PointText = Theme.Solid(p.Crust);
        GridPen = Theme.Line(p.Surface1, 0.5, 0x90);
        SpectrumPen = Theme.Line(p.Teal, 1.2, 0xC0);
        CurvePen = Theme.Line(p.Peach, 2);
        // Teal that thins out toward the bottom, so the loud part of the spectrum reads first.
        var fill = new LinearGradientBrush(Color.FromArgb(0x70, p.Teal.R, p.Teal.G, p.Teal.B), Color.FromArgb(0x12, p.Teal.R, p.Teal.G, p.Teal.B), 90);
        fill.Freeze();
        SpectrumFill = fill;
        InvalidateVisual();
    }

    public EqGraph(Controller controller)
    {
        c = controller;
        ClipToBounds = true;
        LoadColors();
        Theme.Changed += LoadColors;
    }

    static double X(double f, double w) => Math.Log(f / 20) / Math.Log(1000) * w;
    static double Freq(double x, double w) => 20 * Math.Pow(1000, x / w);
    static double Y(double g, double h) => h / 2 - g / Range * h / 2;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 4 || h < 4) return;
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRoundedRectangle(Back, null, new Rect(0, 0, w, h), 6, 6);

        foreach (double f in new[] { 50.0, 100, 200, 500, 1000, 2000, 5000, 10000 })
            dc.DrawLine(GridPen, new Point(X(f, w), 0), new Point(X(f, w), h));
        for (double g = -12; g <= 12; g += 6) dc.DrawLine(GridPen, new Point(0, Y(g, h)), new Point(w, Y(g, h)));
        foreach (var (f, label) in new[] { (100.0, "100"), (1000.0, "1k"), (10000.0, "10k") })
            dc.DrawText(new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 9, Label, dip),
                        new Point(X(f, w) + 3, h - 14));

        // Spectrum: -90…0 dBFS over the full height.
        if (c.Pipeline != null || c.Sleeping || Controller.Passive)
        {
            int pts = Math.Max(16, (int)(w / 3));
            var spec = c.Analyzer.Spectrum(pts, c.SampleRate);
            Point At(int i) => new((i + 0.5) / pts * w, Math.Clamp(h - (spec[i] + 90) / 90 * h, 0, h));
            // A curve through the points: each one is a control point, the path passes through the midpoints.
            void Trace(StreamGeometryContext g, bool stroked)
            {
                g.LineTo(new Point(0, At(0).Y), stroked, true);
                for (int i = 0; i < pts - 1; i++)
                {
                    Point a = At(i), b = At(i + 1);
                    g.QuadraticBezierTo(a, new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2), stroked, true);
                }
                g.LineTo(new Point(w, At(pts - 1).Y), stroked, true);
            }
            var area = new StreamGeometry();
            using (var g = area.Open())
            {
                g.BeginFigure(new Point(0, h), true, true);
                Trace(g, false);
                g.LineTo(new Point(w, h), false, false);
            }
            var outline = new StreamGeometry();
            using (var g = outline.Open())
            {
                g.BeginFigure(new Point(0, At(0).Y), false, false);
                Trace(g, true);
            }
            dc.DrawGeometry(SpectrumFill, null, area);
            dc.DrawGeometry(null, SpectrumPen, outline);
        }

        // Final curve, preamp excluded so the shape reads around 0 dB.
        var freqs = new double[(int)(w / 2) + 1];
        for (int i = 0; i < freqs.Length; i++) freqs[i] = Freq(i * 2, w);
        var gains = Curve.ResponseDb(c.Effective.Bands, 0, freqs, c.SampleRate);
        var curve = new StreamGeometry();
        using (var g = curve.Open())
        {
            for (int i = 0; i < gains.Length; i++)
            {
                var pt = new Point(i * 2, Math.Clamp(Y(gains[i], h), -50, h + 50));
                if (i == 0) g.BeginFigure(pt, false, false); else g.LineTo(pt, true, true);
            }
        }
        dc.DrawGeometry(null, CurvePen, curve);

        if (c.Custom is not { } custom) return;
        for (int i = 0; i < custom.Bands.Count; i++)
        {
            var b = custom.Bands[i];
            var pt = Position(b, w, h);
            double r = dragId == b.Id ? 8 : 6;
            dc.DrawEllipse(b.On ? PointOn : PointOff, null, pt, r, r);
            var t = new FormattedText((i + 1).ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 8, PointText, dip);
            dc.DrawText(t, new Point(pt.X - t.Width / 2, pt.Y - t.Height / 2));
        }
    }

    static Point Position(Band b, double w, double h) => new(X(b.Freq, w), Y(b.Kind.HasGain() ? b.Gain : 0, h));

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (c.Custom is not { } custom || custom.Bands.Count == 0) return;
        var p = e.GetPosition(this);
        var nearest = custom.Bands.OrderBy(b => (Position(b, ActualWidth, ActualHeight) - p).Length).First();
        if ((Position(nearest, ActualWidth, ActualHeight) - p).Length >= 20) return;
        dragId = nearest.Id;
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragId == null || c.Custom?.Bands.FirstOrDefault(b => b.Id == dragId) is not { } band) return;
        var p = e.GetPosition(this);
        double w = ActualWidth, h = ActualHeight;
        c.Change(_ =>
        {
            band.Freq = (float)Math.Round(Math.Clamp(Freq(p.X, w), 20, 20000));
            if (band.Kind.HasGain()) band.Gain = (float)(Math.Round(Math.Clamp((h / 2 - p.Y) / (h / 2) * Range, -Range, Range) * 10) / 10);
        });
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        dragId = null;
        ReleaseMouseCapture();
    }
}

/// "Start with Windows": a Run entry for the current user, starting hidden in the tray.
public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsOn
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue("Bassment") != null;
            }
            catch { return false; }
        }
    }

    public static void Set(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (on) k?.SetValue("Bassment", $"\"{Environment.ProcessPath}\" --tray");
            else k?.DeleteValue("Bassment", false);
        }
        catch { }
    }
}
