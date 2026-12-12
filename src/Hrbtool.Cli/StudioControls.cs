using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Hrbtool.Cli;

internal sealed class StudioScrollPanel : Panel
{
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowTheme(Handle, "DarkMode_Explorer", null);
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr window, string theme, string? subId);
}

internal class StudioButton : Button
{
    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width < 2 || Height < 2) return;
        using var shape = new GraphicsPath();
        var diameter = Math.Min(8 * DeviceDpi / 96f, Math.Min(Width, Height));
        shape.AddRoundedRectangle(ClientRectangle, new SizeF(diameter, diameter));
        var previous = Region;
        Region = new Region(shape);
        previous?.Dispose();
    }
}

internal sealed class StudioToggle : CheckBox
{
    public StudioToggle()
    {
        Appearance = Appearance.Button;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        FlatAppearance.MouseOverBackColor = Palette.Selected;
        FlatAppearance.CheckedBackColor = Palette.Background;
        FlatAppearance.MouseDownBackColor = Palette.Field;
        TextAlign = ContentAlignment.MiddleLeft;
        ImageAlign = ContentAlignment.MiddleLeft;
        TextImageRelation = TextImageRelation.ImageBeforeText;
        Padding = new Padding(3, 4, 3, 4);
        UpdateSwitch();
    }

    public void AlignSwitchRight()
    {
        ImageAlign = ContentAlignment.MiddleRight;
        TextImageRelation = TextImageRelation.TextBeforeImage;
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var size = base.GetPreferredSize(proposedSize);
        return new Size(size.Width + (int)Math.Ceiling(9 * DeviceDpi / 96f), size.Height);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateSwitch();
    }

    protected override void OnCheckedChanged(EventArgs e)
    {
        UpdateSwitch();
        base.OnCheckedChanged(e);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        UpdateSwitch();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        UpdateSwitch();
    }

    private void UpdateSwitch()
    {
        var scale = DeviceDpi / 96f;
        const int trackWidth = 28, trackHeight = 16, inset = 3, thumbSize = 10;
        var image = new Bitmap((int)Math.Ceiling((trackWidth + 8) * scale), (int)Math.Ceiling(trackHeight * scale));
        using (var graphics = Graphics.FromImage(image))
        {
            graphics.ScaleTransform(scale, scale);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var track = new GraphicsPath();
            track.AddRoundedRectangle(new RectangleF(4, 0, trackWidth, trackHeight), new SizeF(trackHeight, trackHeight));
            using var trackFill = new SolidBrush(Checked && Enabled ? Palette.Me : Palette.Line);
            using var thumbFill = new SolidBrush(Checked && Enabled ? Palette.Panel : Palette.Text);
            graphics.FillPath(trackFill, track);
            graphics.FillEllipse(thumbFill, 4 + (Checked ? trackWidth - thumbSize - inset : inset), inset, thumbSize, thumbSize);
        }
        var old = Image;
        Image = image;
        old?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            var old = Image;
            Image = null;
            old?.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class StudioChoice : StudioButton
{
    private readonly ContextMenuStrip _choices = new();
    private readonly string[] _items;
    private int _selectedIndex = -1;

    public StudioChoice(IEnumerable<string> items, int selected)
    {
        _items = items.ToArray();
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        FlatAppearance.MouseOverBackColor = Palette.Selected;
        BackColor = Palette.Field;
        ForeColor = Palette.Text;
        TextAlign = ContentAlignment.MiddleLeft;
        Padding = new Padding(8, 0, 4, 0);
        Size = new Size(140, 27);
        _choices.Renderer = new ToolStripProfessionalRenderer(new ChoiceColors());
        _choices.ShowImageMargin = false;
        for (var index = 0; index < _items.Length; index++)
        {
            var choiceIndex = index;
            var option = new ToolStripMenuItem(_items[index]);
            option.Click += (_, _) => SelectedIndex = choiceIndex;
            _choices.Items.Add(option);
        }
        SelectedIndex = Math.Clamp(selected, 0, _items.Length - 1);
    }

    public event EventHandler? SelectedIndexChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (value == _selectedIndex || (uint)value >= (uint)_items.Length) return;
            _selectedIndex = value;
            Text = _items[value] + "  ▾";
            AccessibleDescription = _items[value];
            for (var index = 0; index < _items.Length; index++)
                _choices.Items[index].ForeColor = index == value ? Palette.Me : Palette.Text;
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnClick(EventArgs e)
    {
        if (_choices.Visible) return;
        _choices.Font = Font;
        _choices.Show(this, new Point(0, Height));
        base.OnClick(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _choices.Dispose();
        base.Dispose(disposing);
    }

    private sealed class ChoiceColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Palette.Background;
        public override Color MenuBorder => Palette.Line;
        public override Color MenuItemBorder => Palette.Selected;
        public override Color MenuItemSelected => Palette.Selected;
    }
}
