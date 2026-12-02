using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace VoiceOnly.UI;

/// <summary>
/// Renders the primary large action button with a standard neutral fill and a transparent-center
/// neon green glowing inner frame inset several pixels from the outer edge.
/// </summary>
internal sealed class NeonFrameButton : Control
{
    const bool IsLogEnabled = true;

    bool _isHovered;
    bool _isPressed;
    bool _neonActive = true;

    /// <summary>Initializes buffered custom painting and keyboard/mouse styles.</summary>
    public NeonFrameButton()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.Selectable,
            true);

        Font = new Font("Segoe UI Semibold", 18f, FontStyle.Bold, GraphicsUnit.Point);
        ForeColor = Color.FromArgb(240, 244, 248);
        BackColor = Color.FromArgb(28, 30, 35);
        Cursor = Cursors.Hand;
        Size = new Size(360, 136);
    }

    /// <summary>Gets or sets whether the inner frame renders with active neon green luminescence.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool NeonActive
    {
        get => _neonActive;
        set
        {
            if (_neonActive == value) return;
            _neonActive = value;
            Invalidate();
        }
    }

    /// <inheritdoc />
    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        if (!Enabled)
        {
            _isHovered = false;
            _isPressed = false;
        }
        Invalidate();
    }

    /// <inheritdoc />
    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (Enabled) { _isHovered = true; Invalidate(); }
    }

    /// <inheritdoc />
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _isHovered = false;
        _isPressed = false;
        Invalidate();
    }

    /// <inheritdoc />
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (Enabled && e.Button == MouseButtons.Left)
        {
            Focus();
            _isPressed = true;
            Invalidate();
        }
    }

    /// <inheritdoc />
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_isPressed && e.Button == MouseButtons.Left)
        {
            _isPressed = false;
            Invalidate();
        }
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
        {
            _isPressed = true;
            Invalidate();
        }
    }

    /// <inheritdoc />
    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_isPressed && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
        {
            _isPressed = false;
            Invalidate();
            OnClick(EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Parent?.BackColor ?? BackColor);

        float dpiScale = DeviceDpi / 96f;
        float outerPad = 2f * dpiScale;
        RectangleF outerRect = new(
            outerPad,
            outerPad,
            Width - outerPad * 2f - 1f,
            Height - outerPad * 2f - 1f);
        if (outerRect.Width <= 16f || outerRect.Height <= 16f)
            return;

        float outerRadius = 12f * dpiScale;

        // 1. Normal default button surface fill (center remains clean default neutral color)
        Color surfaceColor = !Enabled
            ? Color.FromArgb(38, 40, 45)
            : _isPressed
                ? Color.FromArgb(35, 38, 44)
                : _isHovered
                    ? Color.FromArgb(50, 54, 62)
                    : Color.FromArgb(43, 46, 53);

        Color outerBorderColor = !Enabled
            ? Color.FromArgb(62, 66, 74)
            : Color.FromArgb(78, 84, 96);

        using (GraphicsPath outerPath = CreateRoundedRect(outerRect, outerRadius))
        using (var surfaceBrush = new SolidBrush(surfaceColor))
        using (var outerPen = new Pen(outerBorderColor, 1.2f * dpiScale))
        {
            g.FillPath(surfaceBrush, outerPath);
            g.DrawPath(outerPen, outerPath);
        }

        // 2. Transparent-center inner frame inset several pixels inside the outer button edge
        float inset = 9f * dpiScale;
        RectangleF innerRect = new(
            outerRect.X + inset,
            outerRect.Y + inset,
            outerRect.Width - inset * 2f,
            outerRect.Height - inset * 2f);
        float innerRadius = Math.Max(4f * dpiScale, outerRadius - 4f * dpiScale);

        if (innerRect.Width > 8f && innerRect.Height > 8f)
        {
            using GraphicsPath innerPath = CreateRoundedRect(innerRect, innerRadius);

            if (Enabled && _neonActive)
            {
                float boost = _isHovered ? 1.15f : 1.0f;
                DrawNeonLayer(g, innerPath, Color.FromArgb(ClampAlpha(20 * boost), 32, 255, 105), 11.5f * dpiScale);
                DrawNeonLayer(g, innerPath, Color.FromArgb(ClampAlpha(44 * boost), 40, 255, 112), 7.5f * dpiScale);
                DrawNeonLayer(g, innerPath, Color.FromArgb(ClampAlpha(92 * boost), 52, 255, 122), 4.2f * dpiScale);
                DrawNeonLayer(g, innerPath, Color.FromArgb(ClampAlpha(195 * boost), 76, 255, 140), 2.2f * dpiScale);
                DrawNeonLayer(g, innerPath, Color.FromArgb(255, 195, 255, 215), 1.15f * dpiScale);
            }
            else
            {
                using var passivePen = new Pen(Color.FromArgb(88, 93, 102), 1.5f * dpiScale);
                g.DrawPath(passivePen, innerPath);
            }
        }

        // 3. Centered button label
        Color textColor = Enabled
            ? ForeColor
            : Color.FromArgb(142, 148, 158);

        TextRenderer.DrawText(
            g,
            Text,
            Font,
            Rectangle.Round(outerRect),
            textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    static void DrawNeonLayer(Graphics g, GraphicsPath path, Color color, float width)
    {
        using var pen = new Pen(color, width) { LineJoin = LineJoin.Round };
        g.DrawPath(pen, path);
    }

    static int ClampAlpha(float value) => (int)Math.Clamp(value, 0f, 255f);

    static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180f, 90f);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270f, 90f);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0f, 90f);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }
}
