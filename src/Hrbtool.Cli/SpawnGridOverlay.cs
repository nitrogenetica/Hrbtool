using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Hrbtool.Core.Radar;

namespace Hrbtool.Cli;

internal sealed class SpawnGridOverlay : Form
{
    private const int BaseSize = 210;
    private const float RenderScale = 1.5f;
    private const int SizePixels = (int)(BaseSize * RenderScale);
    private const int ExtendedStyle = -20, TransparentStyle = 0x20;
    private const int WmNcHitTest = 0x84, WmMouseActivate = 0x21, WmEnterSizeMove = 0x231, WmExitSizeMove = 0x232;
    private const int HtCaption = 2, MaNoActivate = 3;
    private readonly RadarSettings _settings;
    private SpawnGridView? _drawnGrid;
    private Point _drawnLocation;
    private long? _lastGridTime;
    private long _hideAt;
    private bool _positioning;
    private bool _moving;

    public SpawnGridOverlay(RadarSettings settings)
    {
        _settings = settings;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Text = "Hrbtool Ludra Bingo";
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80000 | 0x80 | 0x08000000;
            if (!_positioning) cp.ExStyle |= TransparentStyle;
            return cp;
        }
    }

    protected override void WndProc(ref Message message)
    {
        switch (message.Msg)
        {
            case WmNcHitTest when _positioning:
                message.Result = HtCaption;
                return;
            case WmMouseActivate:
                message.Result = MaNoActivate;
                return;
            case WmEnterSizeMove:
                _moving = true;
                break;
            case WmExitSizeMove when _moving:
                _moving = false;
                _settings.SpawnGridOverlayX = Left;
                _settings.SpawnGridOverlayY = Top;
                _settings.Save();
                break;
        }
        base.WndProc(ref message);
    }

    public void RefreshGrid(SpawnGridView? grid, long now, Rectangle anchor, bool overGame, bool positioning)
    {
        if (grid?.TimeMs != _lastGridTime)
        {
            _lastGridTime = grid?.TimeMs;
            _hideAt = now + 30_000;
        }
        if (_moving) return;
        if (!positioning && (!overGame || grid is null || now >= _hideAt))
        {
            if (Visible) Hide();
            return;
        }
        if (positioning != _positioning)
        {
            _positioning = positioning;
            if (IsHandleCreated)
            {
                var style = GetWindowLong(Handle, ExtendedStyle);
                SetWindowLong(Handle, ExtendedStyle, positioning ? style & ~TransparentStyle : style | TransparentStyle);
            }
        }
        if (now >= _hideAt) grid = null;
        Point? saved = _settings.SpawnGridOverlayX is { } x && _settings.SpawnGridOverlayY is { } y ? new Point(x, y) : null;
        var savedScreen = saved is { } position ? Screen.AllScreens.FirstOrDefault(screen => screen.Bounds.Contains(position)) : null;
        var area = (savedScreen ?? Screen.FromRectangle(anchor)).WorkingArea;
        const int size = BaseSize, step = 27, inset = 24;
        var location = savedScreen is null || saved is null
            ? new Point(Math.Max(area.Left, area.Right - SizePixels - 24), area.Top + 48)
            : new Point(Math.Clamp(saved.Value.X, area.Left, Math.Max(area.Left, area.Right - SizePixels)),
                Math.Clamp(saved.Value.Y, area.Top, Math.Max(area.Top, area.Bottom - SizePixels)));
        if (Visible && grid == _drawnGrid && location == _drawnLocation) return;
        using var bitmap = new Bitmap(SizePixels, SizePixels, PixelFormat.Format32bppPArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        using (var background = new SolidBrush(Color.FromArgb(230, 15, 23, 36)))
        using (var cell = new SolidBrush(Color.FromArgb(51, 65, 85)))
        using (var accent = new SolidBrush(Color.Gold))
        using (var font = new Font("Segoe UI", 9, FontStyle.Bold))
        using (var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            graphics.ScaleTransform(RenderScale, RenderScale);
            graphics.FillRectangle(background, 0, 0, size, size);
            graphics.DrawString("N", font, Brushes.White, new Rectangle(0, 0, size, inset), centered);
            graphics.DrawString("S", font, Brushes.White, new Rectangle(0, size - inset, size, inset), centered);
            graphics.DrawString("W", font, Brushes.White, new Rectangle(0, 0, inset, size), centered);
            graphics.DrawString("E", font, Brushes.White, new Rectangle(size - inset, 0, inset, size), centered);
            for (var row = 0; row < 6; row++)
            for (var col = 0; col < 6; col++)
            {
                var tile = new Rectangle(inset + col * step + 1, inset + row * step + 1, step - 2, step - 2);
                graphics.FillRectangle(cell, tile);
                if (grid is not null && row == grid.MarkedRow && col == grid.MarkedColumn)
                    graphics.DrawString("◆", font, accent, tile, centered);
                else
                    graphics.FillEllipse(Brushes.LightSlateGray, tile.X + 10, tile.Y + 10, 5, 5);
            }
        }
        OverlayWindow.PresentLayeredFrame(Handle, bitmap, location);
        _drawnGrid = grid;
        _drawnLocation = location;
        if (!Visible) Show();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int style);
}
