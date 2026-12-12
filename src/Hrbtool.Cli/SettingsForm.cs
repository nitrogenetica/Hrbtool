using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Hrbtool.Cli;

/// <summary>What the overlay and its settings window can ask the radar to do.</summary>
internal sealed record OverlayActions(
    Action OpenWeb,
    Action Quit,
    Action TestSound,
    Func<string> GetNorth,
    Action<string> SetNorth,
    Action OpenCaptures,
    Updater? Updater = null,
    Func<string>? GetFaction = null,
    Action<string>? SetFaction = null,
    Action? TestCubeSound = null,
    Action? TestXformSound = null,
    Action? TestDefenseSound = null,
    Func<bool, bool, bool>? SetNetworkDebug = null,
    Func<bool>? IsNetworkDebugActive = null,
    Action? ResetCombatPopup = null);

/// <summary>
/// Settings opened from the overlay's Options button (or the tray). Every change applies at once and is saved; there is
/// no OK / Cancel. Runs on the overlay's UI thread.
/// </summary>
internal sealed class SettingsForm : Form
{
    private static readonly Color Bg = Palette.Panel, Surface = Palette.Background, Field = Palette.Field, Fg = Palette.Text,
        Muted = Palette.Muted, Accent = Palette.Me, Danger = Palette.Warn;

    private static readonly (string Value, string Text)[] Norths =
        [("-y", "−Y (Default)"), ("+y", "+Y"), ("+x", "+X"), ("-x", "−X")];

    private bool _preview;

    /// <summary>The PNG preview must not steal the focus from the game.</summary>
    protected override bool ShowWithoutActivation => _preview;

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromControl(this).WorkingArea;
        Size = new Size(Math.Min(Width, area.Width - 16), Math.Min(Height, area.Height - 16));
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    private void DragTitle(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        ReleaseCapture();
        SendMessageW(Handle, 0x00A1, (IntPtr)2, IntPtr.Zero); // WM_NCLBUTTONDOWN, HTCAPTION
    }

