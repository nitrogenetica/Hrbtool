using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Hrbtool.Core.Minimap;
using Hrbtool.Core.Protocol;
using Hrbtool.Core.Radar;

namespace Hrbtool.Cli;

internal enum IndicatorKind { Officers, Cube, Enemy }

/// <summary>A click-through indicator with a draggable preview in Options.</summary>
internal sealed class ArrowWindow : Form
{
    private const int WsExLayered = 0x80000, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000, WsExTopmost = 0x8, WsExTransparent = 0x20;
    private const int WmNcHitTest = 0x84, WmMouseActivate = 0x21, WmExitSizeMove = 0x232, HtCaption = 2, HtTransparent = -1, MaNoActivate = 3;
    private const int GwlExStyle = -20;
    private const byte AcSrcAlpha = 0x1;
    private const int UlwAlpha = 0x2;

    private readonly RadarSettings _settings;
    private readonly MinimapHeading _heading;
    private readonly Func<RadarSnapshot?> _snapshot;
    private readonly IndicatorKind _kind;
    private bool _positioning;

    public ArrowWindow(RadarSettings settings, MinimapHeading heading, Func<RadarSnapshot?> snapshot, IndicatorKind kind = IndicatorKind.Officers)
    {
        _settings = settings;
        _heading = heading;
        _snapshot = snapshot;
        _kind = kind;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Text = $"Hrbtool {kind}";
        Size = LiveSize;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExLayered | WsExToolWindow | WsExNoActivate | WsExTopmost | WsExTransparent;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WmNcHitTest:
                m.Result = _positioning ? HtCaption : HtTransparent; // Windows moves it while positioning; else clicks fall through
                return;
            case WmMouseActivate:
                m.Result = MaNoActivate;
                return;
            case WmExitSizeMove:
                if (_positioning)
                {
                    // Store the live window's centre so shrinking the preview never shifts the arrows.
                    SavedCentre = Location + AnchorOffset;
                    _settings.Save();
                }
                break;
        }
        base.WndProc(ref m);
    }

    private float RenderScale => DeviceDpi / 96f * Math.Clamp(_settings.ArrowScalePct, 50, 250) / 100f;

    private Size LiveSize => _kind == IndicatorKind.Officers ? ArrowRenderer.MeasureTargets(RenderScale)
        : _kind == IndicatorKind.Enemy ? ArrowRenderer.MeasureEnemy(RenderScale)
        : new Size((int)(250 * RenderScale), (int)(128 * RenderScale));

    private Size AnchorOffset => new(LiveSize.Width / 2, (_kind == IndicatorKind.Cube ? (int)(110 * RenderScale) : LiveSize.Height) / 2 +
        (_kind == IndicatorKind.Officers ? (int)(_settings.ArrowVerticalOffset * RenderScale) : 0));

    private Point? SavedCentre
    {
        get => _kind switch
        {
            IndicatorKind.Cube => _settings.CubeArrowCentre,
            IndicatorKind.Enemy => _settings.EnemyStatsCentre,
            _ => _settings.ArrowX is { } x && _settings.ArrowY is { } y ? new Point(x, y) : null
        };
        set
        {
            switch (_kind)
            {
                case IndicatorKind.Cube: _settings.CubeArrowCentre = value; break;
                case IndicatorKind.Enemy: _settings.EnemyStatsCentre = value; break;
                default: (_settings.ArrowX, _settings.ArrowY) = (value?.X, value?.Y); break;
            }
        }
    }

    /// <summary>While the settings are open, show a compact preview that can be dragged.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Positioning
    {
        get => _positioning;
        set
        {
            if (_positioning == value) return;
            _positioning = value;
            var style = GetWindowLong(Handle, GwlExStyle);
            SetWindowLong(Handle, GwlExStyle, value ? style & ~WsExTransparent : style | WsExTransparent);
            Redraw();
        }
    }

    public void SetShown(bool show)
    {
        if (show == Visible) return;
        if (show)
        {
            ApplySettings();
            Show();

        }
        else
        {
            Hide();
        }
    }

    /// <summary>Size and position after a settings change (or when it shows).</summary>
    public void ApplySettings()
    {
        var scale = RenderScale;
        var previewSize = _kind == IndicatorKind.Officers ? ArrowRenderer.MeasurePreview(scale) : LiveSize;
        var offset = AnchorOffset;
        var savedPosition = SavedCentre - offset;
        Location = savedPosition is { } position &&
            OnSomeScreen(position + new Size(previewSize.Width / 2, previewSize.Height / 2))
            ? position : DefaultCentre() - offset;
        Redraw();
    }

    public void ResetPosition()
    {
        SavedCentre = null;
        _settings.Save();
        ApplySettings();
    }

    /// <summary>Above the character: the middle of the game window, 40 % from the top (the camera keeps the character centred).</summary>
    private Point DefaultCentre()
    {
        var area = _heading.GameClientRect() ?? Screen.PrimaryScreen!.Bounds;
        var x = _kind == IndicatorKind.Enemy ? .75 : .50;
        var y = _kind == IndicatorKind.Cube ? .28 : .40;
        return new Point(area.Left + (int)(area.Width * x), area.Top + (int)(area.Height * y));
    }

    public void RefreshFrame() => Redraw();

    private void Redraw()
    {
        if (!IsHandleCreated) return;
        var scale = RenderScale;
        var size = _kind != IndicatorKind.Officers ? LiveSize
            : _positioning ? ArrowRenderer.MeasurePreview(scale)
            : _settings.ExperimentalEdgeMarkers ? new Size((int)(220 * scale), (int)(104 * scale))
            : ArrowRenderer.MeasureTargets(scale);
        if (ClientSize != size) ClientSize = size;
        using var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            if (_kind == IndicatorKind.Cube) ArrowRenderer.RenderCube(g, scale, _snapshot(), _heading.Current?.YawDeg, _positioning);
            else if (_kind == IndicatorKind.Enemy)
                ArrowRenderer.RenderEnemy(g, scale, _snapshot(), _positioning, _settings.ShowEnemyStats);
            else if (_positioning) ArrowRenderer.RenderPreview(g, scale);
            else if (_settings.ExperimentalEdgeMarkers) DrawEdgeMarker(g, size, _snapshot(), _heading.Current?.YawDeg);
            else ArrowRenderer.RenderOfficers(g, scale, _snapshot(), _heading.Current?.YawDeg,
                _settings.SortOfficerArrowsByDistance);
        }
        var hbitmap = bitmap.GetHbitmap(Color.FromArgb(0));
        var dc = CreateCompatibleDC(IntPtr.Zero);
        var old = SelectObject(dc, hbitmap);
        try
        {
            var source = Point.Empty;
            var alpha = (byte)Math.Round(Math.Clamp(_settings.OverlayOpacityPct, 40, 100) * 255 / 100d);
            var blend = new BlendFunction { SourceConstantAlpha = alpha, AlphaFormat = AcSrcAlpha };
            UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size, dc, ref source, 0, ref blend, UlwAlpha);
        }
        finally
        {
            SelectObject(dc, old);
            DeleteDC(dc);
            DeleteObject(hbitmap);
        }
    }

    private void DrawEdgeMarker(Graphics g, Size size, RadarSnapshot? snapshot, double? yaw)
    {
        if (snapshot is null || yaw is not { } heading || _heading.GameClientRect() is not { } area) return;
        var contacts = snapshot.Players.Where(p => p.IsEnemy == true &&
                (p.IsXform || PvpRanks.IsOfficer(p.RankCode)) &&
                OverlayRenderer.HasRecentPosition(p) && p.Bearing.HasValue && p.DistanceM.HasValue)
            .OrderByDescending(p => p.IsXform).ThenBy(p => p.RankCode ?? uint.MaxValue).ThenBy(p => p.DistanceM).ToArray();
        if (contacts.Length == 0) return;

        var target = contacts[0];
        var bearing = target.Bearing!.Value;
        var angle = SignedDifference(bearing, heading);
        var radians = angle * Math.PI / 180;
        var x = Math.Sin(radians);
        var y = -Math.Cos(radians);
        var halfWidth = Math.Max(0, (area.Width - size.Width) / 2 - 12);
        var halfHeight = Math.Max(0, (area.Height - size.Height) / 2 - 12);
        var reach = Math.Min(halfWidth / Math.Max(Math.Abs(x), 0.0001), halfHeight / Math.Max(Math.Abs(y), 0.0001));
        Location = new Point(area.Left + (area.Width - size.Width) / 2 + (int)(x * reach),
            area.Top + (area.Height - size.Height) / 2 + (int)(y * reach));

        var scale = RenderScale;
        var color = PlayerColors.For(target, PlayerColors.Pulse(Environment.TickCount64), Palette.Text);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var state = g.Save();
        g.TranslateTransform(size.Width / 2f, 18 * scale);
        g.ScaleTransform(scale, scale);
        g.RotateTransform((float)angle);
        PointF[] chevron = [new(-11, 7), new(0, -9), new(11, 7)];
        using var outline = new Pen(Color.Black, 6);
        using var stroke = new Pen(color, 3);
        g.DrawLines(outline, chevron);
        g.DrawLines(stroke, chevron);
        g.Restore(state);

        var nearby = contacts.Skip(1).Count(p => Math.Abs(SignedDifference(p.Bearing!.Value, bearing)) <= 22.5);
        var distance = $"{(target.DistanceEstimated ? "~" : "")}{target.DistanceM:0} m";
        using var font = new Font("Segoe UI", 9 * scale, FontStyle.Bold);
        using var format = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        using var ink = new SolidBrush(color);
        using var shadow = new SolidBrush(Color.Black);
        void Caption(string text, float row)
        {
            var bounds = new RectangleF(4, row * scale, size.Width - 8, 20 * scale);
            g.DrawString(text, font, shadow, new RectangleF(bounds.X + 1, bounds.Y + 1, bounds.Width, bounds.Height), format);
            g.DrawString(text, font, ink, bounds, format);
        }
        var rank = target.RankName ?? PvpRanks.Name(target.RankCode) ?? "Rank unknown";
        Caption(nearby == 0 ? distance : $"{distance}  +{nearby}", 31);
        Caption(target.Name, 51);
        if (target.IsInHide)
            OverlayRenderer.DrawHideIcon(g, 5 * scale, 51 * scale, 14 * scale);
        var hp = target.Hp is { } value ? $"{value:N0} HP" : "HP unknown";
        Caption((ModifierKeys & Keys.Alt) != 0 ? $"{rank} · {hp}" : rank, 71);
    }

    /// <summary>a − b in −180…180°.</summary>
    private static double SignedDifference(double a, double b) => ((a - b) % 360 + 540) % 360 - 180;

    private static bool OnSomeScreen(Point p) => Screen.AllScreens.Any(s => s.Bounds.Contains(p));

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, IntPtr pptDst, ref Size psize, IntPtr hdcSrc,
        ref Point pptSrc, int crKey, ref BlendFunction pblend, int flags);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);
}

