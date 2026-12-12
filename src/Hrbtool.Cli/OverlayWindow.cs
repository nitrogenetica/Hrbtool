using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Hrbtool.Core.Radar;
using Hrbtool.Core.Update;

namespace Hrbtool.Cli;

internal enum OverlayMapState { Unknown, Allowed, Ludra, Blocked }

/// <summary>
/// Small always-on-top mini radar over the game: north up, we in the middle, live cubes with distance and height, our
/// recent trail. It never takes focus and can be dragged with the mouse whenever it is visible (position saved on
/// release); the mouse wheel zooms. It is available on supported maps and hides while AION 2 is not the foreground window and,
/// optionally, while the mouse cursor is visible (menus / UI mode: in the world the game hides the cursor), also when
/// the cursor is over it, so it never covers a menu. A cursor that comes out while Alt is held (AION 2 shows it then)
/// does not count as a menu as long as Alt stays down; this needs admin rights, see <see cref="Elevation"/>. While the
/// settings window is open it stays visible on supported maps, so it can be moved and zoomed then. Only Windows window/cursor/key state is
/// read, nothing from the game itself.
/// Ctrl+Shift+F10 switches it off/on, Ctrl+Shift+F11 opens/closes the settings, Ctrl+Shift+F12 cycles the range.
/// Nothing can draw over exclusive fullscreen.
/// </summary>
internal sealed class OverlayWindow : Form
{
    private const int WsExLayered = 0x80000, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000, WsExTopmost = 0x8;
    private const int WmNcHitTest = 0x84, WmMouseActivate = 0x21, WmExitSizeMove = 0x232, HtCaption = 2, MaNoActivate = 3;
    private const int CursorShowing = 0x1, VkMenu = 0x12;
    private const byte AcSrcAlpha = 0x1;
    private const int UlwAlpha = 0x2;
    private static readonly IntPtr HwndTopmost = new(-1);
    public static readonly int[] Ranges = [60, 120, 250, 500];

    private readonly Func<RadarSnapshot> _snapshot;
    private readonly Func<OverlayMapState> _mapState;
    private readonly RadarSettings _settings;
    private readonly OverlayActions _actions;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
    private SettingsForm? _settingsForm;
    private RadarSnapshot? _last;
    private int _ticks;
    private bool _moving;
    private int[] _gamePids = [];
    private long _gamePidsAt = -10_000;
    private long _cursorShownSince = -1;
    private bool _cursorByAlt;
    private NotifyIcon? _tray;
    private ToolStripMenuItem? _updateItem;
    private readonly List<(ToolStripMenuItem Item, string Mode)> _modeItems = [];
    private readonly MinimapHeading _heading;
    private readonly ArrowWindow _arrow;
    private readonly ArrowWindow _cubeArrow;
    private readonly ArrowWindow _enemyStats;
    private readonly CombatPopupWindow _combatPopup;
    private readonly BuffOverlayWindow _buffOverlay;
    private readonly BuffOverlayWindow _controlOverlay;
    private readonly SpawnGridOverlay _spawnGridOverlay;
    private readonly LudraFloorOverlay _ludraFloorOverlay = new();
    private readonly Func<SpawnGridView?> _readSpawnGrid;
    private bool _controlAllowed;

    /// <summary>Display modes as stored in <see cref="RadarSettings.OverlayMode"/>, with their display labels.</summary>
    public static readonly (string Value, string Text)[] Modes =
        [("radar", "Mini-Radar"), ("arrow", "Arrow above your character"), ("both", "Radar and arrow")];

