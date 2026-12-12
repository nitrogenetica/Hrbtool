using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Hrbtool.Core.Radar;
using OpenCVException = OpenCvSharp.OpenCVException;

namespace Hrbtool.Cli;

internal sealed class LudraFloorOverlay : Form
{
    private const int RefreshMs = 95;
    private const int MaxFrameAgeMs = 250;
    private const int BingoDurationMs = 30_000;
    private readonly Lazy<LudraFloorTracker> _tracker = new();
    private Task<Frame?>? _pending;
    private Request? _request;
    private long? _gridTime;
    private long _hideAt;
    private long _nextCapture;
    private long _visibleSinceCapture;
    private int _generation;
    private volatile bool _failed;

    private sealed record Request(SpawnGridView Grid, Rectangle Bounds, int Generation, long Started);
    private sealed record Frame(Request Request, PointF[] Polygon);

    public LudraFloorOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Text = "Hrbtool Ludra Safe Tile";
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x08000000; // layered, click-through, tool window, no activation
            return cp;
        }
    }

    public void RefreshFloor(SpawnGridView? grid, Rectangle? game, long now)
    {
        if (grid?.TimeMs != _gridTime)
        {
            _gridTime = grid?.TimeMs;
            _hideAt = now + BingoDurationMs;
        }

        if (grid is null || game is not { Width: >= 400, Height: >= 240 } bounds || now >= _hideAt || _failed)
        {
            CancelDisplay();
            return;
        }
        if (_request is { } previous && (previous.Grid != grid || previous.Bounds != bounds))
            CancelDisplay();
        if (_pending is { IsCompleted: true } completed)
        {
            _pending = null;
            var frame = completed.GetAwaiter().GetResult();
            if (frame is not null && frame.Request.Generation == _generation &&
                now - frame.Request.Started <= MaxFrameAgeMs)
                DisplayFrame(frame);
            else if (Visible)
                Hide();
        }
        if (Visible && now - _visibleSinceCapture > MaxFrameAgeMs) Hide();
        if (_pending is not null || now < _nextCapture) return;
        _nextCapture = now + RefreshMs;
        var request = new Request(grid, bounds, _generation, now);
        _request = request;
        _pending = Task.Run(() => LocateFromScreen(request));
    }

    private void CancelDisplay()
    {
        if (_request is not null)
        {
            _generation++;
            _request = null;
        }
        if (Visible) Hide();
    }

    private Frame? LocateFromScreen(Request request)
    {
        try
        {
            using var bitmap = new Bitmap(request.Bounds.Width, request.Bounds.Height, PixelFormat.Format32bppRgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(request.Bounds.Location, Point.Empty, request.Bounds.Size);
            return _tracker.Value.Locate(bitmap, request.Grid) is { } polygon ? new Frame(request, polygon) : null;
        }
        catch (Exception ex) when (ex is OpenCVException or ExternalException or ArgumentException or
            InvalidOperationException or TypeInitializationException or DllNotFoundException)
        {
            if (ex is TypeInitializationException or DllNotFoundException)
            {
                _failed = true;
                Console.Error.WriteLine($"Ludra safe tile: {ex.Message}");
            }
            return null;
        }
    }

    private void DisplayFrame(Frame frame)
    {
        var left = (int)Math.Floor(frame.Polygon.Min(p => p.X)) - 3;
        var top = (int)Math.Floor(frame.Polygon.Min(p => p.Y)) - 3;
        var width = (int)Math.Ceiling(frame.Polygon.Max(p => p.X)) - left + 4;
        var height = (int)Math.Ceiling(frame.Polygon.Max(p => p.Y)) - top + 4;
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TranslateTransform(-left, -top);
        using var fill = new SolidBrush(Color.FromArgb(86, 38, 238, 108));
        using var rim = new Pen(Color.FromArgb(212, 75, 255, 139), 2f);
        graphics.FillPolygon(fill, frame.Polygon);
        graphics.DrawPolygon(rim, frame.Polygon);
        var offset = new System.Drawing.Point(frame.Request.Bounds.Left + left, frame.Request.Bounds.Top + top);
        OverlayWindow.PresentLayeredFrame(Handle, bitmap, offset);
        _visibleSinceCapture = frame.Request.Started;
        if (!Visible) Show();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_pending is { IsCompleted: false } pending)
                _ = pending.ContinueWith(_ => DisposeTracker(), TaskScheduler.Default);
            else DisposeTracker();
        }
        base.Dispose(disposing);
    }

    private void DisposeTracker()
    {
        if (_tracker.IsValueCreated) _tracker.Value.Dispose();
    }
}