/// <summary>What the arrow shows: direction relative to the camera, distance, height, and how much to trust it.</summary>
/// <param name="AngleDeg">0 = straight ahead (into the screen), 90 = to the right; null = camera direction unknown.</param>
/// <param name="DistanceM">Planar distance; null = own position unknown.</param>
internal sealed record ArrowFrame(double? AngleDeg, double? DistanceM, double? HeightM, string Status, string? Note, bool Unsure)
{
    public static ArrowFrame? From(RadarSnapshot? s, double? cameraYaw)
    {
        if (s is null) return null;
        var target = s.Players
            .Where(p => OverlayRenderer.IsRecentEnemy(s, p) && !p.PositionStale && p.Bearing.HasValue && p.DistanceM.HasValue)
            .OrderBy(p => p.RankName is null ? uint.MaxValue : p.RankCode ?? uint.MaxValue)
            .ThenBy(p => p.DistanceM)
            .FirstOrDefault();
        if (target is null) return null;

        var note = cameraYaw is null ? "Minimap not detected" : target.Name;
        return new ArrowFrame(
            cameraYaw is { } yaw ? ViewConeDetector.Normalize(target.Bearing!.Value - yaw) : null,
            target.DistanceM, target.DzUnits / Units.PerMetre,
            PvpRanks.IsOfficer(target.RankCode) ? "Officer" : "Enemy", note, target.DistanceEstimated);
    }
}

