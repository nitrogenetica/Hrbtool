using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Hrbtool.Core.Protocol;
using Hrbtool.Core.Radar;

namespace Hrbtool.Cli;

internal sealed class BuffOverlayWindow : Form
{
    private const int TileSize = 64, Gap = 4;
    private const int ExtendedStyle = -20, TransparentStyle = 0x20;
    private const int WmNcHitTest = 0x84, WmMouseActivate = 0x21, WmEnterSizeMove = 0x231, WmExitSizeMove = 0x232;
    private const int HtCaption = 2, MaNoActivate = 3;
    private static readonly Dictionary<PlayerEffectKind, Lazy<Bitmap>> Icons = new()
    {
        [PlayerEffectKind.Salvation] = ArrowRenderer.SkillIcon("salvation"),
        [PlayerEffectKind.Tenaciousness] = ArrowRenderer.SkillIcon("tenaciousness"),
        [PlayerEffectKind.Hibernation] = ArrowRenderer.SkillIcon("hibernation"),
        [PlayerEffectKind.EvasionStance] = ArrowRenderer.SkillIcon("evasion-stance"),
        [PlayerEffectKind.BarrierSpell] = ArrowRenderer.SkillIcon("barrier-spell"),
        [PlayerEffectKind.NezekansShield] = ArrowRenderer.SkillIcon("nezekans-shield")
    };
    private static readonly Dictionary<uint, Lazy<Bitmap>> EffectIcons = new()
    {
        [3015] = ArrowRenderer.SkillIcon("effect-3015"), // Dodge (verified source skill 17000100)
        [20100] = ArrowRenderer.SkillIcon("effect-20100"), // Abyss Tier Rewards
        [20111011] = ArrowRenderer.SkillIcon("effect-20111011"), // Life Potion
        [20112011] = ArrowRenderer.SkillIcon("effect-20112011"), // Mana Potion
        [21634091] = ArrowRenderer.SkillIcon("effect-21634091"), // Dark Dragon's Seafood Pasta
        [22101031] = ArrowRenderer.SkillIcon("effect-22101031"), // Speed Scroll
        [22101041] = ArrowRenderer.SkillIcon("effect-22101041"), // Superior Speed Scroll
        [22101051] = ArrowRenderer.SkillIcon("effect-22101051"), // Courage Scroll
        [22101061] = ArrowRenderer.SkillIcon("effect-22101061"), // Superior Courage Scroll
        [22104011] = ArrowRenderer.SkillIcon("effect-22104011"), // Battle Enhance Scroll
        [22104021] = ArrowRenderer.SkillIcon("effect-22104021"), // Benediction Scroll
        [22104031] = ArrowRenderer.SkillIcon("effect-22104031"), // Superior Benediction Scroll
        [22121011] = ArrowRenderer.SkillIcon("effect-22121011"), // Status Effect Resist Scroll
        [23101011] = ArrowRenderer.SkillIcon("effect-23101011")  // Seed of Detection
    };
    private static readonly Dictionary<string, Lazy<Bitmap>> ControlIcons = new()
    {
        ["Seal"] = ArrowRenderer.SkillIcon("cc-seal"),
        ["Silence"] = ArrowRenderer.SkillIcon("cc-silence"),
        ["Petrify"] = ArrowRenderer.SkillIcon("cc-petrify")
    };
    private static readonly Dictionary<uint, Bitmap?> ClassSkillIcons = new();

    private readonly RadarSettings _settings;
    private readonly bool _controlWarnings;
    private (uint EffectId, PlayerEffectKind? Kind, uint SkillId, bool IsToggle, long? Seconds)[] _previous = [];
    private float _previousScale;
    private int _previousColumns;
    private bool _positioning;
    private bool _moving;

