using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using WF = System.Windows.Forms;

namespace Bassment;

/// The colors: Catppuccin Mocha (https://catppuccin.com, MIT). Theme.xaml holds the control styles and
/// refers to these by name.
public static class Theme
{
    public static readonly Color BaseColor = Rgb(0x1E1E2E), MantleColor = Rgb(0x181825), CrustColor = Rgb(0x11111B);
    public static readonly Color Surface0Color = Rgb(0x313244), Surface1Color = Rgb(0x45475A), Surface2Color = Rgb(0x585B70);
    public static readonly Color OverlayColor = Rgb(0x7F849C), SubtextColor = Rgb(0xA6ADC8), TextColor = Rgb(0xCDD6F4);
    public static readonly Color PeachColor = Rgb(0xFAB387), TealColor = Rgb(0x94E2D5), SapphireColor = Rgb(0x74C7EC);

    public static readonly Brush Base = Solid(BaseColor), Mantle = Solid(MantleColor), Crust = Solid(CrustColor);
    public static readonly Brush Surface0 = Solid(Surface0Color), Surface1 = Solid(Surface1Color), Surface2 = Solid(Surface2Color);
    public static readonly Brush Overlay = Solid(OverlayColor), Subtext = Solid(SubtextColor), Text = Solid(TextColor);
    public static readonly Brush Peach = Solid(PeachColor), Teal = Solid(TealColor);

    static Color Rgb(int v) => Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);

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

    public static void Apply(Application app)
    {
        var r = app.Resources;
        r["Base"] = Base; r["Mantle"] = Mantle; r["Crust"] = Crust;
        r["Surface0"] = Surface0; r["Surface1"] = Surface1; r["Surface2"] = Surface2;
        r["Overlay"] = Overlay; r["Subtext"] = Subtext; r["Text"] = Text;
        r["Peach"] = Peach; r["Teal"] = Teal;
        r.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Bassment;component/Theme.xaml", UriKind.Relative) });
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// Title bar in the window's own color (Windows 11), or at least dark (Windows 10).
    public static void DarkTitleBar(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            int on = 1, color = BaseColor.R | BaseColor.G << 8 | BaseColor.B << 16;
            DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));    // DWMWA_USE_IMMERSIVE_DARK_MODE
            DwmSetWindowAttribute(hwnd, 35, ref color, sizeof(int)); // DWMWA_CAPTION_COLOR
        }
        catch { /* older Windows: the title bar stays as it is */ }
    }

    // MARK: Tray menu (Windows Forms)

    static System.Drawing.Color D(Color c) => System.Drawing.Color.FromArgb(c.R, c.G, c.B);

    sealed class MenuColors : WF.ProfessionalColorTable
    {
        public override System.Drawing.Color ToolStripDropDownBackground => D(MantleColor);
        public override System.Drawing.Color ImageMarginGradientBegin => D(MantleColor);
        public override System.Drawing.Color ImageMarginGradientMiddle => D(MantleColor);
        public override System.Drawing.Color ImageMarginGradientEnd => D(MantleColor);
        public override System.Drawing.Color MenuBorder => D(Surface1Color);
        public override System.Drawing.Color MenuItemBorder => D(Surface1Color);
        public override System.Drawing.Color MenuItemSelected => D(Surface1Color);
        public override System.Drawing.Color SeparatorDark => D(Surface1Color);
        public override System.Drawing.Color SeparatorLight => D(MantleColor);
    }

    sealed class MenuRenderer : WF.ToolStripProfessionalRenderer
    {
        public MenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(WF.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = D(e.Item.Enabled ? TextColor : OverlayColor);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(WF.ToolStripItemImageRenderEventArgs e)
        {
            // The stock check mark is black on a light square: draw our own.
            var r = e.ImageRectangle;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var pen = new System.Drawing.Pen(D(PeachColor), 2);
            e.Graphics.DrawLines(pen, new[]
            {
                new System.Drawing.PointF(r.Left + r.Width * 0.22f, r.Top + r.Height * 0.52f),
                new System.Drawing.PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.72f),
                new System.Drawing.PointF(r.Left + r.Width * 0.80f, r.Top + r.Height * 0.28f),
            });
        }
    }

    public static void Apply(WF.ContextMenuStrip menu)
    {
        menu.Renderer = new MenuRenderer();
        menu.BackColor = D(MantleColor);
        menu.ForeColor = D(TextColor);
    }
}