/// <summary>Draws the arrow: a green slab lying flat in perspective, so "ahead" points into the screen.</summary>
internal static class ArrowRenderer
{
    private const float Width = 300, Height = 256, Cx = 120, Cy = 78, Length = 62, Squash = 0.55f, Thickness = 9;
    private const float TargetWidth = 420, TargetHeight = 292, TargetRowHeight = 49, ClassIconSize = 38;
    private const float PreviewWidth = 226, PreviewHeight = 86;
    private const double LevelMetres = 3, HereMetres = 4;

    // Outline of the arrow lying flat, pointing to +v (ahead); about its middle.
    private static readonly (double U, double V)[] Shape =
        [(0, 0.96), (0.56, 0.16), (0.21, 0.16), (0.21, -0.89), (-0.21, -0.89), (-0.21, 0.16), (-0.56, 0.16)];

    public static Size MeasurePreview(float scale) => new((int)(PreviewWidth * scale), (int)(PreviewHeight * scale));

    public static void RenderPreview(Graphics g, float scale)
    {
        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var heading = new Font("Segoe UI", 9, FontStyle.Regular, GraphicsUnit.Pixel);
        using var caption = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        const string label = "DIRECTION ARROWS · DRAG TO MOVE";
        Outlined(g, label, heading, Palette.Muted, (PreviewWidth - g.MeasureString(label, heading).Width) / 2, 5);
        DrawArrow(g, 58, 62, 35, 21, .88f, 4, Palette.Visible, 255);
        Outlined(g, "Officer · 80 m", caption, Palette.Text, 90, 48);
    }

