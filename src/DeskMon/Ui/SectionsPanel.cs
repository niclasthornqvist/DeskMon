using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DeskMon.Metrics;

namespace DeskMon.Ui;

/// <summary>
/// Lays out the widget's rows: one under another, or with each section in a
/// column of its own, side by side - the WidgetLayout setting.
///
/// A panel rather than a second list of columns, so the widget keeps the one
/// flat list it has always drawn - heading, rows, heading, rows. Folding,
/// dragging a section, the detail rows and every row template work on that
/// list and never need to know which way it is laid out. In columns, a new
/// column starts at every section heading; the hardware names, which belong to
/// no section, are a column of their own at the start.
/// </summary>
internal sealed class SectionsPanel : Panel
{
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(bool), typeof(SectionsPanel),
        new FrameworkPropertyMetadata(false,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Side by side, a column per section; one under another when false.</summary>
    public bool Columns
    {
        get => (bool)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    public static readonly DependencyProperty SeparatorBrushProperty = DependencyProperty.Register(
        nameof(SeparatorBrush), typeof(Brush), typeof(SectionsPanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>
    /// The line between two columns - the theme's separator, as the line
    /// above each heading is when the sections are stacked. The headings
    /// leave theirs off in columns; this draws the upright one instead.
    /// </summary>
    public Brush? SeparatorBrush
    {
        get => (Brush?)GetValue(SeparatorBrushProperty);
        set => SetValue(SeparatorBrushProperty, value);
    }

    /// <summary>
    /// Rows that are in the list only to keep their column wide enough for
    /// them - a folded sensor list. In columns they count towards the width
    /// and nothing else: no height, not drawn. So unfolding a list fills room
    /// that was already there, instead of widening the strip and shifting
    /// every column to its right. Ignored when stacked, where the window's
    /// width is pinned another way.
    /// </summary>
    public Func<object?, bool>? IsSpare { get; set; }

    /// <summary>
    /// How wide the columns asked to be at the last measure. Kept because
    /// DesiredSize is cut down to the room given, so a window left too narrow
    /// could never be told from one that fits - see KeepColumnsInside.
    /// </summary>
    public double NeededWidth { get; private set; }

    private bool Spare(UIElement child)
        => Columns && IsSpare is { } spare && spare((child as FrameworkElement)?.DataContext);

    /// <summary>
    /// The rows of a folded section, in either layout: kept in the list,
    /// hidden, with no width and no height. Taking them out of the list
    /// changed the label and peak columns every row shares (SharedSizeGroup,
    /// scoped on the list) - a long sensor name in TEMPERATURE widened the
    /// labels of USAGE - so folding one section shifted the CPU and GPU rows
    /// of the others. A hidden row is still measured, so it keeps its say in
    /// those shared widths while taking no room.
    /// </summary>
    public Func<object?, bool>? IsFoldedAway { get; set; }

    private bool FoldedAway(UIElement child)
        => IsFoldedAway is { } away && away((child as FrameworkElement)?.DataContext);

    /// <summary>
    /// Hidden rather than collapsed: a hidden element is still measured, which
    /// is all a spare row is here for. Set only on a change, since each set
    /// asks for another layout pass.
    /// </summary>
    private static void Show(UIElement child, bool shown)
    {
        var wanted = shown ? Visibility.Visible : Visibility.Hidden;
        if (child.Visibility != wanted)
            child.Visibility = wanted;
    }

    /// <summary>The space between two columns, with the line down its middle.</summary>
    public const double ColumnGap = 22;

    /// <summary>Where each column ended up, for the lines drawn between them.</summary>
    private readonly List<double> _gapCentres = new();

    /// <summary>The children, as the columns they fall into: a new one at every heading.</summary>
    private List<List<UIElement>> Grouped()
    {
        var columns = new List<List<UIElement>>();
        foreach (UIElement child in InternalChildren)
        {
            bool heading = child is FrameworkElement { DataContext: SectionRow };
            if (columns.Count == 0 || (heading && columns[^1].Count > 0))
                columns.Add(new List<UIElement>());
            columns[^1].Add(child);
        }
        return columns;
    }

    protected override Size MeasureOverride(Size available)
    {
        if (!Columns)
        {
            // As a vertical StackPanel would: the width it is given, the
            // height everything asks for.
            double width = 0, height = 0;
            foreach (UIElement child in InternalChildren)
            {
                // Shown again if the side-by-side layout left it hidden;
                // a folded section's rows stay hidden and take no room.
                bool away = FoldedAway(child);
                Show(child, !away);
                child.Measure(new Size(available.Width, double.PositiveInfinity));
                if (away)
                    continue;
                width = Math.Max(width, child.DesiredSize.Width);
                height += child.DesiredSize.Height;
            }
            return new Size(width, height);
        }

        // Unbounded across: the window sizes itself to its content, and a
        // column must never be squeezed by the ones beside it.
        double total = 0, tallest = 0;
        var columns = Grouped();

        foreach (var column in columns)
        {
            double width = 0, height = 0;
            foreach (var child in column)
            {
                // A spare holds width only; a folded-away row holds nothing,
                // so its column narrows to the heading.
                bool away = FoldedAway(child);
                bool spare = away || Spare(child);
                Show(child, !spare);
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                if (!away)
                    width = Math.Max(width, child.DesiredSize.Width);
                if (!spare)
                    height += child.DesiredSize.Height;
            }

            total += width;
            tallest = Math.Max(tallest, height);
        }

        total += ColumnGap * Math.Max(0, columns.Count - 1);

        // A narrowing about to slide: the strip keeps its old width until the
        // columns have slid in, or the ones still on their way would be cut
        // off at the window's edge. Let go of in OnFrame when they arrive.
        if (_animateNext)
        {
            _heldWidth = Math.Max(_heldWidth, NeededWidth);

            // Where the right edge is drawn now - mid-slide, short of the
            // laid-out edge - so a second fold carries on from there.
            _edgeOld = _framing ? _arrangedWidth + _edgeOffset : NeededWidth;
        }

        NeededWidth = total;
        return new Size(Math.Max(total, _heldWidth), tallest);
    }

    // --- Column slide -------------------------------------------------------
    //
    // Folding a section side by side narrows its column to its heading, and
    // opening it widens it again. Done in one step, every column to its right
    // jumped. They are laid out at their new places at once, then drawn
    // shifted back to where they were and eased home - a render transform
    // per row, set each frame. Nothing is laid out again on the way.
    //
    // The first version eased the column widths themselves, which re-laid
    // out and re-sized the whole window on every frame. That pass takes about
    // a fifth of a second, so the animation got a frame or two and jumped,
    // the rows and N/A moving in fits.
    //
    // Only when asked for (see AnimateNextWidthChange): the strip also
    // settles its widths by itself over the first layout passes and as
    // readings change, and those should not slide.

    /// <summary>
    /// How long the columns take to slide to their new places. Public so the
    /// rows of an opened section can wait for it before fading in - see
    /// MainWindow.FadeIn.
    /// </summary>
    public static readonly TimeSpan WidthTime = TimeSpan.FromMilliseconds(240);

    /// <summary>Where each column was laid out last, by heading - what a slide starts from.</summary>
    private readonly Dictionary<object, double> _lastX = new(ReferenceEqualityComparer.Instance);

    /// <summary>How far each column is drawn from its laid-out place right now, by heading.</summary>
    private readonly Dictionary<object, double> _offsets = new(ReferenceEqualityComparer.Instance);

    /// <summary>The columns sliding: each one's rows' transforms, and the offset it started at.</summary>
    private readonly List<(object Key, List<TranslateTransform> Moves, double From)> _slides = new();

    /// <summary>The offset each divider line started at, matching _gapCentres - it moves with the column to its right.</summary>
    private readonly List<double> _gapFrom = new();

    /// <summary>The width the strip keeps while a narrowing slides - see MeasureOverride.</summary>
    private double _heldWidth;

    // The strip's right edge. The columns sliding hide the change of width
    // everywhere but at the end of the strip: there the widget's edge (and
    // the clock pinned to it) jumped - at the end of a fold, as the held width
    // was let go, or at the start of an opening - and folding the last
    // section, with no column to its right to slide, showed nothing but that
    // jump. So the edge eases along with the columns: the window clips the
    // frame to it and moves the clock with it - see EdgeMoved.

    /// <summary>Where the right edge was drawn when the slide started.</summary>
    private double _edgeOld;

    /// <summary>The width the strip was last arranged at.</summary>
    private double _arrangedWidth;

    /// <summary>How far short of the arranged width the edge is drawn right now; 0 when not sliding.</summary>
    private double _edgeOffset;

    /// <summary>
    /// Each frame of a slide, as it starts, and in every layout pass until it
    /// is back at 0: how far from the strip's laid-out right edge the visible
    /// edge should be drawn - negative is to the left - and the width the
    /// strip is arranged at.
    /// </summary>
    public event Action<double, double>? EdgeMoved;

    /// <summary>The offset of the right edge with <paramref name="left"/> of the slide still to go.</summary>
    private double EdgeAt(double left)
        => NeededWidth + (_edgeOld - NeededWidth) * left - _arrangedWidth;

    private readonly System.Diagnostics.Stopwatch _clock = new();
    private bool _animateNext;
    private bool _framing;   // OnFrame is hooked to CompositionTarget.Rendering

    /// <summary>Raised once the columns have slid home, so the window can re-fit.</summary>
    public event EventHandler? WidthsSettled;

    /// <summary>
    /// Slides the columns to the next change of widths instead of jumping.
    /// Call right before the change - the next layout pass takes it up.
    /// </summary>
    public void AnimateNextWidthChange() => _animateNext = Columns;

    /// <summary>
    /// A slide is running - WidthsSettled is still to come. So the window
    /// knows a re-fit it held back will be asked for again.
    /// </summary>
    public bool IsSliding => _framing;
    /// <summary>The eased share of the slide still to go: 1 at the start, 0 home.</summary>
    private double Remaining()
    {
        if (!_clock.IsRunning)
            return 1;   // waiting for its first frame

        double t = Math.Min(1, _clock.Elapsed.TotalMilliseconds / WidthTime.TotalMilliseconds);
        return Math.Pow(1 - t, 3);   // ease out: quick start, gentle landing
    }

    /// <summary>
    /// Starts the columns sliding from where they are drawn now to their new
    /// places. Called from the arrange, once the new places are known.
    /// </summary>
    /// <param name="columns">The columns, in order.</param>
    /// <param name="xs">Each column's new left edge.</param>
    private void StartSlide(List<List<UIElement>> columns, List<double> xs)
    {
        _slides.Clear();
        for (int i = 0; i < columns.Count; i++)
        {
            object key = ColumnKey(columns[i]);
            if (!_lastX.TryGetValue(key, out double oldX))
            {
                ResetColumn(key, columns[i]);
                continue;   // a new column has nowhere to come from
            }

            // From where it is drawn, not where it was laid out: a second
            // click mid-slide carries on from there instead of jumping back.
            double from = oldX + _offsets.GetValueOrDefault(key) - xs[i];
            if (Math.Abs(from) < 0.5)
            {
                // Already drawn where it now belongs - but maybe through an
                // offset left by the slide this one replaces. _slides was just
                // cleared, so no frame would ever take that offset back: a
                // second click within the fade-out left the columns right of
                // the toggled one drawn 40 px off until the next fold.
                ResetColumn(key, columns[i]);
                continue;
            }

            var moves = new List<TranslateTransform>();
            foreach (var child in columns[i])
            {
                // Reused rather than replaced: each row keeps one transform.
                if (child.RenderTransform is not TranslateTransform { IsFrozen: false } move)
                    child.RenderTransform = move = new TranslateTransform();
                move.X = from;
                moves.Add(move);
            }
            _slides.Add((key, moves, from));
            _offsets[key] = from;
        }

        // A change of width with no column to slide - the last section - still
        // moves the edge, so it still animates.
        if (_slides.Count == 0 && Math.Abs(_edgeOld - NeededWidth) < 0.5)
        {
            // Nothing to slide, so nothing to hold the width for: the measure
            // just made gave the held one, so ask for another.
            if (_heldWidth > 0)
            {
                _heldWidth = 0;
                InvalidateMeasure();
            }
            return;
        }

        // The clock starts on the first frame drawn, not here: this pass
        // also re-fits the window, which can take a fifth of a second, and a
        // clock started now had nearly run out before anything was drawn.
        _clock.Reset();
        if (!_framing)
        {
            _framing = true;
            CompositionTarget.Rendering += OnFrame;
        }

        // At once, in this pass: the edge must already be drawn where it was
        // when the window paints at its new size.
        _edgeOffset = EdgeAt(1);
        RaiseEdge();
    }

    /// <summary>
    /// Draws a column at its laid-out place again and forgets its offset. For
    /// a column the new slide leaves out, which no frame will move back.
    /// </summary>
    private void ResetColumn(object key, List<UIElement> column)
    {
        if (!_offsets.Remove(key))
            return;   // never moved, so nothing to put back

        foreach (var child in column)
            if (child.RenderTransform is TranslateTransform { IsFrozen: false } move)
                move.X = 0;
    }

    /// <summary>
    /// Ends a slide at once, everything drawn at its laid-out place. For the
    /// switch to stacked: that arrange never puts the edge back, and frames
    /// left running kept raising offsets worked out from the old side-by-side
    /// widths - the frame clipped and the clock shifted until the next slide.
    /// </summary>
    private void StopSlide()
    {
        _animateNext = false;
        if (_framing)
        {
            CompositionTarget.Rendering -= OnFrame;
            _framing = false;
        }
        _clock.Reset();

        foreach (var (_, moves, _) in _slides)
            foreach (var move in moves)
                move.X = 0;
        _slides.Clear();
        _offsets.Clear();
        _gapFrom.Clear();
        _heldWidth = 0;

        if (_edgeShown || _edgeOffset != 0)
        {
            _edgeOffset = 0;
            RaiseEdge();
        }
    }

    /// <summary>
    /// Ends a fold's slide at once, for a section drag starting during it: the
    /// swap's own slide animates the same row transforms, and while it ran it
    /// hid this slide's per-frame moves - the rows jumped to wherever this one
    /// had got to when the swap's ended. Still re-measured and settled, as at
    /// a slide's natural end, so the held width is let go and the window
    /// re-fits (the window holds that back until the drag is over).
    /// </summary>
    public void EndSlide()
    {
        bool running = _framing || _animateNext;
        StopSlide();
        if (!running)
            return;

        InvalidateMeasure();
        InvalidateArrange();
        WidthsSettled?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        // Leaving columns mid-slide - see StopSlide.
        if (e.Property == ColumnsProperty && !(bool)e.NewValue)
            StopSlide();
    }

    /// <summary>Whether the window is drawing the edge away from where it is laid out.</summary>
    private bool _edgeShown;

    /// <summary>
    /// Tells the window where to draw the edge, with the width the strip is
    /// arranged at: the window's own width is stale inside this layout pass,
    /// as an outer element only takes its new size after its children are
    /// arranged.
    /// </summary>
    private void RaiseEdge()
    {
        _edgeShown = Math.Abs(_edgeOffset) >= 0.5;
        EdgeMoved?.Invoke(_edgeOffset, _arrangedWidth);
    }

    /// <summary>
    /// Each frame of a slide: moves the rows and the divider lines along.
    /// Transforms and drawing only - no layout pass.
    /// </summary>
    private void OnFrame(object? sender, EventArgs e)
    {
        if (!_clock.IsRunning)
            _clock.Start();   // the first frame: the slide starts from here

        double left = Remaining();
        foreach (var (key, moves, from) in _slides)
        {
            double x = from * left;
            foreach (var move in moves)
                move.X = x;
            _offsets[key] = x;
        }
        InvalidateVisual();   // the divider lines
        _edgeOffset = EdgeAt(left);
        RaiseEdge();

        if (_clock.Elapsed < WidthTime)
            return;

        CompositionTarget.Rendering -= OnFrame;
        _framing = false;
        _clock.Reset();
        _slides.Clear();
        _offsets.Clear();
        _gapFrom.Clear();
        // _edgeShown stays: the edge is let go of in the arrange that gives
        // the strip its new width - see Place.

        // The strip may narrow now that nothing is on its way in - the one
        // layout pass of the whole slide, with nothing moving to stutter.
        // Measured again either way, so the arrange that lets go of the edge
        // comes even when the width was not held (an opening).
        _heldWidth = 0;
        InvalidateMeasure();
        InvalidateArrange();
        WidthsSettled?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A column's key: its heading, which stays the same object while the rows under it come and go.</summary>
    private static object ColumnKey(List<UIElement> column)
        => (column[0] as FrameworkElement)?.DataContext ?? column[0];

    protected override Size ArrangeOverride(Size final)
    {
        // Kept to compare against: the lines are drawn in OnRender, which WPF
        // only re-runs when the panel's own size changes. A column widening
        // inside an unchanged panel moved the columns but left the line where
        // the old column ended - over the next column's values.
        var before = _gapCentres.ToArray();
        try
        {
            return Place(final);
        }
        finally
        {
            if (!before.AsSpan().SequenceEqual(_gapCentres.ToArray()))
                InvalidateVisual();
        }
    }

    /// <summary>Arranges the rows and records where the lines between columns go.</summary>
    private Size Place(Size final)
    {
        _gapCentres.Clear();

        if (!Columns)
        {
            double y = 0;
            foreach (UIElement child in InternalChildren)
            {
                child.Arrange(new Rect(0, y, final.Width, child.DesiredSize.Height));
                if (!FoldedAway(child))   // hidden and in no one's way
                    y += child.DesiredSize.Height;
            }
            return final;
        }

        double x = 0;
        var columns = Grouped();
        var xs = new List<double>(columns.Count);
        for (int i = 0; i < columns.Count; i++)
        {
            xs.Add(x);

            // A folded section's hidden rows hold no width - see IsFoldedAway.
            double width = 0;
            foreach (var child in columns[i])
                if (!FoldedAway(child))
                    width = Math.Max(width, child.DesiredSize.Width);

            // Every row the column's width, so the hover strips and click
            // areas reach across it as they reach across the stacked panel.
            // A spare row is placed where it would be but takes no height, so
            // the row after it lands on top - harmless, since it is hidden.
            // A heading that is the last thing showing in its column - its
            // section folded - is given the rest of the column's height, so
            // the N/A it shows can sit in the middle of the empty column
            // rather than tucked under the title. Only a heading: a metric
            // row stretched this way would centre its reading in the gap.
            var last = columns[i].LastOrDefault(child => !Spare(child) && !FoldedAway(child));

            double y = 0;
            foreach (var child in columns[i])
            {
                double height = child.DesiredSize.Height;
                if (child == last && child is FrameworkElement { DataContext: SectionRow })
                    height = Math.Max(height, final.Height - y);

                child.Arrange(new Rect(x, y, width, height));
                if (!Spare(child) && !FoldedAway(child))
                    y += child.DesiredSize.Height;
            }

            x += width;
            if (i < columns.Count - 1)
            {
                _gapCentres.Add(x + ColumnGap / 2);
                x += ColumnGap;
            }
        }

        _arrangedWidth = final.Width;

        // Re-arranged mid-slide - the window growing to its new width a pass
        // after the slide started, or a reading changing - so the edge is
        // put right against the new width before it is drawn. And after the
        // slide, in the pass that gives the window its final width: the edge
        // is let go of here, in the layout pass, which Windows' repaint of the
        // resized window comes after. Let go of later, that repaint drew the
        // clock still shifted by the whole slide - over the buttons and the
        // first sections for a split second.
        if (_framing || _edgeShown)
        {
            _edgeOffset = EdgeAt(_framing ? Remaining() : 0);
            RaiseEdge();
        }

        if (_animateNext)
        {
            _animateNext = false;
            StartSlide(columns, xs);

            // Each line moves with the column to its right.
            _gapFrom.Clear();
            for (int i = 1; i < columns.Count; i++)
                _gapFrom.Add(_offsets.GetValueOrDefault(ColumnKey(columns[i])));
        }

        // Remembered for the next slide to start from; a column gone from
        // the panel is forgotten, so one that comes back later doesn't slide
        // in from a stale place.
        _lastX.Clear();
        for (int i = 0; i < columns.Count; i++)
            _lastX[ColumnKey(columns[i])] = xs[i];

        return final;
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);

        if (!Columns || SeparatorBrush is not { } brush || _gapCentres.Count == 0)
            return;

        // On whole pixels plus a half, so a 1 px line stays 1 px rather than
        // blurring across two. A few pixels in from top and bottom, so the
        // lines read as dividers rather than a frame.
        var pen = new Pen(brush, 1);
        pen.Freeze();
        double top = 3, bottom = Math.Max(top, RenderSize.Height - 3);
        double left = _framing ? Remaining() : 0;
        for (int i = 0; i < _gapCentres.Count; i++)
        {
            // Mid-slide, drawn where the column to its right is drawn.
            double shift = left > 0 && i < _gapFrom.Count ? _gapFrom[i] * left : 0;
            double x = Math.Round(_gapCentres[i] + shift) + 0.5;
            context.DrawLine(pen, new Point(x, top), new Point(x, bottom));
        }
    }
}
