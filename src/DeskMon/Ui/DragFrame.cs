using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace DeskMon.Ui;

/// <summary>
/// A frame in the accent colour around the section being dragged by its
/// heading - heading and rows together - so it is plain which section is
/// moving and, as the panel reorders under the mouse, where it will land.
/// Lighting the heading alone left the rows looking as if they stayed behind.
///
/// An adorner rather than an element in the panel's XAML: it floats over the
/// rows without taking part in their layout, so showing it can never shift a
/// row or change the widget's measured width. It never takes a click.
/// </summary>
internal sealed class DragFrame : Adorner
{
    private Rect? _frame;

    public DragFrame(UIElement adorned) : base(adorned)
    {
        IsHitTestVisible = false;
    }

    /// <summary>
    /// Draws the frame at <paramref name="frame"/>, in the adorned element's
    /// coordinates, or takes it away with null. Ignores a call that changes
    /// nothing: the caller runs on every LayoutUpdated, and redrawing here
    /// raises another one - an endless loop without this check.
    /// </summary>
    public void Show(Rect? frame)
    {
        if (_frame == frame)
            return;

        _frame = frame;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        if (_frame is not { } frame)
            return;

        // Looked up on every draw rather than kept: the theme replaces these
        // brushes when the accent changes, and a kept one would go stale.
        var fill = TryFindResource("Theme.Accent.14") as Brush;
        var edge = TryFindResource("Theme.Accent.99") as Brush;

        // Half a pixel in, so the 1px edge lands on whole pixels rather than
        // blurring across two.
        frame.Inflate(-0.5, -0.5);
        drawing.DrawRoundedRectangle(fill, edge is null ? null : new Pen(edge, 1), frame, 5, 5);
    }
}