    public static void RenderCube(Graphics g, float scale, RadarSnapshot? snapshot, double? yaw, bool preview)
    {
        var cube = snapshot?.Cubes
            .Where(c => c.Status is nameof(CubeStatus.Visible) or nameof(CubeStatus.Opening) &&
                c.Bearing.HasValue && c.DistanceM.HasValue)
            .MinBy(c => c.DistanceM);
        if (!preview && cube is null) return;
        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var own = snapshot is null ? null : OverlayRenderer.Me(snapshot);
        var estimated = !preview && (own is null || own.Ring > 0 || own.AgeMs > snapshot!.FixFreshSeconds * 1000);
        var bearing = preview ? 35 : cube!.Bearing!.Value - (yaw ?? 0);
        var distance = preview ? 87 : cube!.DistanceM!.Value;
        var dz = preview ? 12 * Units.PerMetre : cube!.DzUnits;
        var large = !preview && cube!.IsLarge;
        var phase = Environment.TickCount64 % 2400;
        var color = large ? (phase / 800) switch
        {
            0 => Color.DeepSkyBlue,
            1 => Color.Gold,
            _ => Color.HotPink,
        } : Color.DeepSkyBlue;
        var alpha = estimated ? 190 : 255;
        if (large && phase % 800 >= 600) alpha /= 4;
        var state = g.Save();
        g.TranslateTransform(125, 38);
        g.ScaleTransform(1.6f, 1.6f);
        SpatialArrow(g, 0, 0, SignedBearing(bearing), (dz ?? 0) / Units.PerMetre, distance,
            color, alpha, null);
        g.Restore(state);

        using var font = new Font("Segoe UI", 9, FontStyle.Bold);
        var height = OverlayRenderer.HeightSuffix(dz, estimated);
        var distanceText = $"{(estimated ? "~" : "")}{distance:0} m{height}";
        var distanceY = large ? 89 : 72;
        if (large) Outlined(g, "Large Hidden Cube", font, color, 12, 72, 226);
        Outlined(g, large ? distanceText : $"Cube · {distanceText}", font, color, 12, distanceY, 226);
        if (preview || yaw is null)
            Outlined(g, preview ? "Drag to move" : "North ↑", font, Color.Gainsboro, 12, distanceY + 17, 226);
    }

    private const int EnemyWidth = 272;
    private const int EnemyHeight = 132;

    public static Size MeasureEnemy(float scale) => new((int)(EnemyWidth * scale), (int)(EnemyHeight * scale));

    internal static Lazy<Bitmap> SkillIcon(string name) => new(() =>
    {
        using var stream = typeof(ArrowRenderer).Assembly.GetManifestResourceStream($"skill-icons/{name}.png")
            ?? throw new InvalidOperationException($"The embedded skill icon '{name}' is missing.");
        using var bitmap = new Bitmap(stream);
        return new Bitmap(bitmap);
    });

    private static readonly Lazy<Bitmap> SalvationIcon = SkillIcon("salvation");
    private static readonly Lazy<Bitmap> TenaciousnessIcon = SkillIcon("tenaciousness");
    private static readonly Lazy<Bitmap> HibernationIcon = SkillIcon("hibernation");
    private static readonly Lazy<Bitmap> EvasionStanceIcon = SkillIcon("evasion-stance");
    private static readonly Lazy<Bitmap> BarrierSpellIcon = SkillIcon("barrier-spell");
    private static readonly Lazy<Bitmap> NezekansShieldIcon = SkillIcon("nezekans-shield");

