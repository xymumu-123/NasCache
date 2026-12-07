using System.Drawing.Drawing2D;

namespace NasCache.Gui;

internal sealed class ToggleSwitch : Control
{
    private bool _checked;

    public ToggleSwitch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Width = 132;
        Height = 30;
        Cursor = Cursors.Hand;
        TabStop = true;
    }

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string LeftText { get; set; } = "读写";
    public string RightText { get; set; } = "只读";

    public event EventHandler? CheckedChanged;

    protected override void OnClick(EventArgs e)
    {
        Checked = !Checked;
        base.OnClick(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            Checked = !Checked;
            e.Handled = true;
            e.SuppressKeyPress = true;
        }

        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var track = RoundRect(rect, Height / 2);
        using var trackBrush = new SolidBrush(_checked
            ? Color.FromArgb(45, 125, 220)
            : Color.FromArgb(112, 118, 128));
        using var borderPen = new Pen(Color.FromArgb(170, 170, 170));
        g.FillPath(trackBrush, track);
        g.DrawPath(borderPen, track);

        var thumbSize = Height - 6;
        var thumbX = _checked ? rect.Right - thumbSize - 4 : rect.Left + 4;
        var thumbRect = new Rectangle(thumbX, 3, thumbSize, thumbSize);
        using var thumb = RoundRect(thumbRect, thumbSize / 2);
        using var thumbBrush = new SolidBrush(Color.White);
        using var thumbPen = new Pen(Color.FromArgb(150, 150, 150));
        g.FillPath(thumbBrush, thumb);
        g.DrawPath(thumbPen, thumb);

        using var activeFont = new Font(Font, FontStyle.Bold);
        var leftRect = new Rectangle(0, 0, Width / 2, Height);
        var rightRect = new Rectangle(Width / 2, 0, Width / 2, Height);
        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;

        TextRenderer.DrawText(g, LeftText, _checked ? Font : activeFont, leftRect,
            _checked ? Color.FromArgb(235, 235, 235) : Color.FromArgb(45, 45, 45), flags);
        TextRenderer.DrawText(g, RightText, _checked ? activeFont : Font, rightRect,
            _checked ? Color.FromArgb(45, 45, 45) : Color.FromArgb(235, 235, 235), flags);

        if (Focused)
        {
            using var focusPen = new Pen(Color.FromArgb(90, 150, 220));
            focusPen.DashStyle = DashStyle.Dot;
            g.DrawRectangle(focusPen, new Rectangle(1, 1, Width - 3, Height - 3));
        }
    }

    private static GraphicsPath RoundRect(Rectangle rect, int radius)
    {
        var diameter = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        radius = diameter / 2;

        var path = new GraphicsPath();
        path.AddArc(rect.Left, rect.Top, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter, rect.Top, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
