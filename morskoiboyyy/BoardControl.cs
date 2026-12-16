using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SeaBattle.Shared;

namespace SeaBattle.Client;

/// <summary>Цвета интерфейса (тёмная морская тема).</summary>
internal static class Palette
{
    public static readonly Color Background = Color.FromRgb(13, 23, 36);
    public static readonly Color Panel = Color.FromRgb(22, 38, 55);
    public static readonly Color Water = Color.FromRgb(26, 49, 69);
    public static readonly Color Text = Color.FromRgb(230, 241, 249);
    public static readonly Color Muted = Color.FromRgb(158, 182, 199);
    public static readonly Color Accent = Color.FromRgb(99, 222, 205);
    public static readonly Color Ship = Color.FromRgb(67, 169, 158);
    public static readonly Color Hit = Color.FromRgb(255, 170, 102);
    public static readonly Color Sunk = Color.FromRgb(244, 115, 124);

    public static SolidColorBrush Brush(Color color) => new(color);
}

/// <summary>
/// Поле 10×10: отрисовка клеток, превью расстановки, клики ЛКМ/ПКМ.
/// Работает и на Linux, и на Windows (Avalonia).
/// </summary>
internal sealed class BoardControl : Control
{
    private (int X, int Y)? hover;

    public CellMark[] Board { get; set; } = new CellMark[FleetRules.Size * FleetRules.Size];
    public Func<int, int, (ShipPlacement Ship, bool Valid)?>? PlacementPreview { get; set; }
    public bool CanShoot { get; set; }
    public event Action<int, int, bool>? CellClicked; // x, y, isRightButton

    public BoardControl()
    {
        ClipToBounds = true;
        Focusable = false;
        MinWidth = 220;
        MinHeight = 220;
    }

    public override void Render(DrawingContext context)
    {
        var (left, top, size) = Geometry();
        if (size < 2)
            return;

        var water = Palette.Brush(Palette.Water);
        var ship = Palette.Brush(Palette.Ship);
        var hit = Palette.Brush(Palette.Hit);
        var sunk = Palette.Brush(Palette.Sunk);
        var miss = Palette.Brush(Palette.Muted);
        var text = Palette.Brush(Palette.Muted);
        var cross = new Pen(Palette.Brush(Palette.Background), Math.Max(1.0, size / 13.0));
        var hoverPen = new Pen(Palette.Brush(Palette.Accent), 2);
        var validPreview = new SolidColorBrush(Color.FromArgb(120, Palette.Accent.R, Palette.Accent.G, Palette.Accent.B));
        var invalidPreview = new SolidColorBrush(Color.FromArgb(150, Palette.Sunk.R, Palette.Sunk.G, Palette.Sunk.B));

        var preview = hover is { } position ? PlacementPreview?.Invoke(position.X, position.Y) : null;
        var previewCells = preview?.Ship.Cells().ToHashSet();
        var typeface = new Typeface("Inter");

        for (int i = 0; i < FleetRules.Size; i++)
        {
            DrawCenteredText(context, FleetRules.Columns[i].ToString(),
                new Rect(left + i * size, top - size, size, size), text, typeface, size * 0.35);
            DrawCenteredText(context, (i + 1).ToString(),
                new Rect(left - size, top + i * size, size, size), text, typeface, size * 0.35);
        }

        for (int y = 0; y < FleetRules.Size; y++)
        {
            for (int x = 0; x < FleetRules.Size; x++)
            {
                var cell = new Rect(left + x * size, top + y * size, size - 2, size - 2);
                CellMark mark = Board[FleetRules.Index(x, y)];
                IBrush brush = mark switch
                {
                    CellMark.Ship => ship,
                    CellMark.Hit => hit,
                    CellMark.Sunk => sunk,
                    _ => water
                };
                context.FillRectangle(brush, cell);

                double inset = size / 3.0;
                if (mark == CellMark.Miss)
                    context.DrawEllipse(miss, null,
                        new Rect(cell.X + inset, cell.Y + inset, cell.Width - 2 * inset, cell.Height - 2 * inset));

                if (mark is CellMark.Hit or CellMark.Sunk)
                {
                    context.DrawLine(cross,
                        new Point(cell.Left + inset, cell.Top + inset),
                        new Point(cell.Right - inset, cell.Bottom - inset));
                    context.DrawLine(cross,
                        new Point(cell.Right - inset, cell.Top + inset),
                        new Point(cell.Left + inset, cell.Bottom - inset));
                }

                if (previewCells?.Contains((x, y)) == true)
                    context.FillRectangle(preview!.Value.Valid ? validPreview : invalidPreview, cell);

                if (CanShoot && mark == CellMark.Unknown && hover == (x, y))
                    context.DrawRectangle(null, hoverPen, cell);
            }
        }
    }

    private static void DrawCenteredText(DrawingContext context, string text, Rect rect,
        IBrush brush, Typeface typeface, double fontSize)
    {
        var formatted = new FormattedText(
            text, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, typeface, Math.Max(8, fontSize), brush);
        var origin = new Point(
            rect.X + (rect.Width - formatted.Width) / 2,
            rect.Y + (rect.Height - formatted.Height) / 2);
        context.DrawText(formatted, origin);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var position = HitTest(e.GetPosition(this));
        bool clickable = position is { } cell &&
            (PlacementPreview is not null ||
             CanShoot && Board[FleetRules.Index(cell.X, cell.Y)] == CellMark.Unknown);
        Cursor = clickable ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        if (position == hover)
            return;
        hover = position;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        hover = null;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (HitTest(e.GetPosition(this)) is not { } cell)
            return;

        var props = e.GetCurrentPoint(this).Properties;
        bool left = props.IsLeftButtonPressed;
        bool right = props.IsRightButtonPressed;
        // На Linux удобный запасной вариант убрать корабль: Ctrl+ЛКМ
        if (left && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            right = true;
            left = false;
        }
        if (left || right)
            CellClicked?.Invoke(cell.X, cell.Y, right);
    }

    private (int X, int Y)? HitTest(Point point)
    {
        var (left, top, size) = Geometry();
        if (size == 0 || point.X < left || point.Y < top)
            return null;
        int x = (int)((point.X - left) / size);
        int y = (int)((point.Y - top) / size);
        return FleetRules.InBounds(x, y) ? (x, y) : null;
    }

    private (double Left, double Top, double Size) Geometry()
    {
        double size = Math.Min(Bounds.Width, Bounds.Height) / (FleetRules.Size + 1);
        return ((Bounds.Width - size * (FleetRules.Size + 1)) / 2 + size,
                (Bounds.Height - size * (FleetRules.Size + 1)) / 2 + size, size);
    }
}