    public static void RenderEnemy(Graphics g, float scale, RadarSnapshot? snapshot, bool preview, bool allMaps)
    {
        var target = snapshot?.SelectedTargetPlayer;
        var protection = preview ? TargetProtection.Salvation : snapshot?.SelectedTargetProtection;
        if (!preview && (snapshot?.SelectedTargetId is not { } id || id == snapshot.SelfId ||
            (target is null && snapshot.SelectedTargetHp is null && protection is null))) return;
        if (!preview && !allMaps && (target?.IsEnemy != true ||
            snapshot?.MapId is not { } map || !RadarCommand.IsRadarMap(map))) return;

        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        OverlayRenderer.DrawPanel(g, EnemyWidth, protection is null ? 72 : EnemyHeight);
        using var title = new Font("Segoe UI", 11, FontStyle.Bold);
        using var number = new Font("Segoe UI", 17, FontStyle.Bold);
        using var detail = new Font("Segoe UI", 9);
        var name = preview ? "Selected target" : target?.Name ?? "Selected target";
        var hp = preview ? "12,450 HP" : snapshot?.SelectedTargetHp is { } value ? $"{value:N0} HP" : "HP unknown";
        using var accent = new SolidBrush(Palette.Visible);
        g.FillRectangle(accent, 8, 14, 3, 43);
        Outlined(g, name, title, Palette.Text, 19, 9, preview ? 158 : 240);
        Outlined(g, hp, number, Palette.Text, 19, 32, 235);
        var status = preview ? "Drag to move" : snapshot?.SelectedTargetDefense switch
        {
            "Block" => "Blocked",
            "Perfect block" => "Perfect block",
            "Parry" => "Parried",
            "Resist" => "Resisted",
            "Miss" => "Missed",
            _ => null
        };
        if (status is not null)
            Outlined(g, status, detail, preview ? Palette.Muted : Palette.Warn, 175, 12, 88);

        if (protection is not { } skill) return;
        var (label, icon) = skill switch
        {
            TargetProtection.Tenaciousness => ("Tenaciousness", TenaciousnessIcon),
            TargetProtection.Hibernation => ("Hibernation", HibernationIcon),
            TargetProtection.EvasionStance => ("Evasion Stance", EvasionStanceIcon),
            TargetProtection.BarrierSpell => ("Barrier Spell", BarrierSpellIcon),
            TargetProtection.NezekansShield => ("Nezekan's Shield", NezekansShieldIcon),
            _ => ("Salvation", SalvationIcon)
        };
        var warning = skill switch
        {
            TargetProtection.EvasionStance => "Evading!",
            TargetProtection.BarrierSpell => "HP protected!",
            TargetProtection.NezekansShield => "Shielded!",
            _ => "Immortal!"
        };
        using var banner = new GraphicsPath();
        banner.AddRoundedRectangle(new RectangleF(8, 70, 256, 54), new SizeF(7, 7));
        using var bannerFill = new SolidBrush(Color.FromArgb(224, 52, 35, 29));
        using var bannerBorder = new Pen(Color.FromArgb(190, Palette.OutOfView));
        g.FillPath(bannerFill, banner);
        g.DrawPath(bannerBorder, banner);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(icon.Value, 15, 77, 40, 40);
        Outlined(g, warning, title, Palette.Opening, 65, 76, 185);
        Outlined(g, label, detail, Palette.Text, 65, 99, 185);
    }

    public static void RenderOfficers(Graphics g, float scale, RadarSnapshot? snapshot, double? yaw,
        bool sortByDistance)
    {
        g.Clear(Color.Transparent);
        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        if (snapshot is null) return;

        var candidates = snapshot.Players
            .Where(p => p.IsEnemy == true && (p.IsXform || PvpRanks.IsOfficer(p.RankCode)) &&
                OverlayRenderer.HasRecentPosition(p) && p.Bearing.HasValue);
        var ordered = sortByDistance
            ? candidates.OrderBy(p => p.DistanceM ?? double.PositiveInfinity)
                .ThenBy(p => p.RankCode ?? uint.MaxValue)
            : candidates.OrderByDescending(p => p.IsXform)
                .ThenBy(p => p.RankCode ?? uint.MaxValue)
                .ThenBy(p => p.DistanceM);
        var officers = ordered.Take(5).ToArray();
        if (officers.Length == 0) return;
        using var nameFont = new Font("Segoe UI", 9, FontStyle.Bold);
        using var detailFont = new Font("Segoe UI", 8, FontStyle.Bold);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var pulse = PlayerColors.Pulse(Environment.TickCount64);
        for (var index = 0; index < officers.Length; index++)
        {
            var officer = officers[index];
            const float x = 58;
            var y = 32 + index * TargetRowHeight;
            var color = PlayerColors.For(officer, pulse, Palette.Text);
            if (officer.DefenseWarning) DefenseShield(g, 23, y);
            var angle = SignedBearing(officer.Bearing!.Value - (yaw ?? 0));
            var alpha = officer.DistanceEstimated || officer.PositionStale ? 185 : 255;
            var glow = officer.IsXform ? pulse : (float?)null;
            if (yaw.HasValue && officer.DzUnits is { } dz && officer.DistanceM is { } distance)
                SpatialArrow(g, x, y, angle, dz / Units.PerMetre, distance, color, alpha, glow);
            else
                DrawArrow(g, x, y, angle, 21, 0.88f, 4, color, alpha, glow);
            const int classIconX = 86;
            var rankIconX = classIconX;
            if (officer.ClassGroup is { } group && group >= 0 && group < OverlayRenderer.ClassIcons.Value.Length)
            {
                g.DrawImage(OverlayRenderer.ClassIcons.Value[group], classIconX, y - ClassIconSize / 2, ClassIconSize, ClassIconSize);
                rankIconX += (int)ClassIconSize + 3;
            }

            var nameX = 134;
            if (OverlayRenderer.RankIcon(officer.RankCode) is { } rankIcon)
            {
                const int rankIconSize = 28;
                g.DrawImage(rankIcon, rankIconX, y - rankIconSize / 2, rankIconSize, rankIconSize);
                nameX = Math.Max(nameX, rankIconX + rankIconSize + 4);
            }
            var rank = officer.RankName ?? PvpRanks.Name(officer.RankCode) ?? "Rank unknown";
            var rankX = nameX;
            if (officer.IsInHide)
            {
                OverlayRenderer.DrawHideIcon(g, nameX, y - 16);
                nameX += 17;
            }
            Outlined(g, officer.Name, nameFont, color, nameX, y - 16, 296 - nameX);
            Outlined(g, rank, detailFont, Color.Gainsboro, rankX, y + 3, 296 - rankX);

            var estimate = officer.DistanceEstimated || officer.PositionStale ? "~" : "";
            var detail = officer.DistanceM is { } metres ? $"{estimate}{metres:0} m" : "Pos. ?";
            var height = officer.DzUnits is { } delta
                ? $"{estimate}{delta / Units.PerMetre:+0.0;-0.0;0.0} m"
                : "Height unknown";
            Outlined(g, $"{detail} · {height}", detailFont, color, 308, y - 15, 106);
            if (yaw is null)
                Outlined(g, "North ↑", detailFont, Color.Gainsboro, 308, y + 3);
            else if (Math.Abs(angle) <= 15)
                Outlined(g, "Ahead", detailFont, color, 308, y + 3);
            else if (Math.Abs(angle) > 90)
                Outlined(g, "Behind", detailFont, color, 308, y + 3);
        }
    }

