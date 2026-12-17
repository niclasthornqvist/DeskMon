using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskMon.Ui;

/// <summary>
/// The widget's frame details: a soft sheen along the top, a thin dark line just inside its border and
/// accent-coloured brackets on the four corners. Laid over the widget's own
/// 1 px border, which <see cref="Outline"/> shades from lit at the top to dim
/// at the bottom, so the panel reads as a raised pane rather than a flat box.
///
/// Drawn in one element rather than in XAML: the brackets have to follow the
/// corner radius setting, and an arc with straight legs is a path that a
/// Border can't express. Only the widget has it - the windows are for reading
/// and stay plain.
/// </summary>
public sealed class WidgetEdge : FrameworkElement
{
    private readonly Border _panel;
    private readonly UiTheme _theme;

    /// <summary>How far each bracket's legs run on past the curve of its corner.</summary>
    private const double Leg = 12;

    /// <summary>How far down the top sheen fades out - about the toolbar's height.</summary>
    private const double Sheen = 34;

    /// <summary>How strongly the corner brackets show, 0-1: enough to frame the widget without pulling the eye.</summary>
    private const double BracketOpacity = 0.6;

    public WidgetEdge(Border panel, UiTheme theme)
    {
        _panel = panel;
        _theme = theme;

        // Over the panel's padding and onto its border line: this sits inside
        // the border like any child, and the brackets belong on the edge itself.
        var pad = panel.Padding;
        var line = panel.BorderThickness;
        Margin = new Thickness(-(pad.Left + line.Left), -(pad.Top + line.Top),
                               -(pad.Right + line.Right), -(pad.Bottom + line.Bottom));
        IsHitTestVisible = false;   // the widget is dragged by its edge too
    }

    /// <summary>
    /// The widget's border brush: the border colour, brighter along the top
    /// and dimmer at the bottom, like light falling from above. From the
    /// theme's colour rather than fixed shades, so a theme's own border still
    /// decides how strong the edge is.
    /// </summary>
    public static Brush Outline(Brush border)
    {
        if (border is not SolidColorBrush solid)
            return border;   // nothing to shade - a theme gave a gradient of its own

        var c = solid.Color;
        Color At(double scale) => Color.FromArgb((byte)Math.Clamp(c.A * scale, 0, 255), c.R, c.G, c.B);

        var brush = new LinearGradientBrush(new GradientStopCollection
        {
            new(At(2.2), 0),
            new(At(1.0), 0.35),
            new(At(0.55), 1),
        }, new Point(0, 0), new Point(0, 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>Redraws for a theme or corner radius change - neither moves the layout, so nothing else would.</summary>
    // The kept pens and sheen are let go too: they hold the old accent and
    // the old light or dark, and OnRender makes them again from the theme.
    public void Refresh()
    {
        _innerPen = null;
        _bracketPen = null;
        _sheen = null;
        InvalidateVisual();
    }

    // Kept between renders and remade only by Refresh (the sheen also for a
    // new band height): the widget redraws this on every frame of an
    // animated fold, as its size changes, and each frame built them anew.
    private Pen? _innerPen;
    private Pen? _bracketPen;
    private Brush? _sheen;
    private double _sheenBand;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        double r = _panel.CornerRadius.TopLeft;
        if (w < 4 || h < 4)
            return;

        // The sheen: a faint white wash inside the top edge, gone by the
        // toolbar's bottom, as light from above would catch a pane of glass.
        // Fixed in pixels rather than relative, so it doesn't stretch down
        // over the readings when a list unfolds and the widget gets taller.
        // Kept faint: it is laid over the toolbar's text, which must still
        // read. Drawn first so the dark line and brackets stay crisp on top.
        double band = Math.Min(Sheen, h / 2);
        if (_sheen is null || band != _sheenBand)
        {
            var sheen = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0x1C, 255, 255, 255), 0),
                new(Color.FromArgb(0x0A, 255, 255, 255), 0.4),
                new(Color.FromArgb(0x00, 255, 255, 255), 1),
            }, new Point(0, 2), new Point(0, 2 + band)) { MappingMode = BrushMappingMode.Absolute };
            sheen.Freeze();
            _sheen = sheen;
            _sheenBand = band;
        }
        double sr = Math.Max(0, r - 2);
        dc.DrawRoundedRectangle(_sheen, null, new Rect(2, 2, w - 4, h - 4), sr, sr);

        // The dark line: 1 px at 1..2, just inside the border, so the edge
        // still separates from a bright wallpaper or game behind it. White on
        // a light widget, where a dark line would just thicken the border -
        // the widget's own colour, not the windows' (UiTheme.IsLight): this
        // is drawn over the widget, and a custom look can pair the two apart.
        if (_innerPen is null)
        {
            _innerPen = new Pen(new SolidColorBrush(_theme.WidgetIsLight ? Color.FromArgb(0x99, 255, 255, 255)
                                                                         : Color.FromArgb(0x59, 0, 0, 0)), 1);
            _innerPen.Freeze();
        }
        double ir = Math.Max(0, r - 1.5);
        dc.DrawRoundedRectangle(null, _innerPen, new Rect(1.5, 1.5, w - 3, h - 3), ir, ir);

        // The brackets: 2 px centred on 1, covering the border and the dark
        // line, in the heading accent so the frame matches the section titles
        // - top in the start colour, bottom in the end one. Legs are clamped so
        // a very short widget doesn't get brackets that meet in the middle.
        double br = Math.Max(0, r - 1);
        double leg = Math.Max(0, Math.Min(Leg, Math.Min(w, h) / 2 - br - 4));
        if (_bracketPen is null)
        {
            _bracketPen = new Pen(_theme.SectionAccent, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            _bracketPen.Freeze();
        }

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            const double i = 1;   // the pen's centre line
            double right = w - i, bottom = h - i;
            var size = new Size(br, br);

            void Corner(Point start, Point arcFrom, Point arcTo, Point end)
            {
                g.BeginFigure(start, false, false);
                g.LineTo(arcFrom, true, false);
                g.ArcTo(arcTo, size, 0, false, SweepDirection.Clockwise, true, true);
                g.LineTo(end, true, false);
            }

            Corner(new(i, i + br + leg), new(i, i + br), new(i + br, i), new(i + br + leg, i));
            Corner(new(right - br - leg, i), new(right - br, i), new(right, i + br), new(right, i + br + leg));
            Corner(new(right, bottom - br - leg), new(right, bottom - br), new(right - br, bottom), new(right - br - leg, bottom));
            Corner(new(i + br + leg, bottom), new(i + br, bottom), new(i, bottom - br), new(i, bottom - br - leg));
        }
        geometry.Freeze();

        // A relative gradient spans the whole path's bounds - the full height
        // of the widget - which is what puts start at the top, end at the bottom.
        // Toned down: at full strength the accent outshone the readings and
        // drew the eye to the corners instead of the numbers.
        dc.PushOpacity(BracketOpacity);
        dc.DrawGeometry(null, _bracketPen, geometry);
        dc.Pop();
    }
}
