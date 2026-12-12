using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Hrbtool.Cli;

internal sealed class OverlayStudioPreview : Panel
{
    private readonly RadarSettings _settings;

    public OverlayStudioPreview(RadarSettings settings)
    {
        _settings = settings;
        AccessibleName = "Overlay preview with sample data";
        AccessibleRole = AccessibleRole.Graphic;
        MinimumSize = new Size(0, 174);
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Palette.Background;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var scale = DeviceDpi / 96f;
        var width = ClientSize.Width / scale;
        var height = ClientSize.Height / scale;
        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var font = new Font("Segoe UI", 9, GraphicsUnit.Pixel);
        using var caption = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
        using var text = new SolidBrush(Palette.Text);
        using var muted = new SolidBrush(Palette.Muted);
        using var accent = new SolidBrush(Palette.Me);
        using var warning = new SolidBrush(Palette.Warn);
        using var surface = new SolidBrush(Palette.Panel);
        using var line = new Pen(Palette.Line);
        using var rim = new Pen(Palette.Me);
        g.DrawRectangle(line, 0, 0, width - 1, height - 1);
        g.DrawString("Overlay preview · sample data", caption, muted, 12, 8);

        void Marker(string label, Brush brush, float x, float y)
        {
            var size = g.MeasureString(label, caption);
            g.FillRectangle(surface, x, y, size.Width + 14, size.Height + 8);
            g.DrawString(label, caption, brush, x + 7, y + 4);
        }

        var radius = Math.Min(50, (height - 58) / 2);
        var x = width - radius - 18;
        var y = 33 + radius;
        g.FillEllipse(surface, x - radius, y - radius, radius * 2, radius * 2);
        g.DrawEllipse(rim, x - radius, y - radius, radius * 2, radius * 2);
        g.DrawEllipse(line, x - radius / 2, y - radius / 2, radius, radius);
        g.DrawLine(line, x - radius, y, x + radius, y);
        g.DrawLine(line, x, y - radius, x, y + radius);
        g.DrawString("N", font, text, x - 4, y - radius + 3);
        g.FillPolygon(accent, [new PointF(x, y - 6), new PointF(x - 5, y + 5), new PointF(x + 5, y + 5)]);
        g.FillEllipse(warning, x - 22, y + 15, 6, 6);
        g.FillEllipse(warning, x + 21, y - 19, 6, 6);
        g.DrawString($"{_settings.OverlayRangeM} m", caption, muted, x - 18, y + radius + 4);
        if (_settings.ShowRankPointPopups) Marker("+28 RP", accent, 12, height - 63);
        if (_settings.ShowBuffOverlay) Marker("◆  Buff · 8 s", text, 12, height - 35);
    }
}