    private static void DefenseShield(Graphics g, float x, float y)
    {
        using var shield = new GraphicsPath();
        shield.AddLine(x, y - 14, x + 11, y - 10);
        shield.AddBezier(x + 11, y - 10, x + 12, y + 2, x + 8, y + 9, x, y + 14);
        shield.AddBezier(x, y + 14, x - 8, y + 9, x - 12, y + 2, x - 11, y - 10);
        shield.CloseFigure();
        using var fill = new LinearGradientBrush(shield.GetBounds(), Color.Gold, Color.DarkOrange, 90);
        using var outline = new Pen(Color.FromArgb(235, 32, 18, 8), 2.5f) { LineJoin = LineJoin.Round };
        g.FillPath(fill, shield);
        g.DrawPath(outline, shield);
        using var mark = new Pen(outline.Color, 2.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(mark, x, y - 6, x, y + 1);
        using var dot = new SolidBrush(outline.Color);
        g.FillEllipse(dot, x - 1.45f, y + 4, 2.9f, 2.9f);
    }

    private static double SignedBearing(double angle) => ((angle + 180) % 360 + 360) % 360 - 180;

    private static readonly int[][] SpatialFaces =
    [
        [0, 1, 2, 3], [0, 4, 5, 1], [1, 5, 6, 2], [2, 6, 7, 3], [3, 7, 4, 0],
        [8, 9, 10, 11], [8, 12, 9], [9, 12, 10], [10, 12, 11], [11, 12, 8]
    ];

    private static void SpatialArrow(Graphics g, float x, float y, double bearing, double height, double distance,
        Color color, int alpha, float? pulse)
    {
        var yaw = bearing * Math.PI / 180;
        var pitch = Math.Atan2(height, Math.Max(distance, 0.01));
        var forward = new Vector3(
            (float)(Math.Sin(yaw) * Math.Cos(pitch)),
            (float)Math.Sin(pitch),
            (float)(Math.Cos(yaw) * Math.Cos(pitch)));
        var right = new Vector3((float)Math.Cos(yaw), 0, (float)-Math.Sin(yaw));
        var up = Vector3.Cross(forward, right);
        var tail = -forward * 15;
        var neck = forward * 5;
        var tip = forward * 21;
        var vertices = new[]
        {
            tail - right * 3 - up * 3, tail + right * 3 - up * 3,
            tail + right * 3 + up * 3, tail - right * 3 + up * 3,
            neck - right * 3 - up * 3, neck + right * 3 - up * 3,
            neck + right * 3 + up * 3, neck - right * 3 + up * 3,
            neck - right * 9 - up * 7, neck + right * 9 - up * 7,
            neck + right * 9 + up * 7, neck - right * 9 + up * 7, tip
        };

        // The raised viewing angle keeps a level arrow pointing away from the viewer readable.
        const float view = 0.70710678f;
        static float Depth(Vector3 v) => (v.Z - v.Y) * view;
        PointF Project(Vector3 v) => new(x + v.X, y - (v.Y + v.Z) * view);
        var points = vertices.Select(Project).ToArray();
        var polygons = SpatialFaces.OrderByDescending(face => face.Average(i => Depth(vertices[i])))
            .Select(face => (Face: face, Points: face.Select(i => points[i]).ToArray())).ToArray();
        using var silhouette = new Pen(Color.FromArgb(alpha, 8, 12, 16), 2.8f) { LineJoin = LineJoin.Round };
        if (pulse is { } glow)
        {
            using var glowPen = new Pen(Color.FromArgb((int)(115 + glow * 90), color), 4 + glow * 3)
                { LineJoin = LineJoin.Round };
            foreach (var polygon in polygons) g.DrawPolygon(glowPen, polygon.Points);
        }
        foreach (var polygon in polygons) g.DrawPolygon(silhouette, polygon.Points);

        var light = Vector3.Normalize(new Vector3(-0.4f, 1, -0.5f));
        foreach (var (face, polygon) in polygons)
        {
            var normal = Vector3.Normalize(Vector3.Cross(vertices[face[1]] - vertices[face[0]],
                vertices[face[2]] - vertices[face[0]]));
            var brightness = 0.45 + 0.4 * Math.Abs(Vector3.Dot(normal, light));
            var shade = face.Contains(12) ? Lighten(Shade(color, brightness), 0.42) : Shade(color, brightness);
            using var fill = new SolidBrush(Color.FromArgb(alpha, shade));
            g.FillPolygon(fill, polygon);
        }
    }

    public static Size Measure(float scale) => new((int)(Width * scale), (int)(Height * scale));

    public static Size MeasureTargets(float scale) => new((int)(TargetWidth * scale), (int)(TargetHeight * scale));

    public static void Render(Graphics g, float scale, ArrowFrame? f, bool positioning, long nowMs)
    {
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.ScaleTransform(scale, scale);

        if (positioning)
        {
            using var frame = new Pen(Color.FromArgb(200, Palette.Me), 1.5f) { DashStyle = DashStyle.Dash };
            g.DrawRectangle(frame, 1, 1, Width - 2, Height - 2);
            f ??= new ArrowFrame(35, 87, 12, nameof(CubeStatus.Visible), "Preview · drag to move", false);
        }
        if (f is null) return;

        var color = f.Status switch
        {
            "Officer" => Color.Gold,
            nameof(CubeStatus.OutOfView) => Palette.OutOfView,
            _ => Palette.Text,
        };
        var alpha = f.Unsure ? 150 : 255;

        if (f.DistanceM is < HereMetres) Here(g, color, nowMs);
        else if (f.AngleDeg is { } angle) Arrow(g, angle, color, alpha);
        else Unknown(g);

        // distance and height
        if (f.DistanceM is { } d)
        {
            var main = d < HereMetres ? "Here" : $"{d:0} m";
            var height = f.HeightM is { } h && Math.Abs(h) > LevelMetres ? (h > 0 ? $"▲{h:0}" : $"▼{-h:0}") : null;
            using var big = new Font("Segoe UI", 15f, FontStyle.Bold, GraphicsUnit.Point);
            using var mid = new Font("Segoe UI", 10.5f, FontStyle.Bold, GraphicsUnit.Point);
            var mainWidth = g.MeasureString(main, big).Width;
            var heightWidth = height is null ? 0 : g.MeasureString(height, mid).Width;
            var x = Cx - (mainWidth + heightWidth) / 2;
            Outlined(g, main, big, color, x, 136);
            if (height is not null) Outlined(g, height, mid, color, x + mainWidth - 4, 143);
        }
        if (f.Note is { } note)
        {
            using var small = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
            Outlined(g, note, small, f.Unsure || f.AngleDeg is null ? Palette.OutOfView : Palette.Text, Cx - g.MeasureString(note, small).Width / 2, 168);
        }
    }

    private static void Arrow(Graphics g, double angle, Color color, int alpha) =>
        DrawArrow(g, Cx, Cy, angle, Length, Squash, Thickness, color, alpha);

    // Keep the bearing in screen space and use extrusion for depth. Elevation is shown alongside the arrow.
    private static void DrawArrow(Graphics g, float x, float y, double angle, float length, float squash,
        float thickness, Color color, int alpha, float? pulse = null)
    {
        var a = angle * Math.PI / 180;
        var cos = Math.Cos(a);
        var sin = Math.Sin(a);
        PointF Project(double u, double v) => new(
            x + (float)((u * cos + v * sin) * length),
            y - (float)((-u * sin + v * cos) * length * squash));
        var top = Shape.Select(p => Project(p.U, p.V)).ToArray();
        var bottom = top.Select(p => new PointF(p.X, p.Y + thickness)).ToArray();

        // soft shadow below
        using (var shadowPath = new GraphicsPath())
        {
            var rx = length * 1.05f;
            var ry = length * squash * 1.05f;
            shadowPath.AddEllipse(x - rx, y + thickness + 6 - ry, 2 * rx, 2 * ry);
            using var shadow = new PathGradientBrush(shadowPath)
            {
                CenterColor = Color.FromArgb(alpha * 70 / 255, 0, 0, 0),
                SurroundColors = [Color.FromArgb(0, 0, 0, 0)],
            };
            g.FillPath(shadow, shadowPath);
        }

        if (pulse is { } glow)
        {
            using var glowPen = new Pen(Color.FromArgb((int)(105 + 100 * glow), color), 3 + 3 * glow) { LineJoin = LineJoin.Round };
            g.DrawPolygon(glowPen, top);
        }

        // sides: the bottom outline and a quad per edge, all in the dark shade (so drawing order does not matter)
        var side = Color.FromArgb(alpha, Shade(color, 0.45));
        using (var sideBrush = new SolidBrush(side))
        {
            g.FillPolygon(sideBrush, bottom);
            for (var i = 0; i < top.Length; i++)
            {
                var j = (i + 1) % top.Length;
                g.FillPolygon(sideBrush, [top[i], top[j], bottom[j], bottom[i]]);
            }
        }

        // top face: lighter towards the tip
        var tip = top[0];
        var tail = Project(0, -0.89);
        if (Math.Abs(tip.X - tail.X) + Math.Abs(tip.Y - tail.Y) < 1) tail = new PointF(tip.X, tip.Y + 1);
        using (var face = new LinearGradientBrush(tail, tip, Color.FromArgb(alpha, color), Color.FromArgb(alpha, Lighten(color, 0.45))))
            g.FillPolygon(face, top);
        using var outline = new Pen(Color.FromArgb(alpha, Shade(color, 0.3)), 1.4f) { LineJoin = LineJoin.Round };
        g.DrawPolygon(outline, top);
    }

    /// <summary>At the cube: a pulsing ring.</summary>
    private static void Here(Graphics g, Color color, long nowMs)
    {
        var phase = nowMs % 1200 / 1200f;
        for (var k = 0; k < 2; k++)
        {
            var p = (phase + k * 0.5f) % 1f;
            var r = 14 + p * 40;
            using var ring = new Pen(Color.FromArgb((int)(230 * (1 - p)), color), 3);
            g.DrawEllipse(ring, Cx - r, Cy - r * Squash, 2 * r, 2 * r * Squash);
        }
    }

    /// <summary>No camera direction: a grey ring with a question mark instead of a direction that could be wrong.</summary>
    private static void Unknown(Graphics g)
    {
        using var ring = new Pen(Color.FromArgb(200, Palette.Muted), 3);
        g.DrawEllipse(ring, Cx - 26, Cy - 26, 52, 52);
        using var font = new Font("Segoe UI", 18f, FontStyle.Bold, GraphicsUnit.Point);
        Outlined(g, "?", font, Palette.Muted, Cx - g.MeasureString("?", font).Width / 2, Cy - 20);
    }

    /// <summary>Text with a dark outline, readable on any background.</summary>
    private static void Outlined(Graphics g, string text, Font font, Color color, float x, float y, float? width = null)
    {
        using var path = new GraphicsPath();
        var emSize = g.DpiY * font.SizeInPoints / 72;
        using var format = StringFormat.GenericTypographic;
        if (width is { } maxWidth)
        {
            format.FormatFlags |= StringFormatFlags.NoWrap;
            format.Trimming = StringTrimming.EllipsisCharacter;
            path.AddString(text, font.FontFamily, (int)font.Style, emSize,
                new RectangleF(x, y, maxWidth, emSize * 1.7f), format);
        }
        else
            path.AddString(text, font.FontFamily, (int)font.Style, emSize, new PointF(x, y), format);
        using var outline = new Pen(Color.FromArgb(210, 8, 12, 16), 3.5f) { LineJoin = LineJoin.Round };
        g.DrawPath(outline, path);
        using var fill = new SolidBrush(color);
        g.FillPath(fill, path);
    }

    private static Color Shade(Color c, double f) => Color.FromArgb((int)(c.R * f), (int)(c.G * f), (int)(c.B * f));

    private static Color Lighten(Color c, double f) =>
        Color.FromArgb(c.R + (int)((255 - c.R) * f), c.G + (int)((255 - c.G) * f), c.B + (int)((255 - c.B) * f));

    /// <summary>Frames as PNGs side by side (for checking the look without a game).</summary>
    public static void SavePng(string path, IReadOnlyList<ArrowFrame?> frames, float scale = 1.5f)
    {
        var size = Measure(scale);
        using var sheet = new Bitmap(size.Width * frames.Count, size.Height);
        using var sg = Graphics.FromImage(sheet);
        sg.Clear(Color.FromArgb(70, 84, 72)); // a game-ish background
        for (var i = 0; i < frames.Count; i++)
        {
            using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) Render(g, scale, frames[i], positioning: false, nowMs: 300);
            sg.DrawImage(bmp, i * size.Width, 0);
        }
        sheet.Save(path, ImageFormat.Png);
    }
}
