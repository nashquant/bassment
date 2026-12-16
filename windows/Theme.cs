using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using WF = System.Windows.Forms;

namespace Bassment;

/// One set of colors. The names are Catppuccin's (https://catppuccin.com, MIT).
public sealed record Palette(bool Dark, Color Base, Color Mantle, Color Crust, Color Surface0, Color Surface1, Color Surface2,
                             Color Overlay, Color Subtext, Color Text, Color Peach, Color Teal);

/// The current colors. Theme.xaml holds the control styles and refers to these by name through
/// DynamicResource, so swapping the brushes in the application's resources restyles everything live.
public static class Theme
{
    static Color Rgb(int v) => Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);

    public static readonly Palette Mocha = new(true, Rgb(0x1E1E2E), Rgb(0x181825), Rgb(0x11111B), Rgb(0x313244), Rgb(0x45475A),
        Rgb(0x585B70), Rgb(0x7F849C), Rgb(0xA6ADC8), Rgb(0xCDD6F4), Rgb(0xFAB387), Rgb(0x94E2D5));
    public static readonly Palette Latte = new(false, Rgb(0xEFF1F5), Rgb(0xE6E9EF), Rgb(0xDCE0E8), Rgb(0xCCD0DA), Rgb(0xBCC0CC),
        Rgb(0xACB0BE), Rgb(0x8C8FA1), Rgb(0x6C6F85), Rgb(0x4C4F69), Rgb(0xFE640B), Rgb(0x179299));

    public static readonly (string id, string label)[] Modes = { ("system", "Same as Windows"), ("dark", "Dark"), ("light", "Light") };

    public static Palette P { get; private set; } = Mocha;
    /// Raised after the colors change, for the few things drawn by hand (graph, title bar).
    public static event Action? Changed;
    static string mode = "system";
    static Application? app;

    public static Brush Solid(Color c, byte alpha = 255)
    {
        var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    public static Pen Line(Color c, double width, byte alpha = 255)
    {
        var p = new Pen(Solid(c, alpha), width) { LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    /// Windows' own "app mode" setting (Settings → Personalization → Colors).
    public static bool WindowsIsDark
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch { return false; }
        }
    }

    public static void Apply(Application application, string initial)
    {
        app = application;
        mode = initial;
        Load();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Bassment;component/Theme.xaml", UriKind.Relative) });
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.Slider), UIElement.PreviewMouseLeftButtonDownEvent,
                                          new System.Windows.Input.MouseButtonEventHandler(SliderPressed));
        // Fires when the user changes Windows' theme; only matters while we follow it.
        SystemEvents.UserPreferenceChanged += (_, _) => app.Dispatcher.InvokeAsync(() => { if (mode == "system") Set(mode); });
    }

    /// A press on a slider's bar, away from its handle: the handle jumps there and the same press keeps
    /// dragging it. (WPF's own "move to point" jumps but then leaves the handle behind.)
    static void SliderPressed(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var slider = (System.Windows.Controls.Slider)sender;
        if (slider.Template?.FindName("PART_Track", slider) is not System.Windows.Controls.Primitives.Track track
            || track.Thumb is not { } thumb || thumb.IsMouseOver) return;
        slider.Focus();
        slider.Value = Math.Clamp(track.ValueFromPoint(e.GetPosition(track)), slider.Minimum, slider.Maximum);
        slider.UpdateLayout(); // the handle is now under the pointer
        thumb.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(e.MouseDevice, e.Timestamp, System.Windows.Input.MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonDownEvent, Source = thumb,
        });
        e.Handled = true;
    }

    /// "system", "dark" or "light".
    public static void Set(string newMode)
    {
        mode = newMode;
        var before = P;
        Load();
        if (P != before) Changed?.Invoke();
    }

    static void Load()
    {
        P = mode == "dark" || (mode != "light" && WindowsIsDark) ? Mocha : Latte;
        if (app == null) return;
        var r = app.Resources;
        r["Base"] = Solid(P.Base); r["Mantle"] = Solid(P.Mantle); r["Crust"] = Solid(P.Crust);
        r["Surface0"] = Solid(P.Surface0); r["Surface1"] = Solid(P.Surface1); r["Surface2"] = Solid(P.Surface2);
        r["Overlay"] = Solid(P.Overlay); r["Subtext"] = Solid(P.Subtext); r["Text"] = Solid(P.Text);
        r["Peach"] = Solid(P.Peach); r["Teal"] = Solid(P.Teal);
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// Title bar in the window's own color (Windows 11), or at least the right light/dark (Windows 10).
    public static void TitleBar(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = P.Dark ? 1 : 0, color = P.Base.R | P.Base.G << 8 | P.Base.B << 16;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));  // DWMWA_USE_IMMERSIVE_DARK_MODE
            DwmSetWindowAttribute(hwnd, 35, ref color, sizeof(int)); // DWMWA_CAPTION_COLOR
        }
        catch { /* older Windows: the title bar stays as it is */ }
    }

    // MARK: Tray menu (Windows Forms). Colors are read when the menu is drawn, so it follows the theme.

    static System.Drawing.Color D(Color c) => System.Drawing.Color.FromArgb(c.R, c.G, c.B);

    sealed class MenuColors : WF.ProfessionalColorTable
    {
        public override System.Drawing.Color ToolStripDropDownBackground => D(P.Mantle);
        public override System.Drawing.Color ImageMarginGradientBegin => D(P.Mantle);
        public override System.Drawing.Color ImageMarginGradientMiddle => D(P.Mantle);
        public override System.Drawing.Color ImageMarginGradientEnd => D(P.Mantle);
        public override System.Drawing.Color MenuBorder => D(P.Surface1);
        public override System.Drawing.Color MenuItemBorder => D(P.Surface1);
        public override System.Drawing.Color MenuItemSelected => D(P.Surface1);
        public override System.Drawing.Color SeparatorDark => D(P.Surface1);
        public override System.Drawing.Color SeparatorLight => D(P.Mantle);
    }

    sealed class MenuRenderer : WF.ToolStripProfessionalRenderer
    {
        public MenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(WF.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = D(e.Item.Enabled ? P.Text : P.Overlay);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(WF.ToolStripItemImageRenderEventArgs e)
        {
            // The stock check mark is black on a light square: draw our own.
            var r = e.ImageRectangle;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var pen = new System.Drawing.Pen(D(P.Peach), 2);
            e.Graphics.DrawLines(pen, new[]
            {
                new System.Drawing.PointF(r.Left + r.Width * 0.22f, r.Top + r.Height * 0.52f),
                new System.Drawing.PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.72f),
                new System.Drawing.PointF(r.Left + r.Width * 0.80f, r.Top + r.Height * 0.28f),
            });
        }
    }

    /// Call each time the menu opens.
    public static void Apply(WF.ContextMenuStrip menu)
    {
        menu.Renderer ??= new MenuRenderer();
        if (menu.Renderer is not MenuRenderer) menu.Renderer = new MenuRenderer();
        menu.BackColor = D(P.Mantle);
        menu.ForeColor = D(P.Text);
    }
}