    public SettingsForm(RadarSettings settings, OverlayActions actions, Action applied, Action resetPosition, Action confirmUpdate,
        MinimapHeading? heading = null, Action? resetArrowPosition = null,
        Action? resetCubeArrow = null, Action? resetEnemyStats = null)
    {
        Text = "Hrbtool – Overlay Studio";
        Icon = OverlayWindow.AppIcon();
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ShowInTaskbar = true;
        BackColor = Palette.Line;
        Padding = new Padding(1);
        ForeColor = Fg;
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        ClientSize = new Size(800, 616);
        var shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Bg,
            Padding = new Padding(18, 8, 18, 10) };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var title = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        var titleIcon = Icon.ToBitmap();
        Disposed += (_, _) => titleIcon.Dispose();
        var titleLine = Flow(
            new PictureBox { Image = titleIcon, SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(23, 23), AccessibleName = "Hrbtool icon" },
            new Label { Text = "Hrbtool", AutoSize = true, ForeColor = Accent, Font = new Font("Segoe UI", 13f, FontStyle.Bold) },
            new Label { Text = "Overlay Studio", AutoSize = true, ForeColor = Muted, Font = new Font("Segoe UI", 11f) });
        titleLine.Location = new Point(4, 9);
        title.Controls.Add(titleLine);
        title.MouseDown += DragTitle;
        titleLine.MouseDown += DragTitle;
        foreach (Control child in titleLine.Controls) child.MouseDown += DragTitle;
        title.Paint += (_, e) =>
        {
            using var line = new Pen(Palette.Line);
            var y = title.ClientSize.Height - 1;
            e.Graphics.DrawLine(line, 10, y, title.ClientSize.Width - 10, y);
        };
        shell.Controls.Add(title, 0, 0);
        var navigation = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 6, RowCount = 1,
            Padding = new Padding(0, 6, 0, 4), Margin = Padding.Empty };
        shell.Controls.Add(navigation, 0, 1);
        var pages = new Panel { Dock = DockStyle.Fill, BackColor = Bg, Margin = Padding.Empty };
        shell.Controls.Add(pages, 0, 2);

        void Save()
        {
            settings.Save();
            applied();
        }

        TableLayoutPanel grid = null!;
        var pageByGroup = new Dictionary<string, (Panel Page, Button Button, TableLayoutPanel Sections)>();
        void SelectPage(string group)
        {
            var selected = pageByGroup[group];
            foreach (var tab in pageByGroup.Values)
            {
                tab.Page.Visible = tab.Page == selected.Page;
                tab.Button.ForeColor = tab.Page == selected.Page ? Accent : Fg;
                tab.Button.BackColor = tab.Page == selected.Page ? Palette.Selected : Bg;
                tab.Button.AccessibleDescription = tab.Page == selected.Page ? "Current page" : null;
            }
            selected.Page.BringToFront();
        }

        foreach (var group in new[] { "Overlay", "PvP", "PvE", "Audio", "Capture", "App" })
        {
            var page = new StudioScrollPanel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Bg,
                Padding = new Padding(12, 12, 12, 6), Visible = false };
            var sections = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Top,
                BackColor = Bg, Margin = Padding.Empty };
            sections.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            page.Controls.Add(sections);
            pages.Controls.Add(page);
            var button = Btn(group);
            button.AutoSize = false;
            button.Dock = DockStyle.Fill;
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.FlatAppearance.BorderSize = 0;
            button.BackColor = Bg;
            button.Margin = new Padding(2, 0, 2, 0);
            navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 1));
            navigation.Controls.Add(button);
            pageByGroup.Add(group, (page, button, sections));
            button.Click += (_, _) => SelectPage(group);
        }

        void Section(string group, string heading)
        {
            grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top,
                BackColor = Surface, Padding = new Padding(14, 9, 14, 12), Margin = new Padding(0, 0, 0, 12) };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 37));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 63));
            pageByGroup[group].Sections.Controls.Add(grid);
            var label = new Label
            {
                Text = heading, AutoSize = true, ForeColor = Fg,
                Font = new Font("Segoe UI", 11f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 9)
            };
            grid.Controls.Add(label);
            grid.SetColumnSpan(label, 2);
        }

        void Row(string label, Control control)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Fg, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 12, 6) });
            control.Margin = new Padding(0, 3, 0, 3);
            grid.Controls.Add(control);
        }

        void Full(Control control)
        {
            grid.Controls.Add(control);
            grid.SetColumnSpan(control, 2);
        }

        Section("Audio", "Playback");
        var volume = new TrackBar { Minimum = 5, Maximum = 100, TickFrequency = 10, SmallChange = 5, LargeChange = 10, Width = 200,
            Value = Math.Clamp(settings.SoundVolumePct, 5, 100), BackColor = Surface };
        var volumeText = new Label { AutoSize = true, ForeColor = Muted, Text = $"{volume.Value} %", Margin = new Padding(6, 8, 0, 0) };
        // Play the sound at the new volume once the slider rests (not on every step while dragging).
        var preview = new System.Windows.Forms.Timer { Interval = 200 };
        preview.Tick += (_, _) => { preview.Stop(); actions.TestSound(); };
        Disposed += (_, _) => preview.Dispose();
        volume.ValueChanged += (_, _) =>
        {
            settings.SoundVolumePct = volume.Value;
            volumeText.Text = $"{volume.Value} %";
            Save();
            preview.Stop();
            preview.Start();
        };
        Row("Volume", Flow(volume, volumeText));


        var soundTips = new ToolTip();
        Disposed += (_, _) => soundTips.Dispose();

        void SoundRow(string label, string? currentPath, Action<string?> set, Action play, CheckBox? enabled = null)
        {
            Control name = (Control?)enabled ?? new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left };
            grid.Controls.Add(name);
            var file = Btn("Choose WAV…");
            file.MaximumSize = new Size(165, 0);
            file.AutoEllipsis = true;
            var resetSound = Btn("Reset");
            void UpdateFile()
            {
                file.Text = currentPath is null ? "Choose WAV…" : Path.GetFileName(currentPath);
                file.AccessibleName = $"Choose WAV for {label}";
                resetSound.AccessibleName = $"Reset WAV for {label}";
                resetSound.Enabled = currentPath is not null;
                soundTips.SetToolTip(file, currentPath ?? "Choose a custom WAV file");
            }
            file.Click += (_, _) =>
            {
                using var dialog = new OpenFileDialog { Title = $"Choose WAV for {label}", Filter = "WAV audio (*.wav)|*.wav" };
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                set(currentPath = dialog.FileName);
                UpdateFile();
                Save();
            };
            resetSound.Click += (_, _) =>
            {
                set(currentPath = null);
                UpdateFile();
                Save();
            };
            var test = Btn("Test");
            test.AccessibleName = $"Test {label}";
            test.Click += (_, _) => play();
            UpdateFile();
            grid.Controls.Add(Flow(file, test, resetSound));
        }

        CheckBox SoundToggle(string label, bool value, Action<bool> set)
        {
            var check = Check(label, value);
            check.CheckedChanged += (_, _) => { set(check.Checked); Save(); };
            return check;
        }

        Section("Audio", "Alerts");
        SoundRow("Enemy alert", settings.SoundFile, path => settings.SoundFile = path, actions.TestSound,
            SoundToggle("Enemy alert", settings.SoundEnabled, value => settings.SoundEnabled = value));
        SoundRow("Hidden Cube", settings.CubeSoundFile, path => settings.CubeSoundFile = path,
            () => actions.TestCubeSound?.Invoke(), SoundToggle("Hidden Cube", settings.CubeSoundEnabled, value => settings.CubeSoundEnabled = value));
        SoundRow("XFORM warning", settings.XformSoundFile, path => settings.XformSoundFile = path,
            () => actions.TestXformSound?.Invoke(), SoundToggle("XFORM warning", settings.XformSoundEnabled, value => settings.XformSoundEnabled = value));
        SoundRow("High defense", settings.DefenseSoundFile, path => settings.DefenseSoundFile = path,
            () => actions.TestDefenseSound?.Invoke(), SoundToggle("High defense", settings.DefenseSoundEnabled, value => settings.DefenseSoundEnabled = value));
        SoundRow("Immortality", settings.ImmortalitySoundFile, path => settings.ImmortalitySoundFile = path,
            () => CubeSound.Play(settings.ImmortalitySoundFile, settings.SoundVolumePct, Hrbtool.Core.Audio.WavVolume.ImmortalityWarning),
            SoundToggle("Immortality", settings.ImmortalitySoundEnabled, value => settings.ImmortalitySoundEnabled = value));

        Section("Audio", "Killstreak announcements");
        Full(SoundToggle("Play killstreak announcements", settings.KillstreakSoundsEnabled, value => settings.KillstreakSoundsEnabled = value));
        foreach (var (cue, label) in KillstreakAnnouncer.Cues)
        {
            SoundRow(label, settings.GetKillstreakSound(cue), path => settings.SetKillstreakSound(cue, path),
                () => KillstreakAnnouncer.Play(cue, settings.SoundVolumePct, settings.GetKillstreakSound(cue)));
        }
        var announcerFolder = Btn("Open killstreak WAV folder");
        announcerFolder.Click += (_, _) =>
        {
            try
            {
                KillstreakAnnouncer.PopulateSoundFolder();
                RadarCommand.TryOpen(KillstreakAnnouncer.SoundFolder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, ex.Message, "Killstreak WAV folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        Full(announcerFolder);

        Section("PvP", "Players and faction");
        var enemies = Check("Show enemies with faction and PvP rank", settings.ShowEnemies);
        enemies.CheckedChanged += (_, _) => { settings.ShowEnemies = enemies.Checked; Save(); };
        Full(enemies);
        var playerList = Check("Show player list below the radar", settings.ShowPlayerList);
        playerList.CheckedChanged += (_, _) =>
        {
            if (settings.ShowPlayerList == playerList.Checked) return;
            settings.ShowPlayerList = playerList.Checked;
            Save();
        };
        PlayerListVisibilityChanged = visible => playerList.Checked = visible;
        Full(playerList);
        if (actions.SetFaction is { } setFaction)
        {
            string[] values = ["Auto", "Elyos", "Asmodian"];
            var faction = Combo(["Auto (detect my character)", "Elyos", "Asmodian"],
                Math.Max(0, Array.IndexOf(values, actions.GetFaction?.Invoke() ?? settings.OwnFaction)));
            faction.SelectedIndexChanged += (_, _) => setFaction(values[faction.SelectedIndex]);
            Row("Your faction", faction);
        }
        Full(new Label { Text = "An asterisk marks a rank code whose display label still needs an in-game cross-check. " +
                                "Select your faction manually if you start mid-session.",
            AutoSize = true, ForeColor = Muted, MaximumSize = new Size(420, 0), Margin = new Padding(0, 0, 0, 4) });

        Section("PvP", "Combat totals");
        var rankPoints = Check("Show RP from the last 20 minutes", settings.ShowRankPoints);
        rankPoints.CheckedChanged += (_, _) => { settings.ShowRankPoints = rankPoints.Checked; Save(); };
        Full(rankPoints);
        var rankPointsToday = Check("Show RP today", settings.ShowRankPointsToday);
        rankPointsToday.CheckedChanged += (_, _) => { settings.ShowRankPointsToday = rankPointsToday.Checked; Save(); };
        Full(rankPointsToday);
        var combatToday = Check("Show kills, deaths and assists today", settings.ShowCombatToday);
        combatToday.CheckedChanged += (_, _) => { settings.ShowCombatToday = combatToday.Checked; Save(); };
        Full(combatToday);
        Full(new Label { Text = "Assists count when another player gets the kill within 30 seconds of your hit.",
            AutoSize = true, ForeColor = Muted, MaximumSize = new Size(450, 0), Margin = new Padding(0, 3, 0, 2) });

        Section("Overlay", "Overlay layers");
        grid.BackColor = Bg;
        var layers = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = actions.ResetCombatPopup is null ? 2 : 3,
            GrowStyle = TableLayoutPanelGrowStyle.FixedSize,
            AutoSize = true,
            Dock = DockStyle.Top,
            Margin = Padding.Empty
        };
        layers.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layers.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layers.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        if (actions.ResetCombatPopup is not null) layers.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var scene = new OverlayStudioPreview(settings) { Dock = DockStyle.Fill, Margin = new Padding(16, 0, 0, 0) };
        grid.Controls.Add(layers);
        grid.Controls.Add(scene);

        void Layer(CheckBox control, int row)
        {
            control.AutoSize = false;
            control.Height = 36;
            control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            control.Margin = new Padding(0, 0, 0, 3);
            control.Padding = new Padding(10, 0, 10, 0);
            control.BackColor = Surface;
            control.ForeColor = Fg;
            control.TextAlign = ContentAlignment.MiddleLeft;
            layers.Controls.Add(control, 0, row);
        }

        var rpPopups = Check("Combat popup", settings.ShowRankPointPopups);
        rpPopups.AlignSwitchRight();
        RankPopupChanged = enabled =>
        {
            rpPopups.Checked = enabled;
            scene.Invalidate();
        };
        rpPopups.CheckedChanged += (_, _) =>
        {
            if (settings.ShowRankPointPopups == rpPopups.Checked) return;
            settings.ShowRankPointPopups = rpPopups.Checked;
            scene.Invalidate();
            Save();
        };
        Layer(rpPopups, 0);
        var buffs = Check("Buff overlay", settings.ShowBuffOverlay);
        buffs.AlignSwitchRight();
        BuffOverlayChanged = enabled =>
        {
            buffs.Checked = enabled;
            scene.Invalidate();
        };
        buffs.CheckedChanged += (_, _) =>
        {
            if (settings.ShowBuffOverlay == buffs.Checked) return;
            settings.ShowBuffOverlay = buffs.Checked;
            scene.Invalidate();
            Save();
        };
        Layer(buffs, 1);
        if (actions.ResetCombatPopup is { } resetCombatPopup)
        {
            var resetPopup = Btn("Reset popup position");
            resetPopup.AccessibleName = "Reset combat popup position";
            resetPopup.Click += (_, _) => resetCombatPopup();
            resetPopup.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            layers.Controls.Add(resetPopup, 0, 2);
        }

        // ---- overlay look
        Section("Overlay", "Radar appearance");
        var rotateRadar = Check("Rotate radar with camera", settings.RotateRadarWithCamera);
        rotateRadar.CheckedChanged += (_, _) => { settings.RotateRadarWithCamera = rotateRadar.Checked; Save(); };
        Full(rotateRadar);

        var range = Combo(OverlayWindow.Ranges.Select(r => $"{r} m"), Array.IndexOf(OverlayWindow.Ranges, settings.OverlayRangeM));
        RangeChanged = value =>
        {
            range.SelectedIndex = Array.IndexOf(OverlayWindow.Ranges, value);
            scene.Invalidate();
        };
        range.SelectedIndexChanged += (_, _) =>
        {
            if (range.SelectedIndex < 0 || settings.OverlayRangeM == OverlayWindow.Ranges[range.SelectedIndex]) return;
            settings.OverlayRangeM = OverlayWindow.Ranges[range.SelectedIndex];
            scene.Invalidate();
            Save();
        };
        Row("Zoom (or mouse wheel)", range);

        int[] scales = [75, 100, 125, 150, 175, 200, 225, 250];
        var scale = Combo(scales.Select(s => $"{s} %"), Array.IndexOf(scales, settings.OverlayScalePct));
        scale.SelectedIndexChanged += (_, _) => { settings.OverlayScalePct = scales[scale.SelectedIndex]; Save(); };
        Row("Size", scale);

        TrackBar Opacity(string label, int value, Action<int> set)
        {
            var bar = new TrackBar { Minimum = 40, Maximum = 100, TickFrequency = 10, SmallChange = 5, LargeChange = 10, Width = 200,
                Value = Math.Clamp(value, 40, 100), BackColor = Surface };
            var text = new Label { AutoSize = true, ForeColor = Muted, Text = $"{bar.Value} %", Margin = new Padding(6, 8, 0, 0) };
            bar.ValueChanged += (_, _) => { set(bar.Value); text.Text = $"{bar.Value} %"; Save(); };
            Row(label, Flow(bar, text));
            return bar;
        }
        Opacity("Overlay opacity", settings.OverlayOpacityPct, v => settings.OverlayOpacityPct = v);
        var listOpacity = Opacity("Enemy list opacity", settings.OverlayListOpacityPct ?? settings.OverlayOpacityPct,
            v => settings.OverlayListOpacityPct = v);
        listOpacity.Enabled = enemies.Checked; // without enemies there is no list below the radar
        enemies.CheckedChanged += (_, _) => listOpacity.Enabled = enemies.Checked;

        var north = Combo(Norths.Select(n => n.Text), Math.Max(0, Array.FindIndex(Norths, n => n.Value == actions.GetNorth())));
        north.SelectedIndexChanged += (_, _) => actions.SetNorth(Norths[north.SelectedIndex].Value);
        Row("North", north);
        Full(new Label { Text = "Adjust north if the radar does not match the minimap.",
            AutoSize = true, ForeColor = Muted, MaximumSize = new Size(420, 0), Margin = new Padding(0, 0, 0, 4) });

        var autoRift = Check("Auto Rift mode in Altgard and Verteron", settings.AutoRiftFilter);
        autoRift.CheckedChanged += (_, _) => { settings.AutoRiftFilter = autoRift.Checked; Save(); };
        Full(autoRift);

        var reset = Btn("Reset radar position");
        reset.Click += (_, _) => resetPosition();
        Full(reset);

        Section("Overlay", "Direction arrow");
        var officerSort = Combo(["Rank", "Distance (nearest first)"], settings.SortOfficerArrowsByDistance ? 1 : 0);
        officerSort.Width = 180;
        officerSort.AccessibleName = "Officer arrow sorting";
        officerSort.SelectedIndexChanged += (_, _) =>
        {
            settings.SortOfficerArrowsByDistance = officerSort.SelectedIndex == 1;
            Save();
        };
        Row("Officer arrow sorting", officerSort);

        var arrowHeight = new NumericUpDown
        {
            Minimum = -500, Maximum = 1000, Increment = 10, Width = 90,
            Value = Math.Clamp(settings.ArrowVerticalOffset, -500, 1000),
            BackColor = Field, ForeColor = Fg
        };
        arrowHeight.ValueChanged += (_, _) =>
        {
            settings.ArrowVerticalOffset = (int)arrowHeight.Value;
            Save();
        };
        Row("Arrow height offset (+ moves up)", arrowHeight);
        var resetArrow = Btn("Reset arrow position");
        resetArrow.Click += (_, _) => resetArrowPosition?.Invoke();
        if (heading is not null)
        {
            var calibrate = Btn("Find minimap");
            calibrate.Click += async (_, _) =>
            {
                calibrate.Enabled = false;
                try
                {
                    MessageBox.Show(this, "After clicking OK, you have five seconds to return to AION 2. "
                        + "Keep the minimap visible and slowly rotate the camera.", "Calibrate minimap");
                    base.Opacity = 0;
                    await Task.Delay(5000);
                    var result = await heading.CalibrateAsync();
                    base.Opacity = .95;
                    MessageBox.Show(this, result, "Calibrate minimap");
                }
                finally
                {
                    base.Opacity = .95;
                    calibrate.Enabled = true;
                }
            };
            Full(Flow(resetArrow, calibrate));
        }

        Section("PvE", "Ludra Bingo");
        var spawnGrid = Check("Show Ludra Bingo overlay", settings.ShowSpawnGridOverlay);
        spawnGrid.AccessibleDescription = "Shows the grid in Ludra for 30 seconds. Open settings in Ludra to move it.";
        spawnGrid.CheckedChanged += (_, _) => { settings.ShowSpawnGridOverlay = spawnGrid.Checked; Save(); };
        Full(spawnGrid);
        var safeTile = Check("Highlight safe tile on the ground (experimental)", settings.ShowLudraSafeTile);
        safeTile.AccessibleDescription = "Shows a green tile while the active Ludra Bingo floor is recognised in the game view.";
        safeTile.CheckedChanged += (_, _) => { settings.ShowLudraSafeTile = safeTile.Checked; Save(); };
        Full(safeTile);
        Full(new Label { Text = "Shows the detected grid in Ludra for 30 seconds. Open Options in Ludra to move the grid.",
            AutoSize = true, ForeColor = Muted, MaximumSize = new Size(480, 0) });

        Section("PvE", "Hidden Cube");
        var cubeArrow = Check("Show 3D cube arrow", settings.ShowCubeArrow);
        cubeArrow.CheckedChanged += (_, _) => { settings.ShowCubeArrow = cubeArrow.Checked; Save(); };
        var resetCube = Btn("Reset cube arrow position");
        resetCube.Click += (_, _) => resetCubeArrow?.Invoke();
        Full(Flow(cubeArrow, resetCube));
        var requireCubeKeys = Check("Only signal cubes when enough keys are in the inventory", settings.RequireCubeKeys);
        requireCubeKeys.CheckedChanged += (_, _) => { settings.RequireCubeKeys = requireCubeKeys.Checked; Save(); };
        Full(requireCubeKeys);

        Section("PvP", "Target HP");
        var enemyStats = Check("Show Target HP", settings.TargetHpEnabled);
        TargetStatsChanged = enabled => enemyStats.Checked = enabled;
        enemyStats.CheckedChanged += (_, _) =>
        {
            if (settings.TargetHpEnabled == enemyStats.Checked) return;
            settings.TargetHpEnabled = enemyStats.Checked;
            Save();
        };
        var resetEnemy = Btn("Reset target stats position");
        resetEnemy.Click += (_, _) => resetEnemyStats?.Invoke();
        Full(Flow(enemyStats, resetEnemy));
        var targetHpAllMaps = Check("Show Target HP on all maps", settings.ShowEnemyStats);
        targetHpAllMaps.CheckedChanged += (_, _) => { settings.ShowEnemyStats = targetHpAllMaps.Checked; Save(); };
        Full(targetHpAllMaps);

        // ---- visibility
        Section("Overlay", "Visibility");
        var focus = Check("Only while AION 2 is in the foreground", settings.OverlayOnlyWhenGameFocused);
        focus.CheckedChanged += (_, _) => { settings.OverlayOnlyWhenGameFocused = focus.Checked; Save(); };
        Full(focus);
        var menus = Check("Hide in menus while the cursor is visible", settings.OverlayHideInMenus);
        menus.CheckedChanged += (_, _) => { settings.OverlayHideInMenus = menus.Checked; Save(); };
        Full(menus);
        var admin = Check("Run as administrator to detect the Alt key", settings.OverlayAdminRights);
        admin.CheckedChanged += (_, _) => { settings.OverlayAdminRights = admin.Checked; Save(); };
        admin.Enabled = menus.Checked;
        menus.CheckedChanged += (_, _) => admin.Enabled = menus.Checked;
        admin.Margin = new Padding(20, 3, 0, 0);
        Full(admin);
        Full(new Label { Text = "Holding Alt in AION 2 shows the mouse cursor. Hrbtool needs " +
                                "administrator rights to detect Alt. Otherwise the overlay hides when the cursor appears. " +
                                "Windows will prompt on the next launch." +
                                (Elevation.IsElevated ? "" : "\nHrbtool is currently running without administrator rights."),
            AutoSize = true, ForeColor = Muted, MaximumSize = new Size(400, 0), Margin = new Padding(20, 0, 0, 4) });

        // ---- updates (single exe only)
        if (actions.Updater is { } updater)
        {
            Section("App", "Updates");
            var auto = Check("Check GitHub for updates at startup and every 6 hours", settings.UpdateCheckEnabled);
            auto.CheckedChanged += (_, _) => updater.SetEnabled(auto.Checked);
            Full(auto);
            var state = new Label { AutoSize = true, ForeColor = Muted, MaximumSize = new Size(420, 0), Margin = new Padding(0, 2, 0, 2) };
            var check = Btn("Check now");
            check.Click += (_, _) => _ = updater.CheckAsync();
            var install = Btn("Install update");
            install.Click += (_, _) => confirmUpdate();
            var page = Btn("GitHub releases");
            page.Click += (_, _) => updater.OpenPage();
            void Refresh()
            {
                state.Text = $"Installed: {Updater.Current.ToString(3)} · {updater.State}";
                check.Enabled = !updater.Installing;
                install.Enabled = updater.Available is not null && !updater.Installing;
            }
            void OnChanged()
            {
                try
                {
                    if (IsHandleCreated) BeginInvoke(Refresh);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                    // the window is closing
                }
            }
            Refresh();
            updater.Changed += OnChanged;
            Disposed += (_, _) => updater.Changed -= OnChanged;
            Full(state);
            Full(Flow(check, install, page));
        }

        // ---- actions
        Section("Capture", "Network capture");
        var captures = Btn("Open captures folder");
        captures.Click += (_, _) => actions.OpenCaptures();
        Full(captures);
        if (actions.SetNetworkDebug is { } setDebug && actions.IsNetworkDebugActive is { } isDebugActive)
        {
            var debug = Btn("");
            var unfiltered = new CheckBox { Text = "Capture all traffic on the active adapter", AutoSize = true, ForeColor = Fg };
            void RefreshDebug()
            {
                var active = isDebugActive();
                debug.Text = active ? "Stop network debug capture" : "Start network debug capture";
                unfiltered.Enabled = !active;
            }
            RefreshDebug();
            debug.Click += (_, _) =>
            {
                if (!setDebug(!isDebugActive(), unfiltered.Checked))
                    MessageBox.Show(this, "Could not change network logging. See radar.log for details.", "Hrbtool");
                RefreshDebug();
            };
            Full(unfiltered);
            Full(debug);
        }
        Section("App", "Keyboard shortcuts");
        Row("Toggle overlay", new Label { Text = "Ctrl + Shift + F10", AutoSize = true, ForeColor = Muted });
        Row("Open options", new Label { Text = "Ctrl + Shift + F11", AutoSize = true, ForeColor = Muted });
        Row("Change zoom", new Label { Text = "Ctrl + Shift + F12", AutoSize = true, ForeColor = Muted });

        var quit = Btn("Quit Hrbtool");
        quit.ForeColor = Danger;
        quit.FlatAppearance.BorderColor = Danger;
        quit.Click += (_, _) => { Close(); actions.Quit(); };
        var close = Btn("Close");
        close.BackColor = Palette.Selected;
        close.ForeColor = Accent;
        close.FlatAppearance.BorderColor = Accent;
        close.Click += (_, _) => Close();
        var bottom = Flow(close, quit);
        bottom.Dock = DockStyle.Fill;
        bottom.FlowDirection = FlowDirection.RightToLeft;
        bottom.Padding = new Padding(0, 6, 0, 6);
        bottom.Margin = Padding.Empty;
        shell.Controls.Add(bottom, 0, 3);
        AcceptButton = close;
        CancelButton = close;

        Controls.Add(shell);
        ShowUpdates = () =>
        {
            SelectPage("App");
            pageByGroup["App"].Page.AutoScrollPosition = Point.Empty;
        };
        SelectPage("Overlay");
    }

    internal Action<bool> PlayerListVisibilityChanged { get; }
    internal Action<bool> RankPopupChanged { get; }
    internal Action<bool> BuffOverlayChanged { get; }
    internal Action<int> RangeChanged { get; }
    internal Action<bool> TargetStatsChanged { get; }
    internal Action ShowUpdates { get; }

    public static void SavePng(string path, RadarSettings settings, OverlayActions actions)
    {
        var t = new Thread(() =>
        {
            // Controls are only created when the window is shown: show it far off-screen, without taking the focus.
            using var heading = new MinimapHeading(settings);
            using var form = new SettingsForm(settings, actions, () => { }, () => { }, () => { }, heading, () => { })
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-30_000, -30_000),
                ShowInTaskbar = false,
                _preview = true,
            };
            form.Show();
            Application.DoEvents();
            using var bmp = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
    }

    private static StudioToggle Check(string text, bool value) =>
        new() { Text = text, Checked = value, AutoSize = true, ForeColor = Fg, BackColor = Surface, Margin = new Padding(0, 3, 0, 3) };

    private static Button Btn(string text)
    {
        var b = new StudioButton { Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Palette.Background, ForeColor = Fg,
            Padding = new Padding(9, 5, 9, 5) };
        b.FlatAppearance.BorderColor = Palette.Line;
        b.FlatAppearance.MouseOverBackColor = Palette.Selected;
        return b;
    }

    private static StudioChoice Combo(IEnumerable<string> items, int selected) => new(items, selected);

    private static FlowLayoutPanel Flow(params Control[] controls)
    {
        var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Color.Transparent, Margin = new Padding(0) };
        foreach (var c in controls)
        {
            c.Margin = new Padding(0, 3, 8, 3);
            f.Controls.Add(c);
        }
        return f;
    }
}