    public BuffOverlayWindow(RadarSettings settings, bool controlWarnings = false)
    {
        _settings = settings;
        _controlWarnings = controlWarnings;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Text = controlWarnings ? "Hrbtool Control Effects" : "Hrbtool Buffs";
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

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WmNcHitTest when _positioning:
                m.Result = HtCaption;
                return;
            case WmMouseActivate:
                m.Result = MaNoActivate;
                return;
            case WmEnterSizeMove:
                _moving = true;
                break;
            case WmExitSizeMove when _moving:
                _moving = false;
                if (_controlWarnings)
                {
                    _settings.ControlOverlayX = Left;
                    _settings.ControlOverlayY = Top;
                }
                else
                {
                    _settings.BuffOverlayX = Left;
                    _settings.BuffOverlayY = Top;
                }
                _settings.Save();
                break;
        }
        base.WndProc(ref m);
    }

    public void RefreshFrame(RadarSnapshot snapshot, Rectangle anchor, float scale, bool positioning)
    {
        if (_controlWarnings && !snapshot.OwnBuffs.Any(buff => PlayerControlEffects.Name(buff.EffectId) is not null))
        {
            if (Visible) Hide();
            return;
        }
        if (_moving) return;
        if (positioning != _positioning)
        {
            var style = GetWindowLong(Handle, ExtendedStyle);
            _positioning = positioning;
            SetWindowLong(Handle, ExtendedStyle, positioning ? style & ~TransparentStyle : style | TransparentStyle);
        }

        var storedX = _controlWarnings ? _settings.ControlOverlayX : _settings.BuffOverlayX;
        var storedY = _controlWarnings ? _settings.ControlOverlayY : _settings.BuffOverlayY;
        Point? saved = storedX is { } savedX && storedY is { } savedY
            ? new Point(savedX, savedY) : null;
        var savedScreen = saved is { } point ? Screen.AllScreens.FirstOrDefault(screen => screen.Bounds.Contains(point)) : null;
        var area = (savedScreen ?? Screen.FromRectangle(anchor)).WorkingArea;
        var buffs = snapshot.OwnBuffs
            .Where(buff => (PlayerControlEffects.Name(buff.EffectId) is not null) == _controlWarnings)
            .Select(buff => (buff.EffectId, buff.Kind, buff.SkillId, buff.IsToggle,
                Seconds: buff.IsToggle ? null : (buff.ExpiresAtMs - snapshot.NowMs + 999) / 1000))
            .ToArray();
        var count = buffs.Length;
        var tileWidth = _controlWarnings ? 84 : TileSize;
        var columns = Math.Clamp((int)(area.Width / scale + Gap) / (tileWidth + Gap), 1, Math.Max(1, count));
        var rows = Math.Max(1, (count + columns - 1) / columns);
        var width = count == 0 ? 216 : columns * (tileWidth + Gap) - Gap;
        var height = rows * (TileSize + Gap) - Gap;
        scale = Math.Min(scale, Math.Min((float)area.Width / width, (float)area.Height / height));
        var size = new Size((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale));
        var gap = (int)Math.Ceiling(Gap * scale);
        var above = anchor.Top - size.Height - gap;
        var below = anchor.Bottom + gap;
        var defaultY = above >= area.Top || below + size.Height > area.Bottom ? above : below;
        var controlX = anchor.Right + gap + size.Width <= area.Right
            ? anchor.Right + gap : anchor.Left - size.Width - gap;
        var defaultPosition = _controlWarnings ? new Point(controlX, anchor.Top) : new Point(anchor.Left, defaultY);
        var desired = savedScreen is null ? defaultPosition : saved.GetValueOrDefault();
        var location = new Point(Math.Clamp(desired.X, area.Left, area.Right - size.Width),
            Math.Clamp(desired.Y, area.Top, area.Bottom - size.Height));
        if (Visible && scale == _previousScale && columns == _previousColumns &&
            buffs.AsSpan().SequenceEqual(_previous))
        {
            if (Location != location) Location = location;
            return;
        }
        _previous = buffs;
        _previousScale = scale;
        _previousColumns = columns;

        using var frame = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(frame);
        g.ScaleTransform(scale, scale);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var shade = new SolidBrush(Color.FromArgb(185, 12, 16, 23));
        using var border = new Pen(_controlWarnings ? Palette.Warn : Palette.Me);
        using var timerFont = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
        using var labelFont = new Font("Segoe UI", 10, FontStyle.Bold, GraphicsUnit.Pixel);
        using var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        if (buffs.Length == 0)
        {
            OverlayRenderer.DrawPanel(g, width, TileSize);
            using var emptyFont = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString("No detected buffs",
                emptyFont, Brushes.White, new RectangleF(0, 0, width, TileSize), centered);
        }
        for (var i = 0; i < buffs.Length; i++)
        {
            var (id, kind, skillId, isToggle, seconds) = buffs[i];
            var x = i % columns * (tileWidth + Gap);
            var y = i / columns * (TileSize + Gap);
            var control = PlayerControlEffects.Name(id);
            if (control is not null)
            {
                g.FillRectangle(shade, x, y, tileWidth, TileSize);
                if (ControlIcons.TryGetValue(control, out var controlIcon))
                    g.DrawImage(controlIcon.Value, x + (tileWidth - 36) / 2, y + 13, 36, 36);
                g.DrawString(control, labelFont, Brushes.White, new RectangleF(x, y, tileWidth, 15), centered);
            }
            else if (kind == PlayerEffectKind.Transform)
            {
                g.FillRectangle(shade, x, y, TileSize, TileSize);
                DrawTransformIcon(g, x, y);
                g.DrawString("XFORM", labelFont, Brushes.White, new RectangleF(x, y + 31, TileSize, 12), centered);
            }
            else if (EffectIcons.TryGetValue(id, out var icon) ||
                kind is { } known && Icons.TryGetValue(known, out icon))
                g.DrawImage(icon.Value, x, y, TileSize, TileSize);
            // The Templar Defiance specialization uses a short source skill ID (1226212).
            else if ((FindClassSkillIcon(skillId == 1226212 ? 12260000 : skillId) ?? FindClassSkillIcon(id / 10)) is { } skillIcon)
                g.DrawImage(skillIcon, x, y, TileSize, TileSize);
            else
            {
                g.FillRectangle(shade, x, y, TileSize, TileSize);
                var label = kind?.ToString() ?? $"#{id}";
                g.DrawString(label, labelFont, Brushes.White, new RectangleF(x, y + 2, TileSize, 20), centered);
            }
            g.DrawRectangle(border, x + .5f, y + .5f, tileWidth - 1, TileSize - 1);
            if (!isToggle)
            {
                g.FillRectangle(shade, x + 1, y + 43, tileWidth - 2, 20);
                g.DrawString(FormatTime(seconds), timerFont, Brushes.White, new RectangleF(x, y + 43, tileWidth, 20), centered);
            }
        }

        OverlayWindow.PresentLayeredFrame(Handle, frame, location);
        if (!Visible) Show();
    }

    private static void DrawTransformIcon(Graphics g, int x, int y)
    {
        using var arrow = new Pen(Color.Gold, 2);
        var centerX = x + TileSize / 2;
        var centerY = y + 18;
        foreach (var (dx, dy) in new[] { (-1, -1), (-1, 1), (1, -1), (1, 1) })
        {
            var tipX = centerX + dx * 11;
            var tipY = centerY + dy * 11;
            g.DrawLine(arrow, centerX + dx * 4, centerY + dy * 4, tipX, tipY);
            g.DrawLine(arrow, tipX - dx * 6, tipY, tipX, tipY);
            g.DrawLine(arrow, tipX, tipY - dy * 6, tipX, tipY);
        }
    }

    private static Bitmap? FindClassSkillIcon(uint skillId)
    {
        if (skillId is < 10_000_000 or >= 19_000_000) return null;
        if (ClassSkillIcons.TryGetValue(skillId, out var cached)) return cached;

        using var resource = typeof(BuffOverlayWindow).Assembly.GetManifestResourceStream("skill-icons/skill-catalog.zip")
            ?? throw new InvalidOperationException("The embedded class skill icon catalog is missing.");
        using var catalog = new ZipArchive(resource, ZipArchiveMode.Read);
        var familyId = skillId / 10_000 * 10_000;
        var entry = catalog.GetEntry($"{skillId}.png") ?? catalog.GetEntry($"{familyId}.png");
        Bitmap? icon = null;
        if (entry is not null)
        {
            using var png = entry.Open();
            using var buffer = new MemoryStream();
            png.CopyTo(buffer);
            buffer.Position = 0;
            using var image = new Bitmap(buffer);
            icon = new Bitmap(image);
        }
        ClassSkillIcons.Add(skillId, icon);
        return icon;
    }

    private static string FormatTime(long? seconds) => seconds switch
    {
        null => "∞",
        >= 86_400 => $"{(seconds.Value + 86_399) / 86_400}d",
        >= 3_600 => $"{seconds.Value / 3_600}h",
        _ => $"{seconds.Value / 60}:{seconds.Value % 60:00}"
    };

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
