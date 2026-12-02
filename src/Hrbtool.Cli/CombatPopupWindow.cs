using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Hrbtool.Cli;

internal sealed class CombatPopupWindow : Form
{
    private const int TransparentStyle = 0x20, ExtendedStyle = -20;
    private const int RankDurationMs = 3000;
    private readonly RadarSettings _settings;
    private readonly Func<Rectangle?> _gameArea;
    private readonly object _gate = new();
    private (long Amount, long At) _rank;
    private bool _positioning;
    private string? _rankText;
    private int _opacity;
    private int _dpi;

    public CombatPopupWindow(RadarSettings settings, Func<Rectangle?> gameArea)
    {
        _settings = settings;
        _gameArea = gameArea;
        Text = "Hrbtool Combat Notifications";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | TransparentStyle;
            return cp;
        }
    }

    public void ShowRankGain(long delta)
    {
        if (!_settings.ShowRankPointPopups) return;
        lock (_gate)
        {
            var now = Environment.TickCount64;
            _rank = (delta + (now - _rank.At < RankDurationMs ? _rank.Amount : 0), now);
        }
    }

    public void RefreshMessages(bool allowed, bool positioning)
    {
        var now = Environment.TickCount64;
        string? rank = null;
        if (allowed)
        {
            lock (_gate)
            {
                if (_settings.ShowRankPointPopups)
                    rank = positioning ? "+1,200 RP" : _rank.Amount > 0 && now - _rank.At < RankDurationMs ? $"+{_rank.Amount:N0} RP" : null;
            }
        }
        if (rank is null)
        {
            if (Visible) Hide();
            return;
        }

        var opacity = Math.Clamp(_settings.OverlayOpacityPct, 40, 100);
        var changed = rank != _rankText || positioning != _positioning ||
            opacity != _opacity || DeviceDpi != _dpi;
        _rankText = rank;
        if (changed || !Visible)
        {
            _ = Handle;
            _positioning = positioning;
            _opacity = opacity;
            _dpi = DeviceDpi;
            var style = GetWindowLong(Handle, ExtendedStyle);
            SetWindowLong(Handle, ExtendedStyle, positioning ? style & ~TransparentStyle : style | TransparentStyle);
            var scale = DeviceDpi / 96f;
            Size = new Size((int)(226 * scale), (int)((30 + (positioning ? 20 : 0)) * scale));
            if (!Visible) Place();
            using var frame = RenderFrame();
            OverlayWindow.PresentLayeredFrame(Handle, frame);
            if (!Visible) Show();
        }
    }

    public void ResetPosition()
    {
        _settings.CombatPopupX = _settings.CombatPopupY = null;
        _settings.Save();
        Place();
    }

    private void Place()
    {
        if (_settings.CombatPopupX is { } x && _settings.CombatPopupY is { } y &&
            Screen.AllScreens.Any(screen => screen.Bounds.Contains(new Point(x, y))))
        {
            Location = new Point(x, y);
            return;
        }
        var area = _gameArea() ?? Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + area.Height * 58 / 100);
    }

    private Bitmap RenderFrame()
    {
        var frame = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(frame)) DrawFrame(g);
        OverlayRenderer.ApplyOpacity(frame, DeviceDpi / 96f, _opacity, _opacity, showEnemies: false);
        return frame;
    }

    private void DrawFrame(Graphics g)
    {
        var scale = DeviceDpi / 96f;
        g.ScaleTransform(scale, scale);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        OverlayRenderer.DrawPanel(g, ClientSize.Width / scale, ClientSize.Height / scale);
        using var heading = new Font("Segoe UI", 9, FontStyle.Regular, GraphicsUnit.Pixel);
        using var face = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
        using var rank = new SolidBrush(Palette.Visible);
        using var muted = new SolidBrush(Palette.Muted);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        var top = 0;
        if (_positioning)
        {
            g.DrawString("RP GAINS · DRAG TO MOVE", heading, muted, new RectangleF(0, 2, 226, 18), format);
            top = 20;
        }
        if (_rankText is { } rp)
            g.DrawString(rp, face, rank, new RectangleF(0, top, 226, 30), format);
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case 0x84: // WM_NCHITTEST
                m.Result = _positioning ? 2 : -1;
                return;
            case 0x21: // WM_MOUSEACTIVATE
                m.Result = 3;
                return;
            case 0x232: // WM_EXITSIZEMOVE
                _settings.CombatPopupX = Left;
                _settings.CombatPopupY = Top;
                _settings.Save();
                break;
        }
        base.WndProc(ref m);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int style);
}
