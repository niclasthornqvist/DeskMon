using System;
using System.Windows;
using System.Windows.Media;

namespace DeskMon.Ui;

/// <summary>
/// Fills the gap between the pictures window and the notes it is docked to,
/// top to bottom, in the panels' own colour - with an accent line down the
/// middle where the two meet. With the facing corners of both panels squared
/// (see PicturesWindow.ShowJoint), the pair is one shape with a seam rather
/// than two windows side by side. Two small hinges were tried first and still
/// read as two windows floating apart.
///
/// Drawn by the pictures window in a see-through strip on the side facing the
/// notes, since only one of the two windows can draw in the gap between them.
/// The strip is the gap plus <see cref="Reach"/> either side, so the drawing
/// is the same whichever side the window docks on. Never takes a click.
/// </summary>
public sealed class DockSeam : FrameworkElement
{
    /// <summary>The strip's room past the gap on each side, over each panel's border - left empty, but kept so the gap's edges land on whole pixels inside the strip.</summary>
    public const double Reach = 2;

    /// <summary>How far the accent line stays in from the top and bottom, where it fades out - a seam, not a rule through the outline.</summary>
    private const double LineInset = 14;

    private readonly UiTheme _theme;

    public DockSeam(UiTheme theme)
    {
        _theme = theme;
        IsHitTestVisible = false;   // the strip must not take clicks meant for the notes' edge
    }

    // Made once per look rather than per render: the pair is resized by
    // dragging, and each step of the drag redraws this.
    private Brush? _line;
    private Pen? _outline;

    /// <summary>For a theme change: the pens hold the old colours, and a new colour moves no layout, so nothing else would redraw it.</summary>
    public void Refresh()
    {
        _line = null;
        _outline = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        double gap = w - 2 * Reach;
        if (gap <= 0 || h < 2 * LineInset)
            return;

        MakePens();

        // The gap filled in the panels' own background, the same brush and
        // see-through, so the fill can't be told from the panels beside it.
        dc.DrawRectangle(_theme.NotesBackground, null, new Rect(Reach, 0, gap, h));

        // The outline carried across the gap at the top and bottom, so the
        // two borders run on into each other round the joined shape.
        dc.DrawLine(_outline, new Point(Reach, 0.5), new Point(Reach + gap, 0.5));
        dc.DrawLine(_outline, new Point(Reach, h - 0.5), new Point(Reach + gap, h - 0.5));

        // The seam: 2 px down the middle of the gap, faded at the ends. A
        // filled rectangle rather than a pen's line: the fade is relative to
        // the shape's bounds, which a line has no width of, and as a fill it
        // fits whatever height the pair has.
        double x = Math.Round(Reach + gap / 2);
        dc.DrawRectangle(_line, null, new Rect(x - 1, LineInset, 2, h - 2 * LineInset));
    }

    private void MakePens()
    {
        if (_line is not null)
            return;

        var accent = _theme.AccentColor;
        var fade = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0x00, accent.R, accent.G, accent.B), 0),
            new(Color.FromArgb(0xC0, accent.R, accent.G, accent.B), 0.12),
            new(Color.FromArgb(0xC0, accent.R, accent.G, accent.B), 0.88),
            new(Color.FromArgb(0x00, accent.R, accent.G, accent.B), 1),
        }, new Point(0, 0), new Point(0, 1));
        fade.Freeze();
        _line = fade;

        _outline = new Pen(_theme.Border, 1);
        _outline.Freeze();
    }
}
