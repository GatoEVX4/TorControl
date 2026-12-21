using System.Runtime.InteropServices;
using SD = System.Drawing;
using SD2D = System.Drawing.Drawing2D;
using WF = System.Windows.Forms;

namespace TorControl.Services;

public sealed record TrayPalette(SD.Color Background, SD.Color Hover, SD.Color Border, SD.Color Text);

public sealed class TrayIcon : IDisposable
{
    private readonly WF.NotifyIcon _notifyIcon;
    private readonly WF.ToolStripMenuItem _toggleItem;
    private readonly Dictionary<TorStatus, SD.Icon> _icons = new();

    public event Action<SD.Point>? Clicked;
    public event Action? OpenRequested;
    public event Action? ToggleRequested;
    public event Action? ExitRequested;

    public TrayIcon(TrayPalette palette)
    {
        var menu = new WF.ContextMenuStrip
        {
            Renderer = new ThemedRenderer(palette),
            ShowImageMargin = false,
            BackColor = palette.Background,
            ForeColor = palette.Text,
            Font = new SD.Font("Segoe UI", 9f)
        };

        var openItem = new WF.ToolStripMenuItem("Open", null, (_, _) => OpenRequested?.Invoke());
        _toggleItem = new WF.ToolStripMenuItem("Connect", null, (_, _) => ToggleRequested?.Invoke());
        var exitItem = new WF.ToolStripMenuItem("Exit", null, (_, _) => ExitRequested?.Invoke());
        foreach (var item in new[] { openItem, _toggleItem, exitItem })
        {
            item.ForeColor = palette.Text;
            item.Padding = new WF.Padding(4, 3, 4, 3);
        }
        menu.Items.AddRange(new WF.ToolStripItem[] { openItem, _toggleItem, new WF.ToolStripSeparator(), exitItem });

        _notifyIcon = new WF.NotifyIcon
        {
            Icon = GetIcon(TorStatus.Stopped),
            Text = "Tor Control",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WF.MouseButtons.Left) Clicked?.Invoke(WF.Cursor.Position);
        };
    }

    public static SD.Rectangle GetWorkingArea(SD.Point point) => WF.Screen.FromPoint(point).WorkingArea;

    public static SD.Rectangle GetScreenBounds(SD.Point point) => WF.Screen.FromPoint(point).Bounds;

    public static SD.Point CursorPosition => WF.Cursor.Position;

    public void Update(TorStatus status, string message)
    {
        _notifyIcon.Icon = GetIcon(status);
        var text = $"Tor Control · {message}";
        _notifyIcon.Text = text.Length > 63 ? text[..63] : text;
        _toggleItem.Text = status is TorStatus.Stopped or TorStatus.Error ? "Connect" : "Disconnect";
    }

    private SD.Icon GetIcon(TorStatus status)
    {
        if (_icons.TryGetValue(status, out var icon)) return icon;
        var color = status switch
        {
            TorStatus.Running => SD.Color.FromArgb(125, 220, 140),
            TorStatus.Starting or TorStatus.Installing => SD.Color.FromArgb(240, 200, 90),
            TorStatus.Error => SD.Color.FromArgb(240, 100, 100),
            _ => SD.Color.FromArgb(170, 170, 170)
        };
        icon = CreateIcon(color);
        _icons[status] = icon;
        return icon;
    }

    public static SD.Icon CreateIcon(SD.Color color)
    {
        using var bitmap = new SD.Bitmap(32, 32);
        using (var g = SD.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SD2D.SmoothingMode.AntiAlias;
            g.Clear(SD.Color.Transparent);
            using var pen = new SD.Pen(color, 2.6f);
            using var brush = new SD.SolidBrush(color);
            g.DrawEllipse(pen, 2.5f, 2.5f, 27f, 27f);
            g.DrawEllipse(pen, 8f, 8f, 16f, 16f);
            g.FillEllipse(brush, 12.5f, 12.5f, 7f, 7f);
        }
        var handle = bitmap.GetHicon();
        try
        {
            using var temp = SD.Icon.FromHandle(handle);
            return (SD.Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        foreach (var icon in _icons.Values) icon.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    private sealed class ThemedRenderer : WF.ToolStripProfessionalRenderer
    {
        private readonly TrayPalette _palette;

        public ThemedRenderer(TrayPalette palette) : base(new PaletteColorTable(palette))
        {
            _palette = palette;
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(WF.ToolStripRenderEventArgs e)
        {
            using var brush = new SD.SolidBrush(_palette.Background);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(WF.ToolStripRenderEventArgs e)
        {
            using var pen = new SD.Pen(_palette.Border);
            var bounds = e.AffectedBounds;
            e.Graphics.DrawRectangle(pen, 0, 0, bounds.Width - 1, bounds.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(WF.ToolStripItemRenderEventArgs e)
        {
            var bounds = new SD.Rectangle(SD.Point.Empty, e.Item.Size);
            using (var background = new SD.SolidBrush(_palette.Background))
                e.Graphics.FillRectangle(background, bounds);

            if (!e.Item.Selected || !e.Item.Enabled) return;

            const int inset = 4;
            var offset = e.Item.Bounds.X;
            var right = Math.Min(bounds.Width - inset, (e.ToolStrip?.Width ?? bounds.Width) - offset * 2 - inset);
            var rect = SD.Rectangle.FromLTRB(inset, 1, right, bounds.Height - 1);
            using var path = RoundedRectangle(rect, 4);
            using var hover = new SD.SolidBrush(_palette.Hover);
            e.Graphics.SmoothingMode = SD2D.SmoothingMode.AntiAlias;
            e.Graphics.FillPath(hover, path);
        }

        protected override void OnRenderItemText(WF.ToolStripItemTextRenderEventArgs e)
        {
            if (e.ToolStrip is not WF.ToolStripDropDown || string.IsNullOrEmpty(e.Text))
            {
                e.TextColor = _palette.Text;
                base.OnRenderItemText(e);
                return;
            }

            var rect = new SD.Rectangle(e.TextRectangle.X, 0, e.Item.Width - e.TextRectangle.X, e.Item.Height);
            WF.TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont ?? e.Item.Font, rect, _palette.Text,
                WF.TextFormatFlags.Left | WF.TextFormatFlags.VerticalCenter | WF.TextFormatFlags.SingleLine
                | WF.TextFormatFlags.HidePrefix);
        }

        protected override void OnRenderSeparator(WF.ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new SD.Pen(_palette.Border);
            var y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }

        private static SD2D.GraphicsPath RoundedRectangle(SD.Rectangle rect, int radius)
        {
            var diameter = radius * 2;
            var path = new SD2D.GraphicsPath();
            path.AddArc(rect.Left, rect.Top, diameter, diameter, 180, 90);
            path.AddArc(rect.Right - diameter, rect.Top, diameter, diameter, 270, 90);
            path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    private sealed class PaletteColorTable : WF.ProfessionalColorTable
    {
        private readonly TrayPalette _palette;

        public PaletteColorTable(TrayPalette palette)
        {
            _palette = palette;
            UseSystemColors = false;
        }

        public override SD.Color ToolStripDropDownBackground => _palette.Background;
        public override SD.Color MenuBorder => _palette.Border;
        public override SD.Color MenuItemBorder => _palette.Hover;
        public override SD.Color MenuItemSelected => _palette.Hover;
        public override SD.Color MenuItemSelectedGradientBegin => _palette.Hover;
        public override SD.Color MenuItemSelectedGradientEnd => _palette.Hover;
        public override SD.Color MenuItemPressedGradientBegin => _palette.Hover;
        public override SD.Color MenuItemPressedGradientEnd => _palette.Hover;
        public override SD.Color ImageMarginGradientBegin => _palette.Background;
        public override SD.Color ImageMarginGradientMiddle => _palette.Background;
        public override SD.Color ImageMarginGradientEnd => _palette.Background;
        public override SD.Color SeparatorDark => _palette.Border;
        public override SD.Color SeparatorLight => _palette.Background;
    }
}
