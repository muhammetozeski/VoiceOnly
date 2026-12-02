using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace VoiceOnly.UI;

/// <summary>
/// Compact pill-shaped toggle switch with an adjacent caption for boolean preferences such as Auto Start.
/// </summary>
internal sealed class ToggleSwitchControl : Control
{
    const bool IsLogEnabled = true;

    bool _checked = true;
    bool _hovered;

    /// <summary>Raised when the user toggles <see cref="Checked"/>.</summary>
    public event EventHandler? CheckedChanged;

    /// <summary>Initializes the toggle switch appearance and mouse interaction.</summary>
    public ToggleSwitchControl()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.Selectable,
            true);

        Font = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
        ForeColor = Color.FromArgb(215, 220, 228);
        BackColor = Color.FromArgb(24, 26, 30);
        Cursor = Cursors.Hand;
        Size = new Size(165, 28);
    }

    /// <summary>Gets or sets whether the toggle is switched on.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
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

    /// <inheritdoc />
    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovered = true;
        Invalidate();
    }

    /// <inheritdoc />
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = false;
        Invalidate();
    }

    /// <inheritdoc />
    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (Enabled)
            Checked = !Checked;
    }

    /// <inheritdoc />
    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
            Checked = !Checked;
    }

    /// <inheritdoc />
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Parent?.BackColor ?? BackColor);

        float s = DeviceDpi / 96f;
        float trackW = 40f * s;
        float trackH = 20f * s;
        float trackY = (Height - trackH) / 2f;
        RectangleF trackRect = new(2f * s, trackY, trackW, trackH);

        Color trackFill = _checked
            ? (_hovered ? Color.FromArgb(46, 204, 104) : Color.FromArgb(38, 182, 92))
            : (_hovered ? Color.FromArgb(68, 73, 82) : Color.FromArgb(55, 59, 68));

        Color trackBorder = _checked
            ? Color.FromArgb(92, 255, 145)
            : Color.FromArgb(88, 94, 106);

        using (GraphicsPath trackPath = CreateCapsule(trackRect))
        using (var fillBrush = new SolidBrush(trackFill))
        using (var borderPen = new Pen(trackBorder, 1.1f * s))
        {
            g.FillPath(fillBrush, trackPath);
            g.DrawPath(borderPen, trackPath);
        }

        float knobPad = 3f * s;
        float knobDiameter = trackH - knobPad * 2f;
        float knobX = _checked
            ? trackRect.Right - knobPad - knobDiameter
            : trackRect.X + knobPad;
        RectangleF knobRect = new(knobX, trackRect.Y + knobPad, knobDiameter, knobDiameter);

        using (var knobBrush = new SolidBrush(Color.FromArgb(248, 250, 252)))
        {
            g.FillEllipse(knobBrush, knobRect);
        }

        int textLeft = (int)Math.Ceiling(trackRect.Right + 8f * s);
        Rectangle textBounds = new(textLeft, 0, Math.Max(10, Width - textLeft), Height);
        TextRenderer.DrawText(
            g,
            Text,
            Font,
            textBounds,
            ForeColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    static GraphicsPath CreateCapsule(RectangleF r)
    {
        var path = new GraphicsPath();
        float d = r.Height;
        path.AddArc(r.X, r.Y, d, d, 90f, 180f);
        path.AddArc(r.Right - d, r.Y, d, d, 270f, 180f);
        path.CloseFigure();
        return path;
    }
}
