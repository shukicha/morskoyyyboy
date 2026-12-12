using System.ComponentModel;
using System.Drawing.Drawing2D;
using SeaBattle.Shared;

namespace SeaBattle.Client;

internal static class Palette
{
    public static readonly Color Background = Color.FromArgb(13, 23, 36);
    public static readonly Color Panel = Color.FromArgb(22, 38, 55);
    public static readonly Color Water = Color.FromArgb(26, 49, 69);
    public static readonly Color Text = Color.FromArgb(230, 241, 249);
    public static readonly Color Muted = Color.FromArgb(158, 182, 199);
    public static readonly Color Accent = Color.FromArgb(99, 222, 205);
    public static readonly Color Ship = Color.FromArgb(67, 169, 158);
    public static readonly Color Hit = Color.FromArgb(255, 170, 102);
    public static readonly Color Sunk = Color.FromArgb(244, 115, 124);
}

internal sealed class BoardControl : Control
{
    private (int X, int Y)? hover;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public CellMark[] Board { get; set; } = new CellMark[FleetRules.Size * FleetRules.Size];
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<int, int, (ShipPlacement Ship, bool Valid)?>? PlacementPreview { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool CanShoot { get; set; }
    public event Action<int, int, MouseButtons>? CellClicked;

    public BoardControl(string description)
    {
        AccessibleName = description;
        BackColor = Palette.Panel;
        ForeColor = Palette.Muted;
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var (left, top, size) = Geometry();
        if (size < 2)
            return;

        using var water = new SolidBrush(Palette.Water);
        using var ship = new SolidBrush(Palette.Ship);
        using var hit = new SolidBrush(Palette.Hit);
        using var sunk = new SolidBrush(Palette.Sunk);
        using var miss = new SolidBrush(Palette.Muted);
        using var cross = new Pen(Palette.Background, Math.Max(1f, size / 13f));
        using var hoverPen = new Pen(Palette.Accent, 2);
        using var validPreview = new SolidBrush(Color.FromArgb(120, Palette.Accent));
        using var invalidPreview = new SolidBrush(Color.FromArgb(150, Palette.Sunk));
        var preview = hover is { } position ? PlacementPreview?.Invoke(position.X, position.Y) : null;
        var previewCells = preview?.Ship.Cells().ToHashSet();
        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

        for (int i = 0; i < FleetRules.Size; i++)
        {
            TextRenderer.DrawText(e.Graphics, FleetRules.Columns[i].ToString(), Font,
                new Rectangle(left + i * size, top - size, size, size), ForeColor, flags);
            TextRenderer.DrawText(e.Graphics, (i + 1).ToString(), Font,
                new Rectangle(left - size, top + i * size, size, size), ForeColor, flags);
        }

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        for (int y = 0; y < FleetRules.Size; y++)
        {
            for (int x = 0; x < FleetRules.Size; x++)
            {
                var cell = new Rectangle(left + x * size, top + y * size, size - 2, size - 2);
                CellMark mark = Board[FleetRules.Index(x, y)];
                SolidBrush brush = mark switch
                {
                    CellMark.Ship => ship,
                    CellMark.Hit => hit,
                    CellMark.Sunk => sunk,
                    _ => water
                };
                e.Graphics.FillRectangle(brush, cell);

                int inset = size / 3;
                if (mark == CellMark.Miss)
                    e.Graphics.FillEllipse(miss, cell.X + inset, cell.Y + inset,
                        cell.Width - 2 * inset, cell.Height - 2 * inset);
                if (mark is CellMark.Hit or CellMark.Sunk)
                {
                    e.Graphics.DrawLine(cross, cell.Left + inset, cell.Top + inset, cell.Right - inset, cell.Bottom - inset);
                    e.Graphics.DrawLine(cross, cell.Right - inset, cell.Top + inset, cell.Left + inset, cell.Bottom - inset);
                }

                if (previewCells?.Contains((x, y)) == true)
                    e.Graphics.FillRectangle(preview!.Value.Valid ? validPreview : invalidPreview, cell);
                if (CanShoot && mark == CellMark.Unknown && hover == (x, y))
                    e.Graphics.DrawRectangle(hoverPen, cell);
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = HitTest(e.Location);
        bool clickable = position is { } cell &&
            (PlacementPreview is not null || CanShoot && Board[FleetRules.Index(cell.X, cell.Y)] == CellMark.Unknown);
        Cursor = clickable ? Cursors.Hand : Cursors.Default;
        if (position == hover)
            return;
        hover = position;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover = null;
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (HitTest(e.Location) is { } cell)
            CellClicked?.Invoke(cell.X, cell.Y, e.Button);
    }

    private (int X, int Y)? HitTest(Point point)
    {
        var (left, top, size) = Geometry();
        if (size == 0 || point.X < left || point.Y < top)
            return null;
        int x = (point.X - left) / size;
        int y = (point.Y - top) / size;
        return FleetRules.InBounds(x, y) ? (x, y) : null;
    }

    private (int Left, int Top, int Size) Geometry()
    {
        int size = Math.Min(Width, Height) / (FleetRules.Size + 1);
        return ((Width - size * (FleetRules.Size + 1)) / 2 + size,
                (Height - size * (FleetRules.Size + 1)) / 2 + size, size);
    }
}