    public OverlayWindow(Func<RadarSnapshot> snapshot, Func<OverlayMapState> mapState, RadarSettings settings, OverlayActions actions,
        Func<SpawnGridView?> readSpawnGrid)
    {
        _readSpawnGrid = readSpawnGrid;
        _spawnGridOverlay = new SpawnGridOverlay(settings);
        _snapshot = snapshot;
        _mapState = mapState;
        _settings = settings;
        _actions = actions;
        _heading = new MinimapHeading(settings);
        _arrow = new ArrowWindow(settings, _heading, () => _last);
        _cubeArrow = new ArrowWindow(settings, _heading, () => _last, IndicatorKind.Cube);
        _enemyStats = new ArrowWindow(settings, _heading, () => _last, IndicatorKind.Enemy);
        _ = _arrow.Handle;
        _ = _cubeArrow.Handle;
        _ = _enemyStats.Handle;
        _combatPopup = new CombatPopupWindow(settings, _heading.GameClientRect);
        _buffOverlay = new BuffOverlayWindow(settings);
        _controlOverlay = new BuffOverlayWindow(settings, controlWarnings: true);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Palette.Background;
        DoubleBuffered = true;
        Text = "Hrbtool Overlay";
        ApplySettings();
        var p = new Point(settings.OverlayX ?? 0, settings.OverlayY ?? 0);
        Location = settings.OverlayX is not null && OnSomeScreen(p) ? p : DefaultLocation();
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    /// <summary>Runs the overlay on its own UI thread; returns once the window exists.</summary>
    public static OverlayWindow Start(Func<RadarSnapshot> snapshot, Func<OverlayMapState> mapState, RadarSettings settings, OverlayActions actions,
        Func<SpawnGridView?> readSpawnGrid)
    {
        OverlayWindow? window = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            window = new OverlayWindow(snapshot, mapState, settings, actions, readSpawnGrid);
            _ = window.Handle; // the handle must exist for calls from other threads, also while hidden
            ready.Set();
            Application.Run(new ApplicationContext());
        }) { IsBackground = true, Name = "overlay" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return window!;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExLayered | WsExToolWindow | WsExNoActivate | WsExTopmost;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WmNcHitTest:
                var screen = new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16)));
                var client = PointToClient(screen);
                if (OverlayRenderer.SettingsRect(RenderScale).Contains(client) ||
                    OverlayRenderer.DashboardRect(RenderScale).Contains(client) ||
                    OverlayRenderer.RankPopupRect(RenderScale).Contains(client) || OverlayRenderer.TargetStatsRect(RenderScale).Contains(client) || OverlayRenderer.OfficersRect(RenderScale).Contains(client) ||
                    OverlayRenderer.PlayerListRect(RenderScale).Contains(client) || OverlayRenderer.BuffsRect(RenderScale).Contains(client) ||
                    (UpdateAvailable && OverlayRenderer.UpdateRect(RenderScale).Contains(client)))
                {
                    m.Result = 1; // HTCLIENT: toolbar buttons get the click
                    return;
                }
                m.Result = HtCaption; // everything else is a drag handle; Windows moves it
                _moving = (MouseButtons & MouseButtons.Left) != 0;
                return;
            case WmMouseActivate:
                m.Result = MaNoActivate; // clicking it never takes the focus from the game
                return;
            case WmExitSizeMove:
                _moving = false;
                _settings.OverlayX = Left;
                _settings.OverlayY = Top;
                _settings.Save();
                break;
        }
        base.WndProc(ref m);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && UpdateAvailable && OverlayRenderer.UpdateRect(RenderScale).Contains(e.Location))
        {
            OpenSettings(showUpdates: true);
            return;
        }
        if (e.Button == MouseButtons.Left && OverlayRenderer.SettingsRect(RenderScale).Contains(e.Location)) OpenSettings();
        if (e.Button == MouseButtons.Left && OverlayRenderer.DashboardRect(RenderScale).Contains(e.Location)) _actions.OpenWeb();
        if (e.Button == MouseButtons.Left && OverlayRenderer.RankPopupRect(RenderScale).Contains(e.Location))
        {
            _settings.ShowRankPointPopups = !_settings.ShowRankPointPopups;
            _settings.Save();
            if (_settingsForm is { IsDisposed: false })
                _settingsForm.RankPopupChanged(_settings.ShowRankPointPopups);
            ApplySettings();
        }
        if (e.Button == MouseButtons.Left && OverlayRenderer.TargetStatsRect(RenderScale).Contains(e.Location))
        {
            _settings.TargetHpEnabled = !_settings.TargetHpEnabled;
            _settings.Save();
            if (_settingsForm is { IsDisposed: false })
                _settingsForm.TargetStatsChanged(_settings.TargetHpEnabled);
            ApplySettings();
        }
        if (e.Button == MouseButtons.Left && OverlayRenderer.OfficersRect(RenderScale).Contains(e.Location))
        {
            _settings.ShowOnlyOfficers = !_settings.ShowOnlyOfficers;
            _settings.Save();
            Redraw();
        }
        if (e.Button == MouseButtons.Left && OverlayRenderer.PlayerListRect(RenderScale).Contains(e.Location))
        {
            _settings.ShowPlayerList = !_settings.ShowPlayerList;
            _settings.Save();
            if (_settingsForm is { IsDisposed: false })
                _settingsForm.PlayerListVisibilityChanged(_settings.ShowPlayerList);
            ApplySettings();
        }
        if (e.Button == MouseButtons.Left && OverlayRenderer.BuffsRect(RenderScale).Contains(e.Location))
        {
            _settings.ShowBuffOverlay = !_settings.ShowBuffOverlay;
            _settings.Save();
            if (_settingsForm is { IsDisposed: false })
                _settingsForm.BuffOverlayChanged(_settings.ShowBuffOverlay);
            Redraw();
            RefreshBuffOverlay();
        }
        base.OnMouseClick(e);
    }

    private bool PlayerListVisible => _settings.ShowEnemies && _settings.ShowPlayerList;
    private int FooterRows => OverlayRenderer.FooterRows(_settings.ShowRankPoints, _settings.ShowRankPointsToday, _settings.ShowCombatToday);

    /// <summary>Overlay scale: screen DPI times the user's size setting.</summary>
    private float RenderScale => DeviceDpi / 96f * Math.Clamp(_settings.OverlayScalePct, 50, 250) / 100f;

    /// <summary>Re-reads size and opacity (called after every change in the settings window).</summary>
    public void ApplySettings()
    {
        Size = OverlayRenderer.Measure(RenderScale, PlayerListVisible, FooterRows);
        foreach (var (item, mode) in _modeItems) item.Checked = mode == _settings.OverlayMode;
        if (IsHandleCreated) UpdateVisibility(); // not from the constructor: the window is not placed yet
        if (_arrow.Visible) _arrow.ApplySettings();
        if (_cubeArrow.Visible) _cubeArrow.ApplySettings();
        if (_enemyStats.Visible) _enemyStats.ApplySettings();
        if (IsHandleCreated) RefreshBuffOverlay();
        Redraw();
    }

    /// <summary>Radar, arrow or both (tray menu and settings).</summary>
    public void SetMode(string mode) => Ui(() =>
    {
        _settings.OverlayMode = mode;
        _settings.Save();
        ApplySettings();
    });

    /// <summary>
    /// Paints the overlay into a bitmap and hands it to Windows with per-pixel alpha (UpdateLayeredWindow), so the radar
    /// and the enemy list below it each get their own opacity. A window updated this way does not use WM_PAINT.
    /// </summary>
    private void Redraw()
    {
        var size = ClientSize;
        if (!IsHandleCreated || size.Width <= 0 || size.Height <= 0) return;
        using var frame = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(frame))
            OverlayRenderer.Render(g, size, _last, RenderScale, _settings.OverlayRangeM,
                _settings.ShowEnemies, _settings.ShowOnlyOfficers, _settings.ShowRankPoints, _settings.ShowPlayerList,
                _settings.ShowRankPointsToday, _settings.ShowCombatToday, _settings.ShowRankPointPopups, _settings.TargetHpEnabled,
                UpdateAvailable, _heading.Current?.YawDeg, _settings.RotateRadarWithCamera, _settings.ShowBuffOverlay);
        OverlayRenderer.ApplyOpacity(frame, RenderScale, Math.Clamp(_settings.OverlayOpacityPct, 40, 100),
            Math.Clamp(_settings.OverlayListOpacityPct ?? _settings.OverlayOpacityPct, 40, 100), PlayerListVisible);
        PresentLayeredFrame(Handle, frame);
    }

    internal static void PresentLayeredFrame(IntPtr handle, Bitmap frame, Point? location = null)
    {
        var size = frame.Size;
        var bitmap = frame.GetHbitmap(Color.FromArgb(0)); // premultiplied alpha, as UpdateLayeredWindow needs it
        var dc = CreateCompatibleDC(IntPtr.Zero);
        var old = SelectObject(dc, bitmap);
        try
        {
            var source = Point.Empty;
            var blend = new BlendFunction { SourceConstantAlpha = 255, AlphaFormat = AcSrcAlpha };
            if (location is { } destination)
                UpdateLayeredWindow(handle, IntPtr.Zero, ref destination, ref size, dc, ref source, 0, ref blend, UlwAlpha);
            else
                UpdateLayeredWindow(handle, IntPtr.Zero, IntPtr.Zero, ref size, dc, ref source, 0, ref blend, UlwAlpha);
        }
        finally
        {
            SelectObject(dc, old);
            DeleteDC(dc);
            DeleteObject(bitmap);
        }
    }

    private bool UpdateAvailable => _actions.Updater?.Available is not null;

    public void OpenSettings(bool showUpdates = false) => Ui(() =>
    {
        if (_settingsForm is { IsDisposed: false })
        {
            if (showUpdates) _settingsForm.ShowUpdates();
            _settingsForm.Activate();
            return;
        }
        _settingsForm = new SettingsForm(_settings, _actions with { ResetCombatPopup = _combatPopup.ResetPosition },
            ApplySettings, ResetPosition, ConfirmUpdate, _heading, _arrow.ResetPosition, _cubeArrow.ResetPosition, _enemyStats.ResetPosition);
        _settingsForm.FormClosed += (_, _) => UpdateVisibility(); // the arrow stops being draggable at once
        if (showUpdates) _settingsForm.ShowUpdates();
        _settingsForm.Show();
        UpdateVisibility();
    });

    /// <summary>Ctrl+Shift+F11: settings open (overlay visible to move and zoom it) or closed again.</summary>
    public void ToggleSettings() => Ui(() =>
    {
        if (SettingsOpen) _settingsForm!.Close();
        else OpenSettings();
    });

    private bool SettingsOpen => _settingsForm is { IsDisposed: false, Visible: true };

    private void ResetPosition()
    {
        Location = DefaultLocation();
        _settings.OverlayX = _settings.OverlayY = null;
        _settings.Save();
    }

    private Point DefaultLocation()
    {
        var screen = Screen.PrimaryScreen!.WorkingArea;
        return new Point(screen.Right - Width - (int)(24 * RenderScale), screen.Top + (int)(300 * RenderScale));
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        var i = Math.Max(0, Array.IndexOf(Ranges, _settings.OverlayRangeM));
        i = Math.Clamp(i + (e.Delta > 0 ? -1 : 1), 0, Ranges.Length - 1); // wheel up = zoom in
        _settings.OverlayRangeM = Ranges[i];
        _settings.Save();
        if (_settingsForm is { IsDisposed: false })
            _settingsForm.RangeChanged(_settings.OverlayRangeM);
        Redraw();
    }

    /// <summary>Ctrl+Shift+F10: the user's on/off switch (auto-hiding works on top of it).</summary>
    public void ToggleVisible() => Ui(() =>
    {
        var map = _mapState();
        _settings.OverlayVisible = !_settings.OverlayVisible;
        _settings.Save();
        Console.WriteLine($"Overlay switch: {(_settings.OverlayVisible ? "on" : "off")} · map {map.ToString().ToLowerInvariant()}");
        UpdateVisibility();
    });

    public void CycleRange() => Ui(() =>
    {
        var i = Array.IndexOf(Ranges, _settings.OverlayRangeM);
        _settings.OverlayRangeM = Ranges[(i + 1) % Ranges.Length];
        _settings.Save();
        if (_settingsForm is { IsDisposed: false })
            _settingsForm.RangeChanged(_settings.OverlayRangeM);
        Redraw();
    });

    public void Shutdown() => Ui(() =>
    {
        if (_tray is not null)
        {
            _tray.Visible = false; // otherwise a dead icon stays in the tray until the mouse passes over it
            _tray.Dispose();
        }
        _heading.Dispose();
        _arrow.Close();
        _cubeArrow.Close();
        _enemyStats.Close();
        _combatPopup.Dispose();
        _buffOverlay.Dispose();
        _controlOverlay.Dispose();
        _spawnGridOverlay.Dispose();
        _ludraFloorOverlay.Dispose();
        Close();
        Application.ExitThread();
    });

    /// <summary>Tray icon with a menu: overlay on/off, range, web view, quit; and an update entry once one is found.</summary>
    public void ShowTray() => Ui(() =>
    {
        var menu = new ContextMenuStrip();
        _updateItem = new ToolStripMenuItem { Visible = false, Font = new Font(menu.Font, FontStyle.Bold) };
        _updateItem.Click += (_, _) => ConfirmUpdate();
        menu.Items.Add(_updateItem);
        menu.Items.Add("Settings … (Ctrl+Shift+F11)", null, (_, _) => OpenSettings());
        var overlayItem = new ToolStripMenuItem("Show overlay (Ctrl+Shift+F10)");
        overlayItem.Click += (_, _) => ToggleVisible();
        menu.Opening += (_, _) =>
        {
            var map = _mapState();
            overlayItem.Checked = _settings.OverlayVisible;
            overlayItem.ToolTipText = map switch
            {
                OverlayMapState.Unknown => "Waiting for map identification.",
                OverlayMapState.Ludra => "Show or hide Ludra Bingo.",
                OverlayMapState.Blocked => "The current map is outside the supported zones.",
                _ => "Show or hide the overlay.",
            };
        };
        menu.Items.Add(overlayItem);
        menu.Items.Add("Change zoom (Ctrl+Shift+F12)", null, (_, _) => CycleRange());
        menu.Items.Add("Open captures folder", null, (_, _) => _actions.OpenCaptures());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => _actions.Quit());
        _tray = new NotifyIcon
        {
            Icon = AppIcon(),
            Text = "Hrbtool",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => OpenSettings();
        _tray.BalloonTipClicked += (_, _) => ConfirmUpdate();
        if (_actions.Updater is { } updater) updater.Found += OnUpdateFound;
    });

    /// <summary>A newer version exists: tray entry plus a one-time notification (it never takes the focus).</summary>
    private void OnUpdateFound(ReleaseInfo release) => Ui(() =>
    {
        if (_tray is null || _updateItem is null) return;
        var version = release.Version.ToString(3);
        _updateItem.Text = release.Installable ? $"Install update {version} …" : $"Download version {version} …";
        _updateItem.Visible = true;
        _tray.ShowBalloonTip(10_000, "Hrbtool", $"Version {version} is available. Click here to update.", ToolTipIcon.Info);
    });

    /// <summary>Asks before installing the available update; without a verifiable exe it offers the release page.</summary>
    public void ConfirmUpdate() => Ui(async () =>
    {
        if (_actions.Updater is not { Available: { } release, Installing: false } updater) return;
        var version = release.Version.ToString(3);
        // The settings window is topmost: an unowned message box could open hidden behind it.
        var owner = SettingsOpen ? _settingsForm : null;
        DialogResult Ask(string text, MessageBoxIcon icon) => MessageBox.Show(owner, text, "Hrbtool – Update", MessageBoxButtons.YesNo, icon);

        if (!release.Installable)
        {
            if (Ask($"Hrbtool {version} is available for manual installation.\n\nOpen the release page?",
                    MessageBoxIcon.Information) == DialogResult.Yes)
                updater.OpenPage();
            return;
        }
        if (Ask($"Hrbtool {version} is available. You have {Updater.Current.ToString(3)} installed.\n\n" +
                "Download and install now? Hrbtool will restart with your current settings and data.",
                MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        _tray?.ShowBalloonTip(5_000, "Hrbtool", $"Downloading version {version} …", ToolTipIcon.Info);
        if (await updater.InstallAsync() is { } error
            && Ask($"Could not install the update:\n\n{error}\n\nOpen the release page to download it manually?",
                MessageBoxIcon.Warning) == DialogResult.Yes)
            updater.OpenPage();
    });

    /// <summary>The program icon (assets/hrbtool.ico, compiled into the exe); a drawn glyph if that fails.</summary>
    public static Icon AppIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && Icon.ExtractAssociatedIcon(exe) is { } icon) return icon;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
        }
        return TrayGlyph();
    }

    /// <summary>A small radar glyph: rings and a green cube.</summary>
    private static Icon TrayGlyph()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bg = new SolidBrush(Palette.Background);
            g.FillEllipse(bg, 0, 0, 31, 31);
            using var ring = new Pen(Palette.Me, 2);
            g.DrawEllipse(ring, 2, 2, 27, 27);
            g.DrawEllipse(ring, 10, 10, 11, 11);
            using var cube = new SolidBrush(Palette.Visible);
            g.FillRectangle(cube, 19, 6, 8, 8);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    private void Ui(Action action)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(action);
        else action();
    }

    private void Tick()
    {
        UpdateVisibility();
        if (!Visible && !_arrow.Visible && !_cubeArrow.Visible && !_enemyStats.Visible && !_combatPopup.Visible &&
            !_spawnGridOverlay.Visible && !_controlAllowed) return;
        // Some games push themselves to the top when they regain focus: re-assert every 2 s.
        if (++_ticks % 13 == 0)
        {
            if (Visible) SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            if (_arrow.Visible) SetWindowPos(_arrow.Handle, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            if (_cubeArrow.Visible) SetWindowPos(_cubeArrow.Handle, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            if (_enemyStats.Visible) SetWindowPos(_enemyStats.Handle, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            if (_buffOverlay.Visible) SetWindowPos(_buffOverlay.Handle, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            if (_controlOverlay.Visible) SetWindowPos(_controlOverlay.Handle, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            if (_spawnGridOverlay.Visible) SetWindowPos(_spawnGridOverlay.Handle, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            if (_combatPopup.Visible) SetWindowPos(_combatPopup.Handle, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        }
        if (!Visible && !_arrow.Visible && !_cubeArrow.Visible && !_enemyStats.Visible && !_controlAllowed) return;
        _last = _snapshot(); // the arrow draws from this one too (it only needs the camera direction more often)
        if (Visible) Redraw();
        RefreshBuffOverlay();
        if (_arrow.Visible) _arrow.RefreshFrame();
        if (_cubeArrow.Visible) _cubeArrow.RefreshFrame();
        if (_enemyStats.Visible) _enemyStats.RefreshFrame();
    }

    private void RefreshBuffOverlay()
    {
        if (Visible && _settings.ShowBuffOverlay && _gamePids.Length > 0 && _last is { SelfId: not null } snapshot)
            _buffOverlay.RefreshFrame(snapshot, Bounds, RenderScale, SettingsOpen);
        else if (_buffOverlay.Visible)
            _buffOverlay.Hide();
        if (_controlAllowed && _last is { SelfId: not null } latest)
            _controlOverlay.RefreshFrame(latest, Bounds, RenderScale, SettingsOpen);
        else if (_controlOverlay.Visible)
            _controlOverlay.Hide();
    }

    private void UpdateVisibility()
    {
        var now = Environment.TickCount64;
        if (now - _gamePidsAt > 5_000)
        {
            _gamePids = Hrbtool.Core.Capture.GameProcessLocator.FindGameProcessIds();
            _gamePidsAt = now;
        }

        var map = _mapState();
        var notificationsEnabled = _settings.ShowRankPointPopups;
        var overGame = _settings.OverlayVisible && (_moving || WantedOverGame(now));
        var ludra = map == OverlayMapState.Ludra;
        var foregroundGame = ludra && GetWindowThreadProcessId(GetForegroundWindow(), out var gamePid) != 0 &&
            _gamePids.Contains((int)gamePid);
        var showInLudra = ludra && _settings.OverlayVisible && (foregroundGame || overGame);
        var grid = ludra ? _readSpawnGrid() : null;
        var bingoAllowed = ludra && _settings.ShowSpawnGridOverlay;
        _spawnGridOverlay.RefreshGrid(bingoAllowed ? grid : null, now, Bounds, bingoAllowed && showInLudra,
            bingoAllowed && SettingsOpen);
        var gameInFront = _settings.ShowLudraSafeTile && grid is not null && overGame && !SettingsOpen && foregroundGame;
        _ludraFloorOverlay.RefreshFloor(grid, gameInFront ? _heading.GameClientRect() : null, now);
        var wanted = overGame && map == OverlayMapState.Allowed;
        _controlAllowed = wanted && _gamePids.Length > 0;
        if (!_controlAllowed && _controlOverlay.Visible) _controlOverlay.Hide();
        var positioning = SettingsOpen && (map == OverlayMapState.Allowed || _gamePids.Length == 0);
        _combatPopup.RefreshMessages(positioning || wanted && notificationsEnabled, positioning);

        var show = wanted || showInLudra;
        _heading.Active = wanted;
        _arrow.Positioning = positioning;
        _arrow.SetShown(_heading.Active || _arrow.Positioning);
        _cubeArrow.Positioning = positioning && _settings.ShowCubeArrow;
        _cubeArrow.SetShown(_settings.ShowCubeArrow && (wanted || positioning));
        _enemyStats.Positioning = positioning && _settings.TargetHpEnabled;
        _enemyStats.SetShown(_settings.TargetHpEnabled && (positioning || wanted ||
            (_settings.ShowEnemyStats && overGame && map != OverlayMapState.Unknown)));
        if (show == Visible)
        {
            if (_gamePids.Length == 0 && _buffOverlay.Visible) _buffOverlay.Hide();
            return;
        }
        if (show)
        {
            _last = _snapshot();
            Redraw(); // the content must be there before the window shows
            Show(); // without activation (ShowWithoutActivation)
        }
        else Hide();
        RefreshBuffOverlay();
    }

    /// <summary>Only while the game is in front, and (optionally) not while its cursor is out for a menu.</summary>
    private bool WantedOverGame(long now)
    {
        if (SettingsOpen) return true; // the user is adjusting it: keep it visible to drag and zoom
        if (_gamePids.Length == 0) return true; // no game running (replay / testing): just show it

        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        // Our own window is in front (tray menu, a dialog): leave the overlay as it is. Showing it now would close the
        // tray menu that is just opening (right-click on the tray icon brings our process to the front).
        if (pid == Environment.ProcessId) return Visible || _arrow.Visible || _cubeArrow.Visible || _enemyStats.Visible ||
            _combatPopup.Visible || _controlOverlay.Visible || _spawnGridOverlay.Visible;
        if (!_gamePids.Contains((int)pid)) return !_settings.OverlayOnlyWhenGameFocused;

        if (!_settings.OverlayHideInMenus) return true;
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        var cursorShown = GetCursorInfo(ref info) && (info.Flags & CursorShowing) != 0;
        if (!cursorShown)
        {
            _cursorShownSince = -1;
            return true;
        }
        // Without admin rights Windows reports no keys while the (elevated) game is in front: then Alt counts as a menu.
        var altDown = (GetAsyncKeyState(VkMenu) & 0x8000) != 0;
        if (_cursorShownSince < 0)
        {
            _cursorShownSince = now;
            _cursorByAlt = altDown; // came out while Alt is held (AION 2 shows it then), not for a menu
        }
        if (_cursorByAlt)
        {
            if (altDown) return true;
            _cursorByAlt = false; // Alt released but the cursor stays out: a menu after all
            _cursorShownSince = now;
        }
        return now - _cursorShownSince < 300; // brief cursor flashes do not make it flicker
    }

    public void ShowRankGain(long points) => _combatPopup.ShowRankGain(points);

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Dispose();
        base.OnFormClosed(e);
    }

    private static bool OnSomeScreen(Point p) => Screen.AllScreens.Any(s => s.WorkingArea.Contains(p));

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Cursor;
        public Point Position;
    }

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
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref Point pptDst, ref Size psize, IntPtr hdcSrc,
        ref Point pptSrc, int crKey, ref BlendFunction pblend, int flags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vk);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}

internal static class Palette
{
    public static readonly Color Background = Color.FromArgb(19, 30, 43);
    public static readonly Color Panel = Color.FromArgb(12, 21, 33);
    public static readonly Color Field = Color.FromArgb(20, 42, 52);
    public static readonly Color Selected = Color.FromArgb(24, 65, 63);
    public static readonly Color Text = Color.FromArgb(220, 225, 222);
    public static readonly Color Muted = Color.FromArgb(165, 174, 169);
    public static readonly Color Line = Color.FromArgb(69, 100, 115);
    public static readonly Color Visible = Color.FromArgb(61, 220, 132);
    public static readonly Color OutOfView = Color.FromArgb(242, 179, 61);
    public static readonly Color Opening = Color.FromArgb(255, 225, 77);
    public static readonly Color Me = Color.FromArgb(110, 231, 199);
    public static readonly Color Warn = Color.FromArgb(255, 107, 91);
}

/// <summary>Draws the mini radar; also used to render a PNG for checking the layout.</summary>
internal static class OverlayRenderer
{
    internal static Color PanelFill => Color.FromArgb(205, Palette.Panel);
    internal static Color PanelBorder => Color.FromArgb(158, Palette.Line);
    internal static void DrawPanel(Graphics g, float width, float height)
    {
        using var panel = new GraphicsPath();
        panel.AddRoundedRectangle(new RectangleF(.5f, .5f, width - 1, height - 1), new SizeF(8, 8));
        using var background = new SolidBrush(PanelFill);
        using var border = new Pen(PanelBorder);
        g.FillPath(background, panel);
        g.DrawPath(border, panel);
    }

    private const float ToolbarTop = 55;
    private const float Side = 310, Header = 105, Margin = 14, EnemyFooter = 224, RankPointsFooter = 28;


    private static float RankPointsTop(bool showEnemies) => Side + Header + (showEnemies ? EnemyFooter : 0);
    public static int FooterRows(bool recentRp, bool todayRp, bool todayCombat) =>
        Convert.ToInt32(recentRp) + Convert.ToInt32(todayRp) + Convert.ToInt32(todayCombat);

    private static float PanelHeight(bool showEnemies, int footerRows) =>
        RankPointsTop(showEnemies) + footerRows * RankPointsFooter;

    public static Size Measure(float scale, bool showEnemies = true, int footerRows = 1) =>
        new((int)(Side * scale), (int)(PanelHeight(showEnemies, footerRows) * scale));

    private static RectangleF ToolbarButton(int index) => new(5 + index * 43, ToolbarTop, 42, 42);
    private static RectangleF OfficersButton => ToolbarButton(0);
    private static RectangleF PlayerListButton => ToolbarButton(1);
    private static RectangleF RankPopupButton => ToolbarButton(2);
    private static RectangleF TargetStatsButton => ToolbarButton(3);
    private static RectangleF BuffsButton => ToolbarButton(4);
    private static RectangleF DashboardButton => ToolbarButton(5);
    private static RectangleF SettingsButton => ToolbarButton(6);
    private static RectangleF UpdateButton => new(Side - 133, 27, 120, 22);

    public static Rectangle UpdateRect(float scale) => ScaleButton(UpdateButton, scale);
    public static Rectangle BuffsRect(float scale) => ScaleButton(BuffsButton, scale);
    public static Rectangle RankPopupRect(float scale) => ScaleButton(RankPopupButton, scale);
    public static Rectangle TargetStatsRect(float scale) => ScaleButton(TargetStatsButton, scale);
    public static Rectangle OfficersRect(float scale) => ScaleButton(OfficersButton, scale);
    public static Rectangle PlayerListRect(float scale) => ScaleButton(PlayerListButton, scale);
    public static Rectangle DashboardRect(float scale) => ScaleButton(DashboardButton, scale);
    public static Rectangle SettingsRect(float scale) => ScaleButton(SettingsButton, scale);

    private static Rectangle ScaleButton(RectangleF box, float scale) =>
        Rectangle.Round(new RectangleF(box.X * scale, box.Y * scale, box.Width * scale, box.Height * scale));

    private static void DrawToolbarButton(Graphics g, RectangleF box, string label, string icon, Font font, bool? active = null)
    {
        using var shape = new GraphicsPath();
        shape.AddRoundedRectangle(box, new SizeF(7, 7));
        using var fill = new SolidBrush(active == true ? Palette.Selected : Palette.Background);
        using var border = new Pen(active == true ? Palette.Me : PanelBorder);
        using var glyph = new Font("Segoe UI Symbol", 16f, GraphicsUnit.Pixel);
        var foreground = active == true ? Palette.Me : Palette.Text;
        g.FillPath(fill, shape);
        g.DrawPath(border, shape);
        ToolbarText(g, box, icon, glyph, foreground, 2, 22);
        ToolbarText(g, box, label, font, foreground, 24, 11);
        if (active.HasValue)
        {
            using var state = new SolidBrush(active.Value ? Palette.Me : Palette.Line);
            g.FillEllipse(state, box.Right - 9, box.Top + 5, 4, 4);
        }
    }

    private static void ToolbarText(Graphics g, RectangleF box, string text, Font font, Color color, float top, float height)
    {
        using var brush = new SolidBrush(color);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        g.DrawString(text, font, brush, new RectangleF(box.X + 2, box.Y + top, box.Width - 4, height), format);
    }

    public static void Render(Graphics g, Size size, RadarSnapshot? s, float scale, int rangeM,
        bool showEnemies = true, bool onlyOfficers = true, bool showRankPoints = true, bool showPlayerList = true,
        bool showRankPointsToday = false, bool showCombatToday = false, bool showRankPopups = false, bool showTargetStats = false,
        bool updateAvailable = false, double? cameraYaw = null, bool rotateWithCamera = false, bool showBuffs = false)
    {
        var playerListVisible = showEnemies && showPlayerList;
        var footerRows = FooterRows(showRankPoints, showRankPointsToday, showCombatToday);
        var pulse = PlayerColors.Pulse(Environment.TickCount64);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);
        g.ScaleTransform(scale, scale);

        using var small = new Font("Segoe UI", 8f, FontStyle.Bold, GraphicsUnit.Point);
        using var label = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
        using var tiny = new Font("Segoe UI", 7f, FontStyle.Regular, GraphicsUnit.Point);
        using var toolbarFont = new Font("Segoe UI", 10f, GraphicsUnit.Pixel);
        using var rankFont = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);

        var panelHeight = PanelHeight(playerListVisible, footerRows);
        DrawPanel(g, Side, panelHeight);
        using var border = new Pen(PanelBorder);
        g.DrawLine(border, 10, Header - 3, Side - 10, Header - 3);
        DrawToolbarButton(g, OfficersButton, "Officer+", "◇", toolbarFont, onlyOfficers);
        DrawToolbarButton(g, PlayerListButton, "List", "☰", toolbarFont, showPlayerList);
        DrawToolbarButton(g, RankPopupButton, "RP", "↑", toolbarFont, showRankPopups);
        DrawToolbarButton(g, TargetStatsButton, "HP", "♥", toolbarFont, showTargetStats);
        DrawToolbarButton(g, BuffsButton, "Buffs", "◆", toolbarFont, showBuffs);
        DrawToolbarButton(g, DashboardButton, "Journal", "◫", toolbarFont);
        DrawToolbarButton(g, SettingsButton, "Studio", "⚙", toolbarFont);
        using var brand = new Font("Segoe UI Semibold", 11f);
        Text(g, "Hrbtool", brand, Palette.Text, 12, 10);
        if (s?.Character is { } character)
        {
            var statusWidth = updateAvailable ? UpdateButton.Width + 22 : 143;
            using var nameStyle = new StringFormat
            {
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var nameColor = new SolidBrush(Palette.Me);
            g.DrawString(character.Name, label, nameColor, new RectangleF(12, 32, Side - statusWidth - 12, 19), nameStyle);
        }
        Text(g, $"{rangeM} m", small, Palette.Text, Side - 13, 9, right: true);
        if (updateAvailable)
        {
            var box = UpdateButton;
            using var fill = new SolidBrush(Palette.Background);
            using var outline = new Pen(Palette.Opening);
            g.FillRectangle(fill, box);
            g.DrawRectangle(outline, box.X, box.Y, box.Width, box.Height);
            Text(g, "Update available", small, Palette.Opening, box.X + box.Width / 2, box.Y + 4, center: true);
        }
        var top = RankPointsTop(playerListVisible);
        void FooterRow(string title, string value, Color color, Font? compact = null)
        {
            using var divider = new Pen(Palette.Line);
            g.DrawLine(divider, 5, top, Side - 5, top);
            var valueFont = compact ?? label;
            var valueWidth = Math.Min(190, g.MeasureString(value, valueFont).Width);
            using var valueFormat = new StringFormat { Alignment = StringAlignment.Far, Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap };
            using var titleFormat = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using var titleBrush = new SolidBrush(Palette.Muted);
            using var valueBrush = new SolidBrush(color);
            g.DrawString(title, compact ?? small, titleBrush, new RectangleF(10, top + 6, Side - 28 - valueWidth, 20), titleFormat);
            g.DrawString(value, valueFont, valueBrush, new RectangleF(Side - 10 - valueWidth, top + 6, valueWidth, 20), valueFormat);
            top += RankPointsFooter;
        }
        void RankPointsRow(string title, long? gain)
        {
            var value = gain is { } net ? $"{net:+#,##0;-#,##0;0} RP" : "—";
            var color = gain is > 0 ? Palette.Visible : gain is < 0 ? Palette.Warn : Palette.Text;
            FooterRow(title, value, color);
        }
        if (showRankPoints) RankPointsRow("RP · last 20 min", s?.Character is not null ? s.RankPointsLast20Minutes : null);
        if (showRankPointsToday) RankPointsRow("RP · today", s?.RankPointsToday);
        if (showCombatToday)
        {
            using var compact = new Font("Segoe UI", 7f, FontStyle.Bold, GraphicsUnit.Point);
            FooterRow("KDA", s?.TodayCombat is { } today
                ? $"{today.Kills:N0} / {today.Deaths:N0} / {today.Assists:N0}" : "—", Palette.Text, compact);
        }
        var me = Me(s);
        if (s is not null && !updateAvailable)
        {
            var (posText, posColor) = me switch
            {
                { Ring: > 0 } m => ($"± {m.Ring / 100:0} m", Palette.OutOfView),
                { } m => ($"Pos. {m.AgeMs / 1000} s", m.AgeMs <= s.FixFreshSeconds * 1000 ? Palette.Visible : m.AgeMs <= 30_000 ? Palette.OutOfView : Palette.Warn),
                null => ("Position unknown", Palette.Warn),
            };
            var tw = g.MeasureString(posText, small).Width;
            var px = Side - tw - 13;
            using var dot = new SolidBrush(posColor);
            g.FillEllipse(dot, px - 10, 38, 6, 6);
            Text(g, posText, small, Palette.Muted, px, 34);
        }

        var cx = Side / 2;
        var cy = Header + Side / 2;
        var r = Side / 2 - Margin;
        var px2world = r / (rangeM * 100f); // pixels per game unit
        var radarYaw = rotateWithCamera ? cameraYaw : null;
        var yaw = (radarYaw ?? 0) * Math.PI / 180;
        var sin = Math.Sin(yaw);
        var cos = Math.Cos(yaw);

        // rings, cross, north
        using (var field = new LinearGradientBrush(new RectangleF(cx - r, cy - r, 2 * r, 2 * r),
            Color.FromArgb(225, Palette.Field), Color.FromArgb(220, Palette.Panel), LinearGradientMode.Vertical))
            g.FillEllipse(field, cx - r, cy - r, 2 * r, 2 * r);
        if (cameraYaw is { } heading)
            DrawViewCone(g, cx, cy, r, heading - (radarYaw ?? 0));
        using (var ring = new Pen(Palette.Line, 1))
        {
            g.DrawEllipse(ring, cx - r / 2, cy - r / 2, r, r);
            g.DrawLine(ring, cx - r, cy, cx + r, cy);
            g.DrawLine(ring, cx, cy - r, cx, cy + r);
        }
        using (var rim = new Pen(Color.FromArgb(180, Palette.Me), 1.5f))
            g.DrawEllipse(rim, cx - r, cy - r, 2 * r, 2 * r);
        Text(g, $"{rangeM / 2} m", tiny, Palette.Muted, cx + 3, cy - r / 2 - 12);
        if (radarYaw is null)
            Text(g, "N", small, Palette.Text, cx - 4, cy - r - 13);
        else
            Text(g, "N", small, Palette.Text, cx - (float)(sin * (r - 10)),
                cy - (float)(cos * (r - 10)) - 7, center: true);
        if (s is null || me is null)
        {
            if (playerListVisible) EnemyList(g, s, small, tiny, onlyOfficers, pulse);
            Text(g, s is null ? "Waiting for data …" : "position unknown, teleport", label, Palette.Muted, cx, cy + r / 2, center: true);
            return;
        }

        var o = s.Orientation;
        PointF ToScreen(double x, double y)
        {
            double dx = x - me.X, dy = y - me.Y;
            var n = dx * o.NorthX + dy * o.NorthY;
            var e = dx * o.EastX + dy * o.EastY;
            return new PointF(cx + (float)((e * cos - n * sin) * px2world),
                cy - (float)((n * cos + e * sin) * px2world));
        }



        // us
        if (me.Ring > 0)
        {
            using var unc = new Pen(Color.FromArgb(140, Palette.Me), 1) { DashStyle = DashStyle.Dot };
            var ur = Math.Max(4f, (float)(me.Ring * px2world));
            g.DrawEllipse(unc, cx - ur, cy - ur, 2 * ur, 2 * ur);
        }
        using (var meBrush = new SolidBrush(me.AgeMs <= s.FixFreshSeconds * 1000 ? Palette.Me : Color.FromArgb(130, Palette.Me)))
            g.FillEllipse(meBrush, cx - 4.5f, cy - 4.5f, 9, 9);

        if (!s.RequireCubeKeys || s.CubeKeyCount > 0)
        {
            using var spawnBrush = new SolidBrush(Color.FromArgb(105, 125, 153, 175));
            foreach (var spot in s.PossibleSpots)
            {
                if (s.Zone is null || !string.Equals(s.Zone, spot.Zone, StringComparison.OrdinalIgnoreCase)) continue;
                var point = ToScreen(spot.X, spot.Y);
                if (Inside(point, cx, cy, r - 3))
                    g.FillEllipse(spawnBrush, point.X - 2, point.Y - 2, 4, 4);
            }
        }

        var cubePoints = s.OpenableCubes()
            .Select(c => (Point: ToScreen(c.X, c.Y), Cube: c))
            .OrderBy(point => Math.Pow(point.Point.X - cx, 2) + Math.Pow(point.Point.Y - cy, 2))
            .ToArray();
        using var cubeBlue = new SolidBrush(Color.DeepSkyBlue);
        foreach (var (point, cube) in cubePoints)
        {
            var dx = point.X - cx;
            var dy = point.Y - cy;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            var factor = distance > r - 7 ? (float)((r - 7) / distance) : 1f;
            g.FillRectangle(cubeBlue, cx + dx * factor - 4, cy + dy * factor - 4, 8, 8);
            var estimated = me.Ring > 0 || me.AgeMs > s.FixFreshSeconds * 1000;
            var height = HeightSuffix(cube.DzUnits, estimated);
            if (cube.DistanceM is { } metres)
            {
                var caption = $"{(estimated ? "~" : "")}{metres:0} m{height}";
                var width = g.MeasureString(caption, tiny).Width;
                var x = Math.Clamp(cx + dx * factor + 6, 3, Math.Max(3, Side - width - 3));
                Text(g, caption, tiny, Color.DeepSkyBlue, x, cy + dy * factor + 5);
            }
        }
        if (cubePoints.Length > 0)
        {
            var dx = cubePoints[0].Point.X - cx;
            var dy = cubePoints[0].Point.Y - cy;
            if (dx * dx + dy * dy > 1)
            {
                var state = g.Save();
                g.TranslateTransform(cx, cy);
                g.RotateTransform((float)(Math.Atan2(dy, dx) * 180 / Math.PI));
                using var pointer = new Pen(Color.DeepSkyBlue, 3) { EndCap = LineCap.ArrowAnchor };
                g.DrawLine(pointer, 7, 0, 26, 0);
                g.Restore(state);
            }
        }

        if (showEnemies)
        {
            // Fresh positions only. Red diamonds cannot be mistaken for green square/height cube markers.
            const float markerRadius = 10;
            var placed = new List<RectangleF>();
            var markers = new List<(PointF Point, PlayerView Player)>();
            foreach (var p in s.Players.Where(p => p.IsEnemy == true && (!onlyOfficers || p.IsXform || p.IsInHide || PvpRanks.IsOfficer(p.RankCode)) && HasRecentPosition(p) && p.X is not null && p.Y is not null)
                         .OrderByDescending(p => p.IsXform).ThenBy(p => p.RankCode ?? uint.MaxValue).ThenBy(p => p.DistanceM ?? double.MaxValue))
            {
                var q = ToScreen(p.X!.Value, p.Y!.Value);
                if (!Inside(q, cx, cy, r - markerRadius - 1))
                {
                    var angle = Math.Atan2(q.Y - cy, q.X - cx);
                    q = new PointF(cx + (float)Math.Cos(angle) * (r - markerRadius - 1), cy + (float)Math.Sin(angle) * (r - markerRadius - 1));
                }
                markers.Add((q, p));
                if (!p.IsXform && !PvpRanks.IsOfficer(p.RankCode)) continue;
                var name = p.Name.Length > 9 ? p.Name[..9] + "…" : p.Name;
                var text = $"{name} {((p.PositionStale || p.DistanceEstimated) ? "~" : "")}{p.DistanceM:0} m{HeightSuffix(p.DzUnits, p.DistanceEstimated || p.PositionStale)}";
                var width = g.MeasureString(text, tiny).Width;
                var x = Math.Clamp(q.X + markerRadius + 4, 3, Math.Max(3, Side - width - 3));
                var y = Math.Clamp(q.Y - 24, Header + 1, Header + Side - 14);
                var bounds = new RectangleF(x - 2, y - 1, width + 4, 14);
                if (!placed.Any(other => other.IntersectsWith(bounds)))
                {
                    Text(g, text, tiny, PlayerColors.For(p, pulse, Palette.Text), x, y);
                    placed.Add(bounds); // full names/ranks remain in the list if point labels would overlap
                }
            }
            // Paint badges last, nearest on top, so adjacent name labels can never obscure a class glyph.
            using var red = new SolidBrush(Color.FromArgb(155, Palette.Warn));
            using var ink = new SolidBrush(Palette.Background);
            using var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap };
            foreach (var marker in markers.AsEnumerable().Reverse())
            {
                var q = marker.Point;
                if (marker.Player.IsInHide)
                    DrawHideIcon(g, q.X - 7, q.Y + markerRadius + 1);
                if (marker.Player.IsXform)
                {
                    var color = PlayerColors.For(marker.Player, pulse, Palette.Warn);
                    var radius = 8 + 2 * pulse;
                    using var glow = new Pen(Color.FromArgb((int)(115 + 90 * pulse), color), 2);
                    using var transformed = new SolidBrush(color);
                    g.DrawEllipse(glow, q.X - radius, q.Y - radius, radius * 2, radius * 2);
                    g.FillEllipse(transformed, q.X - 7, q.Y - 7, 14, 14);
                    continue;
                }
                if (!PvpRanks.IsOfficer(marker.Player.RankCode))
                {
                    g.FillEllipse(red, q.X - 3, q.Y - 3, 6, 6);
                    continue;
                }
                PointF[] diamond = [new(q.X, q.Y - markerRadius), new(q.X + markerRadius, q.Y),
                    new(q.X, q.Y + markerRadius), new(q.X - markerRadius, q.Y)];
                using var officerColor = new SolidBrush(PlayerColors.For(marker.Player, pulse, Palette.Warn));
                g.FillPolygon(officerColor, diamond);
                g.DrawString(marker.Player.RankSymbol, rankFont, ink,
                    new RectangleF(q.X - markerRadius, q.Y - markerRadius, 2 * markerRadius, 2 * markerRadius), centered);
            }
            if (playerListVisible) EnemyList(g, s, small, tiny, onlyOfficers, pulse);
        }
    }

    internal static string HeightSuffix(double? dz, bool estimated)
    {
        if (dz is not { } delta || Math.Abs(delta) < 3 * Hrbtool.Core.Radar.Units.PerMetre) return "";
        return $" · {(delta > 0 ? "↑" : "↓")} {(estimated ? "~" : "")}{Math.Abs(delta) / Hrbtool.Core.Radar.Units.PerMetre:0} m";
    }

    internal static bool HasRecentPosition(PlayerView player) => player.PositionAgeMs is <= 10_000;

    internal static void DrawHideIcon(Graphics g, float x, float y, float size = 14)
    {
        var state = g.Save();
        g.TranslateTransform(x, y);
        g.ScaleTransform(size / 14, size / 14);
        using var outline = new Pen(Color.Black, 3.2f);
        using var stroke = new Pen(Color.FromArgb(221, 180, 255), 1.5f);
        using var pupil = new SolidBrush(stroke.Color);
        using var eye = new GraphicsPath();
        eye.AddBezier(1, 7, 4, 2, 10, 2, 13, 7);
        eye.AddBezier(13, 7, 10, 12, 4, 12, 1, 7);
        eye.CloseFigure();
        g.DrawPath(outline, eye);
        g.DrawPath(stroke, eye);
        g.FillEllipse(pupil, 5.5f, 5.5f, 3, 3);
        g.DrawLine(outline, 2, 2, 12, 12);
        g.DrawLine(stroke, 2, 2, 12, 12);
        g.Restore(state);
    }

    internal static bool IsRecentEnemy(RadarSnapshot snapshot, PlayerView player) =>
        player.IsEnemy == true && snapshot.NowMs - player.LastSeenMs <= 10_000;

    internal static readonly Lazy<Bitmap[]> ClassIcons = new(() =>
        Enumerable.Range(0, 8).Select(group =>
        {
            using var stream = typeof(OverlayRenderer).Assembly.GetManifestResourceStream($"class-icons/{group}.png")
                ?? throw new InvalidOperationException($"Missing class icon {group}.");
            using var source = new Bitmap(stream);
            return new Bitmap(source);
        }).ToArray());

    private static readonly Lazy<Bitmap[]> RankIcons = new(() =>
        new[] { "supreme-commander", "commander", "marshal", "general" }.Select(name =>
        {
            using var stream = typeof(OverlayRenderer).Assembly.GetManifestResourceStream($"rank-icons/{name}.png")
                ?? throw new InvalidOperationException($"Missing rank icon {name}.");
            using var source = new Bitmap(stream);
            return new Bitmap(source);
        }).ToArray());

    internal static Bitmap? RankIcon(uint? code) =>
        code is >= 1 and <= 4 ? RankIcons.Value[(int)code.Value - 1] : null;
    private static void EnemyList(Graphics g, RadarSnapshot? s, Font title, Font detail, bool onlyOfficers, float pulse)
    {
        var top = Side + Header;
        using var line = new Pen(Palette.Line);
        g.DrawLine(line, 5, top, Side - 5, top);
        var enemies = s?.Players.Where(p => p.IsEnemy == true && (!onlyOfficers || p.IsXform || p.IsInHide || PvpRanks.IsOfficer(p.RankCode)) &&
            (HasRecentPosition(p) || p.IsInHide || (p.PositionAgeMs is null && IsRecentEnemy(s, p) &&
                (s.RiftFilterActive || p.IsXform)))).OrderByDescending(p => p.IsXform).ThenByDescending(p => p.IsInHide)
            .ThenBy(p => p.RankCode ?? uint.MaxValue).ThenBy(p => p.DistanceM ?? double.MaxValue).ToList() ?? [];
        Text(g, $"{(onlyOfficers ? "OFFICER+" : "ENEMIES")} ({enemies.Count})", title, Palette.Warn, 7, top + 3);
        if (s is null || s.OwnFaction == "Unknown")
        {
            Text(g, "Your faction in settings", detail, Palette.OutOfView, 7, top + 26);
            return;
        }
        if (enemies.Count == 0)
        {
            Text(g, onlyOfficers ? "No officers or higher detected" : "No enemies detected", detail, Palette.Muted, 7, top + 26);
            return;
        }
        var state = g.Save();
        g.SetClip(new RectangleF(5, top + 21, Side - 10, EnemyFooter - 22));
        var y = top + 24;
        using var nameFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        using var hpFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        foreach (var p in enemies.Take(5))
        {
            var estimated = p.PositionStale || p.DistanceEstimated;
            var distance = HasRecentPosition(p) && p.DistanceM is { } d
                ? $"{(estimated ? "~" : "")}{d:0} m{HeightSuffix(p.DzUnits, estimated)}"
                : "Position unknown";
            var color = PlayerColors.For(p, pulse, Palette.Text);
            if (HasRecentPosition(p) && p.Bearing is { } bearing)
            {
                var arrow = "↑↗→↘↓↙←↖"[(int)Math.Round((bearing % 360 + 360) % 360 / 45) % 8];
                Text(g, arrow.ToString(), title, color, 7, y - 2);
            }
            var nameX = 25;
            if (p.IsInHide)
            {
                DrawHideIcon(g, nameX, y);
                nameX += 17;
            }
            if (p.ClassGroup is { } group && group >= 0 && group < ClassIcons.Value.Length)
            {
                g.DrawImage(ClassIcons.Value[group], nameX, y - 2, 15, 15);
                nameX += 17;
            }
            if (RankIcon(p.RankCode) is { } rankIcon)
            {
                g.DrawImage(rankIcon, nameX, y - 3, 17, 17);
                nameX += 19;
            }

            if (p.DefenseWarning)
            {
                using var shield = new Pen(Color.FromArgb(232, 150, 78), 1.6f);
                g.DrawPolygon(shield, [new PointF(nameX, y + 2), new PointF(nameX + 12, y + 2),
                    new PointF(nameX + 11, y + 10), new PointF(nameX + 6, y + 14), new PointF(nameX + 1, y + 10)]);
                g.DrawLine(shield, nameX + 6, y + 4, nameX + 6, y + 9);
                nameX += 17;
            }
            var hpText = p.Hp is { } hp ? $"{hp:N0} HP" : "HP —";
            var nameWidth = Math.Max(1, Side - nameX - 18 - g.MeasureString(hpText, hpFont).Width);
            using var nameFormat = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using var nameBrush = new SolidBrush(color);
            g.DrawString(p.Name, nameFont, nameBrush, new RectangleF(nameX, y, nameWidth, 23), nameFormat);
            Text(g, hpText, hpFont, p.Hp.HasValue ? Color.PaleGreen : Palette.Muted, Side - 10, y, right: true);
            var rank = p.RankName ?? (p.RankCode is { } code ? $"Rank code {code}" : "Rank unknown");
            if (p.RankCode is not null && !p.RankVerified) rank += " *";
            Text(g, $"{rank} · {distance}", detail, Palette.Muted, 25, y + 20);
            y += 38;
        }
        g.Restore(state);
    }

    /// <summary>Scales the alpha of the radar (header and map) and of the enemy list below it to the given percentages.</summary>
    public static void ApplyOpacity(Bitmap frame, float scale, int radarPct, int listPct, bool showEnemies)
    {
        var listTop = (int)Math.Round((Side + Header) * scale);
        var listBottom = (int)Math.Round(RankPointsTop(showEnemies) * scale);
        var data = frame.LockBits(new Rectangle(Point.Empty, frame.Size), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[frame.Width * 4];
            for (var y = 0; y < frame.Height; y++)
            {
                var pct = y >= listTop && y < listBottom ? listPct : radarPct;
                var line = data.Scan0 + y * data.Stride;
                Marshal.Copy(line, row, 0, row.Length);
                for (var i = 3; i < row.Length; i += 4) row[i] = (byte)(row[i] * pct / 100);
                Marshal.Copy(row, 0, line, row.Length);
            }
        }
        finally
        {
            frame.UnlockBits(data);
        }
    }

    internal sealed record MeView(double X, double Y, long AgeMs, double Ring);

    /// <summary>Our position: the later of real fix and ring estimate (as in the web UI).</summary>
    internal static MeView? Me(RadarSnapshot? s)
    {
        if (s is null) return null;
        if (s.Ring is { } r && (s.Self is null || r.TimeMs > s.Self.TimeMs)) return new MeView(r.X, r.Y, r.AgeMs, r.Uncertainty);
        return s.Self is { } f ? new MeView(f.X, f.Y, f.AgeMs, 0) : null;
    }

    private static void DrawViewCone(Graphics g, float cx, float cy, float radius, double bearing)
    {
        const float spread = 100;
        var direction = (float)bearing - 90;
        var start = direction - spread / 2;
        var center = new PointF(cx, cy);
        PointF Rim(float degrees)
        {
            var angle = degrees * MathF.PI / 180;
            return new PointF(cx + radius * MathF.Cos(angle), cy + radius * MathF.Sin(angle));
        }

        var tint = Color.FromArgb(245, 220, 159);
        using var fill = new LinearGradientBrush(center, Rim(direction), Color.FromArgb(86, tint), Color.FromArgb(22, tint));
        using var edge = new Pen(Color.FromArgb(126, tint));
        g.FillPie(fill, cx - radius, cy - radius, radius * 2, radius * 2, start, spread);
        g.DrawLine(edge, center, Rim(start));
        g.DrawLine(edge, center, Rim(start + spread));
    }

    private static bool Inside(PointF p, float cx, float cy, float r) => (p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy) <= r * r;

    /// <summary>Square for "same height", triangle up / down for above / below us.</summary>
    private static void Marker(Graphics g, float x, float y, float s, string kind, Color color, bool filled)
    {
        PointF[] pts = kind switch
        {
            "up" => [new(x, y - s), new(x + s, y + s * 0.8f), new(x - s, y + s * 0.8f)],
            "down" => [new(x, y + s), new(x + s, y - s * 0.8f), new(x - s, y - s * 0.8f)],
            _ => [new(x - s * 0.8f, y - s * 0.8f), new(x + s * 0.8f, y - s * 0.8f), new(x + s * 0.8f, y + s * 0.8f), new(x - s * 0.8f, y + s * 0.8f)],
        };
        if (filled)
        {
            using var brush = new SolidBrush(color);
            g.FillPolygon(brush, pts);
        }
        else
        {
            using var pen = new Pen(color, 2);
            g.DrawPolygon(pen, pts);
        }
    }

    private static void Text(Graphics g, string text, Font font, Color color, float x, float y, bool right = false, bool center = false)
    {
        using var brush = new SolidBrush(color);
        var w = g.MeasureString(text, font).Width;
        if (right) x -= w;
        else if (center) x -= w / 2;
        g.DrawString(text, font, brush, x, y);
    }

    /// <summary>One frame as PNG (for checking the layout without a game).</summary>
    public static void SavePng(string path, RadarSnapshot? s, int rangeM = 120, float scale = 1.5f)
    {
        var size = Measure(scale);
        using var bmp = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bmp)) Render(g, size, s, scale, rangeM);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
}
