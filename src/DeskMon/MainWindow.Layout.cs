using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskMon.Metrics;
using DeskMon.Notes;
using DeskMon.Sensors;
using DeskMon.Ui;
using Microsoft.Win32;

namespace DeskMon;

// Where the widget sits and moving a section by its heading - split out of MainWindow.xaml.cs by area.
public partial class MainWindow
{
    // --- Position ---------------------------------------------------------

    private void RestorePosition()
    {
        // The saved place is the one from before this drag: a tick re-fitting
        // the widget under the mouse would pull it back there.
        if (_draggingWidget)
            return;

        // Default spot: top-right of the primary work area.
        var work = SystemParameters.WorkArea;
        double left = _settings.Left ?? work.Right - ActualWidth - 24;
        double top = _settings.Top ?? work.Top + 24;

        // A monitor may have been unplugged since the position was saved.
        // The glow's room is the window's own see-through margin round the
        // panel, so it may hang off the screen: clamping the window's edge
        // instead held the visible panel that far short of every screen edge,
        // and pulled a widget dragged flush to the top back down by it.
        var glow = _theme.GlowRoom;
        double minLeft = SystemParameters.VirtualScreenLeft - glow.Left;
        double minTop = SystemParameters.VirtualScreenTop - glow.Top;
        double maxLeft = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - ActualWidth + glow.Right;
        double maxTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - ActualHeight + glow.Bottom;

        Left = maxLeft > minLeft ? Math.Clamp(left, minLeft, maxLeft) : minLeft;
        Top = maxTop > minTop ? Math.Clamp(top, minTop, maxTop) : minTop;
    }

    /// <summary>
    /// The whole panel is the drag handle, and the section headings are also
    /// buttons, so the two have to be told apart.
    ///
    /// A heading never moves the widget. Pressing one starts watching the
    /// mouse instead: let go where you pressed and it was a click, which folds
    /// the section; move it up or down first and it was a drag, which moves
    /// the section - see <see cref="Panel_MouseMove"/>. That can be told apart
    /// here, unlike for the widget itself, because the mouse is followed by
    /// hand rather than by DragMove, which nudges the window by a pixel or two
    /// even when the cursor holds still. Headings are thin strips and the rest
    /// of the panel still drags the widget.
    /// </summary>
    private void Panel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindSection(e.OriginalSource) is { } heading)
        {
            _pressedSection = heading;
            _pressedAt = e.GetPosition(Panel);

            // So the move and the release still come here when the mouse
            // leaves the heading - or the widget - on the way.
            Panel.CaptureMouse();
            e.Handled = true;
            return;
        }

        // Same bargain as a heading, for the same reason: a row that unfolds a
        // list cannot also be a drag handle. Only rows that actually have a
        // list are affected - every other row still drags.
        if (FindExpandable(e.OriginalSource) is { } expandable)
        {
            ToggleMetric(expandable);
            e.Handled = true;
            return;
        }

        if (_settings.Locked)
            return;

        // The widget's drag waits for the mouse to move, as a heading's does.
        // DragMove at once handed every plain click on a row that doesn't
        // fold (CPU usage, VRAM) to Windows' move loop, which takes the mouse
        // away from the panel: the row lost its hover and its text blinked
        // out and back. Captured so a quick flick off the widget still drags -
        // as a subtree, since a plain capture makes the panel the only thing
        // under the mouse, and the row would lose its hover all the same.
        _pressedWidget = true;
        _pressedAt = e.GetPosition(Panel);
        Mouse.Capture(Panel, CaptureMode.SubTree);
        e.Handled = true;
    }

    /// <summary>The panel was pressed somewhere that drags the widget, and the drag hasn't started yet.</summary>
    private bool _pressedWidget;

    /// <summary>
    /// Moves the widget, once a press has become a drag - see
    /// Panel_MouseLeftButtonDown. Blocks until the button is let go.
    /// </summary>
    private void DragWidget()
    {
        // Let go first: Windows' move loop takes the mouse itself, and
        // holding it here would leave the loop nothing to follow. The flag is
        // cleared before, since letting go raises LostMouseCapture.
        _pressedWidget = false;
        if (Panel.IsMouseCaptured)
            Panel.ReleaseMouseCapture();

        // Where in the window it was grabbed, to see after the drag whether
        // the window still sits under the mouse the same way.
        double grabbedY = Mouse.GetPosition(this).Y;
        // And where the window was, to tell a drag from a plain click.
        var before = new Point(Left, Top);

        _draggingWidget = true;
        try
        {
            DragMove();   // blocks until the button is released
        }
        catch (InvalidOperationException)
        {
            return;       // button was already up; nothing moved
        }
        finally
        {
            _draggingWidget = false;
        }

        // Windows won't leave a window's top edge above the top of a screen
        // and pushes it back down as the drag ends. With the glow on, that
        // edge is the see-through glow room, not the panel - so the panel
        // stopped short of the top and jumped down by it on release. Lift it
        // back to where the mouse put it, but by no more than the glow room,
        // so only the invisible margin can end up off the screen.
        //
        // Only after a real drag, and never past the glow room above the
        // top of the screens: a plain click on a row that doesn't fold (CPU
        // usage, VRAM) also goes through DragMove, whose pixel of jitter read
        // as "pushed down" and lifted the widget a little further off the top
        // of the screen on every click.
        if (Math.Abs(Left - before.X) < 0.5 && Math.Abs(Top - before.Y) < 0.5)
            return;   // a click, not a drag: nothing moved, nothing to save

        // Only where Windows does that push: at the top of the screen the
        // widget is on. Elsewhere a mismatch has other causes - a drag onto a
        // monitor with another scaling rescales the window mid-drag, so the
        // grab point no longer lines up - and lifting then moved the widget
        // in the middle of a screen.
        double pushedDown = grabbedY - Mouse.GetPosition(this).Y;
        if (pushedDown > 0 && NearScreenTop(_theme.GlowRoom.Top + 1))
        {
            double minTop = SystemParameters.VirtualScreenTop - _theme.GlowRoom.Top;
            Top = Math.Max(minTop, Top - Math.Min(pushedDown, _theme.GlowRoom.Top));
        }

        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Save();
    }

    /// <summary>
    /// Whether the window's top edge is within <paramref name="room"/> of the
    /// top of the screen it is on. That screen's own top, not the desktop's:
    /// with screens of different heights side by side, one starts lower down.
    /// Converted from pixels, as FitToScreen in the hardware window does.
    /// </summary>
    private bool NearScreenTop(double room)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || PresentationSource.FromVisual(this)?.CompositionTarget is not { } target)
            return false;   // can't tell, so no lift - the safe way round

        var bounds = System.Windows.Forms.Screen.FromHandle(handle).Bounds;
        double screenTop = target.TransformFromDevice.Transform(new Point(0, bounds.Top)).Y;
        return Top <= screenTop + room;
    }

    // --- Moving a section by its heading ----------------------------------

    /// <summary>The heading pressed and not yet let go of; null otherwise.</summary>
    private SectionRow? _pressedSection;

    /// <summary>Where it was pressed, in the panel's coordinates.</summary>
    private Point _pressedAt;

    /// <summary>The press has moved far enough to be a drag rather than a click.</summary>
    private bool _draggingSection;

    /// <summary>
    /// How far into the dragged section, along the way the sections run, it
    /// was grabbed - so its edges can be worked out from the mouse, as if the
    /// section were held at that point. See DragSectionTo.
    /// </summary>
    private double _grabOffset;

    /// <summary>The widget itself is being dragged - see RestorePosition.</summary>
    private bool _draggingWidget;

    /// <summary>
    /// Moves the pressed section as the mouse goes - live, so the panel itself
    /// shows where it will land, rather than drawing a line to aim at.
    ///
    /// Only once the mouse has moved Windows' drag distance from where it was
    /// pressed: a hand never holds perfectly still, and a click that wobbled
    /// by a pixel must still fold the section, not move it nowhere.
    /// </summary>
    private void Panel_MouseMove(object sender, MouseEventArgs e)
    {
        // The widget's own drag starts here, past the same drag distance as a
        // heading's, so a click that wobbled by a pixel stays a click.
        if (_pressedWidget && e.LeftButton == MouseButtonState.Pressed)
        {
            var at = e.GetPosition(Panel);
            if (Math.Abs(at.Y - _pressedAt.Y) >= SystemParameters.MinimumVerticalDragDistance
                || Math.Abs(at.X - _pressedAt.X) >= SystemParameters.MinimumHorizontalDragDistance)
                DragWidget();
            return;
        }

        if (_pressedSection is not { } moving || e.LeftButton != MouseButtonState.Pressed)
            return;

        if (!_draggingSection)
        {
            var at = e.GetPosition(Panel);
            if (Math.Abs(at.Y - _pressedAt.Y) < SystemParameters.MinimumVerticalDragDistance
                && Math.Abs(at.X - _pressedAt.X) < SystemParameters.MinimumHorizontalDragDistance)
                return;

            _draggingSection = true;

            // A fold still fading or sliding is finished first: its column
            // slide and the swaps' slides move the same row transforms, and
            // run together the rows jumped as one ended. After the flag is
            // set, so the re-fit the slide's end asks for waits for the drop.
            FinishPendingFold();
            _sectionsPanel?.EndSlide();

            moving.IsDragging = true;
            Mouse.OverrideCursor = Horizontal ? Cursors.SizeWE : Cursors.SizeNS;

            // From the press, not from here: the mouse has already moved the
            // drag distance, and measured now the grab point would sit that
            // far off and every swap would come that much late.
            var pressed = Panel.TranslatePoint(_pressedAt, RowsHost);
            var held = VisibleSectionBounds().Find(s => s.Section == moving);
            _grabOffset = held.Section is null ? 0 : (Horizontal ? pressed.X : pressed.Y) - held.Start;

            // The frame and the dimming follow the layout rather than the
            // mouse: a move rebuilds the rows, and only after the next layout
            // pass are they where they will be drawn.
            ShowDragFrame();
            RowsHost.LayoutUpdated += RowsHost_LayoutUpdatedWhileDragging;
        }

        // Across when the sections are side by side, down when stacked.
        var position = e.GetPosition(RowsHost);
        DragSectionTo(moving, Horizontal ? position.X : position.Y);
    }

    /// <summary>A click folds the section; the end of a drag keeps the order it was left in.</summary>
    private void Panel_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // A press on the widget that never moved: a plain click, nothing to do
        // but let the mouse go.
        if (_pressedWidget)
        {
            _pressedWidget = false;
            if (Panel.IsMouseCaptured)
                Panel.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (_pressedSection is not { } section)
            return;

        bool dragged = _draggingSection;
        EndSectionDrag();

        if (!dragged)
            ToggleSection(section);

        e.Handled = true;
    }

    /// <summary>
    /// The capture can be taken away without a release - another window
    /// popping up, Alt+Tab. The section stays where it was dragged to.
    /// </summary>
    // A widget press is dropped too, so a later move without the button
    // can't start a drag nobody asked for.
    private void Panel_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _pressedWidget = false;
        EndSectionDrag();
    }

    /// <summary>
    /// Stops following the mouse, and saves the order if it changed. Clears
    /// the state before letting go of the capture, since letting go raises
    /// LostMouseCapture, which comes straight back here.
    /// </summary>
    private void EndSectionDrag()
    {
        // LostMouseCapture bubbles, so every toolbar button letting go of the
        // mouse after a click comes through here too - with nothing to end.
        if (_pressedSection is not { } section)
            return;

        bool dragged = _draggingSection;

        _pressedSection = null;
        _draggingSection = false;

        section.IsDragging = false;

        if (dragged)
        {
            Mouse.OverrideCursor = null;   // only ever set by a drag

            // Unhooked first, so clearing the dimming below - a redraw - isn't
            // answered by dimming them all over again.
            RowsHost.LayoutUpdated -= RowsHost_LayoutUpdatedWhileDragging;
            _dragFrame?.Show(null);
            foreach (var item in _visibleItems)
                if (RowsHost.ItemContainerGenerator.ContainerFromItem(item) is UIElement box)
                    box.ClearValue(OpacityProperty);
        }

        if (Panel.IsMouseCaptured)
            Panel.ReleaseMouseCapture();

        if (dragged)
            _settings.Save();   // SectionOrder, once - not on every step of the drag

        // The re-fit the drag held back. A slide still running gets it from
        // its own end, now that the drag is over - only done here when none is.
        if (_refitAfterDrag && _sectionsPanel is not { IsSliding: true })
        {
            _refitAfterDrag = false;
            ResizeToContent();
        }
    }

    /// <summary>
    /// How far past a neighbour's middle the dragged section's edge has to go
    /// before they swap. Swapping back needs the same distance the other way,
    /// so a hand resting right on the line doesn't flick them to and fro.
    /// </summary>
    private const double SwapSlack = 4;

    /// <summary>
    /// Swaps the dragged section with a neighbour once its leading edge -
    /// worked out from the mouse and where the section was grabbed - is past
    /// that neighbour's middle.
    ///
    /// Used to wait for the mouse itself to pass the middle: dragging a tall
    /// section by its heading, the mouse had to travel the whole of it plus
    /// half the next before anything moved, which felt like the drag lagging.
    /// The edge reaches the neighbour as soon as the section visibly overlaps
    /// it. A quick flick past several sections lands in one go.
    ///
    /// How far it goes is worked out from the layout as it stands: a swap
    /// leaves every section beyond the pair where it was, so each further
    /// neighbour's middle is already where it will be when its turn comes.
    /// One move then, not one per section, each with its own layout pass.
    /// </summary>
    /// <param name="at">Where the mouse is along the way the sections run: down when stacked, across when side by side.</param>
    private void DragSectionTo(SectionRow moving, double at)
    {
        var sections = VisibleSectionBounds();
        int current = sections.FindIndex(s => s.Section == moving);
        if (current < 0)
            return;

        double start = at - _grabOffset;
        double end = start + (sections[current].End - sections[current].Start);

        // Forwards past every neighbour whose middle the far edge is beyond.
        int target = current;
        while (target + 1 < sections.Count && end > Middle(sections[target + 1]) + SwapSlack)
            target++;

        // Otherwise backwards, the same with the near edge.
        if (target == current)
            while (target > 0 && start < Middle(sections[target - 1]) - SwapSlack)
                target--;

        if (target == current)
            return;

        // Past the target going forwards: in front of the one after it, or
        // last. Going back: in front of the target itself.
        SectionRow? before = target > current
            ? (target + 1 < sections.Count ? sections[target + 1].Section : null)
            : sections[target].Section;

        // Slid only for a swap with the next one along. Jumping over several,
        // USAGE to GAME across the strip, the slide was long and every column
        // passed under the eye at once - it read as lag, not as movement.
        MoveSection(moving, before, animate: Math.Abs(target - current) == 1);

        static double Middle((SectionRow Section, double Start, double End) s) => (s.Start + s.End) / 2;
    }

    /// <summary>The frame around the dragged section; made on the first drag.</summary>
    private DragFrame? _dragFrame;

    /// <summary>
    /// How strongly the other sections show while one is dragged. Faded rather
    /// than hidden, so the order they are in - what the drop is aimed between -
    /// can still be read.
    /// </summary>
    private const double DimmedWhileDragging = 0.45;

    /// <summary>
    /// After every layout pass of the drag: the rows have been rebuilt in
    /// their new order, so the frame and the dimming are put on them again.
    /// </summary>
    private void RowsHost_LayoutUpdatedWhileDragging(object? sender, EventArgs e) => ShowDragFrame();

    /// <summary>
    /// Frames the dragged section, heading and rows together, and fades every
    /// other row. Both are set again each time rather than kept up to date: a
    /// move clears and refills the panel's list, which throws away the old
    /// containers and with them any opacity set on them.
    ///
    /// Only sets what differs. This runs from LayoutUpdated, and redrawing
    /// the frame causes another layout pass - drawing it unchanged would come
    /// straight back here, for ever.
    /// </summary>
    private void ShowDragFrame()
    {
        if (!_draggingSection || _pressedSection is not { } moving)
            return;

        // The hardware names above the first heading belong to no section, so
        // they fade with the others.
        SectionRow? owner = null;
        foreach (var item in _visibleItems)
        {
            if (item is SectionRow section)
                owner = section;

            if (RowsHost.ItemContainerGenerator.ContainerFromItem(item) is not UIElement box)
                continue;

            double wanted = owner == moving ? 1.0 : DimmedWhileDragging;
            if (box.Opacity != wanted)
                box.Opacity = wanted;
        }

        if (_dragFrame is null)
        {
            // No adorner layer means nowhere to draw it; the lifted heading
            // and the dimming still show which section is moving.
            if (System.Windows.Documents.AdornerLayer.GetAdornerLayer(RowsHost) is not { } layer)
                return;

            _dragFrame = new DragFrame(RowsHost);
            layer.Add(_dragFrame);
        }

        var bounds = VisibleSectionBounds().Find(s => s.Section == moving);
        if (bounds.Section is null)
        {
            _dragFrame.Show(null);
            return;
        }

        // Stacked, the full width plus the heading hover strip's overhang
        // (-5 left, -4 right) so the frame lines up with it; side by side,
        // the column's full height. A little room around the rows either way.
        _dragFrame.Show(Horizontal
            ? new Rect(bounds.Start - 4, -3, bounds.End - bounds.Start + 8, RowsHost.ActualHeight + 6)
            : new Rect(-5, bounds.Start - 1, RowsHost.ActualWidth + 9, bounds.End - bounds.Start + 3));
    }

    /// <summary>
    /// Each section on screen with the stretch of the panel it covers, along
    /// the way the sections run: stacked, from the top of its heading to the
    /// bottom of its last visible row; side by side, its column's left and
    /// right edges. In the order drawn.
    /// </summary>
    private List<(SectionRow Section, double Start, double End)> VisibleSectionBounds()
    {
        var bounds = new List<(SectionRow Section, double Start, double End)>();
        bool across = Horizontal;

        foreach (var item in _visibleItems)
        {
            // A folded section's hidden rows are placed under its heading
            // but take no room; counted, they stretched the section over the
            // one below and threw off where a dragged heading lands.
            if (_foldedItems.Contains(item)
                || RowsHost.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement box)
                continue;

            var corner = box.TranslatePoint(new Point(0, 0), RowsHost);
            // Where it is laid out, not where a slide is drawing it right now:
            // measured mid-slide, a section still on its way read as being in
            // its old place, and the drag swapped it straight back.
            if (box.RenderTransform is TranslateTransform slide)
                corner = new Point(corner.X - slide.X, corner.Y - slide.Y);
            double start = across ? corner.X : corner.Y;
            double end = start + (across ? box.ActualWidth : box.ActualHeight);

            // A row belongs to the section above it; side by side every row
            // is as wide as its column, so taking the furthest edge is the same.
            if (item is SectionRow section)
                bounds.Add((section, start, end));
            else if (bounds.Count > 0)
                bounds[^1] = (bounds[^1].Section, bounds[^1].Start, Math.Max(bounds[^1].End, end));
        }

        return bounds;
    }

    /// <summary>
    /// Moves a section, with all its rows, to just before <paramref name="before"/>
    /// - or to the end with null - and redraws. The order is written into the
    /// settings here but saved when the drag ends.
    ///
    /// Works on the whole list, not just what is on screen: a game section
    /// hidden while no game runs keeps its place relative to the others.
    /// </summary>
    /// <param name="animate">Slide the sections to their new places; false puts them there at once.</param>
    private void MoveSection(SectionRow moving, SectionRow? before, bool animate = true)
    {
        // The list as groups: each heading with every row that hangs off it,
        // detail rows included. The hardware names belong to no section and
        // stay on top.
        var loose = new List<PanelItem>();
        var groups = new List<List<PanelItem>>();

        foreach (var entry in _allItems)
        {
            if (entry.Item is SectionRow)
                groups.Add(new List<PanelItem> { entry });
            else if (entry.Section is { } owner && groups.Find(g => g[0].Item == owner) is { } group)
                group.Add(entry);
            else
                loose.Add(entry);
        }

        int from = groups.FindIndex(g => g[0].Item == moving);
        if (from < 0)
            return;

        var moved = groups[from];
        groups.RemoveAt(from);

        int to = before is null ? groups.Count : groups.FindIndex(g => g[0].Item == before);
        groups.Insert(to < 0 ? groups.Count : to, moved);

        _allItems.Clear();
        _allItems.AddRange(loose);
        foreach (var group in groups)
            _allItems.AddRange(group);

        _settings.SectionOrder = groups.Select(g => ((SectionRow)g[0].Item).Key).ToList();

        if (!animate)
        {
            // A slide still running from the last swap is ended first: its
            // offsets were worked out from the old order, and carried on
            // over the new one they drew the sections in the wrong places.
            StopRowSlides();
            RefreshVisibleItems(keepSize: true);   // same size, new order - no re-fit
            return;
        }

        // The sections pushed aside slide to their new places rather than
        // jumping there, so the eye can follow what swapped with what. The
        // same way stacked and side by side: the fold's column slide, used
        // here at first, also slides the window's right edge and holds its
        // width, so side by side the widget visibly narrowed and widened on
        // every swap.
        var drawnAt = RowsDrawnAt();
        RefreshVisibleItems(keepSize: true);
        SlideRowsFrom(drawnAt, moving);
    }

    /// <summary>Ends any swap slide at once, every row drawn where it is laid out.</summary>
    private void StopRowSlides()
    {
        foreach (var item in _visibleItems)
        {
            if (RowsHost.ItemContainerGenerator.ContainerFromItem(item) is UIElement { RenderTransform: TranslateTransform { IsFrozen: false } move })
            {
                move.BeginAnimation(TranslateTransform.XProperty, null);
                move.BeginAnimation(TranslateTransform.YProperty, null);
            }
        }
    }

    /// <summary>How long a section takes to slide to its new place after a swap.</summary>
    private static readonly TimeSpan SwapSlideTime = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Where every row on screen is drawn right now, slide included - what a
    /// new slide has to start from so a swap mid-slide carries on smoothly.
    /// </summary>
    private Dictionary<object, Point> RowsDrawnAt()
    {
        var drawn = new Dictionary<object, Point>(ReferenceEqualityComparer.Instance);
        foreach (var item in _visibleItems)
            if (!_foldedItems.Contains(item)
                && RowsHost.ItemContainerGenerator.ContainerFromItem(item) is UIElement box)
                drawn[item] = box.TranslatePoint(new Point(0, 0), RowsHost);
        return drawn;
    }

    /// <summary>
    /// Draws each row back where <paramref name="drawnAt"/> had it and eases
    /// it to where the new order laid it out - down when stacked, across
    /// when side by side. A render transform only: the window is neither
    /// re-fitted nor resized on any frame.
    ///
    /// The dragged section itself is not slid, only the ones it pushes
    /// aside: it is under the mouse, and easing it away from the hand -
    /// a whole column's width side by side - read as the drag lagging.
    /// </summary>
    private void SlideRowsFrom(Dictionary<object, Point> drawnAt, SectionRow moving)
    {
        // The new order has to be laid out before the new places can be read.
        RowsHost.UpdateLayout();

        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        SectionRow? owner = null;
        foreach (var item in _visibleItems)
        {
            if (item is SectionRow section)
                owner = section;

            if (!drawnAt.TryGetValue(item, out var from)
                || RowsHost.ItemContainerGenerator.ContainerFromItem(item) is not UIElement box)
                continue;

            if (box.RenderTransform is not TranslateTransform { IsFrozen: false } move)
                box.RenderTransform = move = new TranslateTransform();

            // Stopped first, so the place read is the laid-out one - and the
            // dragged section, left at that, lands at once.
            move.BeginAnimation(TranslateTransform.XProperty, null);
            move.BeginAnimation(TranslateTransform.YProperty, null);
            if (owner == moving)
                continue;

            var now = box.TranslatePoint(new Point(0, 0), RowsHost);
            Slide(move, TranslateTransform.XProperty, from.X - now.X);
            Slide(move, TranslateTransform.YProperty, from.Y - now.Y);
        }

        // Stop hands back to the base value, 0 - where it ends anyway.
        void Slide(TranslateTransform move, DependencyProperty axis, double offset)
        {
            if (Math.Abs(offset) < 0.5)
                return;
            move.BeginAnimation(axis,
                new System.Windows.Media.Animation.DoubleAnimation(offset, 0, SwapSlideTime)
                {
                    EasingFunction = ease,
                    FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
                });
        }
    }

    /// <summary>Walks up from whatever was clicked to the section it belongs to.</summary>
    private static SectionRow? FindSection(object? source)
    {
        for (var element = source as DependencyObject; element is not null;
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is FrameworkElement { DataContext: SectionRow section })
                return section;
        }

        return null;
    }

    /// <summary>
    /// Walks up from whatever was clicked to a metric row that has a list to
    /// unfold. A row without one is not found, so it keeps dragging the widget.
    /// </summary>
    private static MetricRow? FindExpandable(object? source)
    {
        for (var element = source as DependencyObject; element is not null;
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is FrameworkElement { DataContext: MetricRow { CanExpand: true } row })
                return row;
        }

        return null;
    }

    private void ToggleSection(SectionRow section)
    {
        // A fold still fading out is finished first, so this click acts on
        // the state the widget is really in.
        FinishPendingFold();

        // Flipped at once, ahead of the fade, so the arrow turns on the click
        // rather than after the rows have gone.
        TurnArrow(section, () => section.IsCollapsed = !section.IsCollapsed, () => section.ChevronAngle);

        // Into whichever layout is showing: folding a section mid-game folds
        // it in the game's layout, and leaves the desktop's as it was.
        var collapsed = CollapsedNow;
        collapsed.RemoveAll(key => string.Equals(key, section.Key, StringComparison.OrdinalIgnoreCase));

        if (section.IsCollapsed)
            collapsed.Add(section.Key);

        _settings.Save();

        // The section's rows fade out before they are taken away, and fade in
        // once they are back - see FadeOutThen and FadeIn.
        var rows = _allItems.Where(entry => entry.Section == section && entry.Item != section)
                            .Select(entry => entry.Item).ToList();
        // Side by side the column also eases to its new width - asked for
        // right before the rows change, so the panel's next measure is this
        // one and not some unrelated pass during the fade.
        if (section.IsCollapsed)
        {
            FadeOutThen(rows, () =>
            {
                _sectionsPanel?.AnimateNextWidthChange();
                RefreshVisibleItems();
            });
        }
        else
        {
            // Side by side, after the column has widened: faded in at once,
            // the rows showed squeezed into the narrow column and slid as it
            // grew, CPU and GPU moving under the eye.
            var after = Horizontal ? SectionsPanel.WidthTime : TimeSpan.Zero;

            // Started before the rows are shown, not after: showing them
            // re-fits the window, and resizing a see-through window paints
            // it there and then - with the rows at full strength, before any
            // fade had been set up, so they popped in and then faded.
            var notYet = FadeIn(rows, after);
            _sectionsPanel?.AnimateNextWidthChange();
            RefreshVisibleItems();
            FadeIn(notYet, after);
        }
    }

    // --- Fold animations --------------------------------------------------
    //
    // Only the rows' opacity, render-only: the window still takes its new
    // height in one step. Animating the height itself would re-lay out and
    // resize the widget on every frame, which is what this panel is careful
    // to avoid while a game is running.
    //
    // A fade and nothing else. The rows used to slide 6 px up as they went
    // and down as they came, which read as CPU, RAM and the rest shifting
    // position on every fold - the rows should stay where they are and only
    // appear or disappear.

    /// <summary>
    /// Flips a fold with <paramref name="flip"/> and turns the arrow of
    /// <paramref name="item"/> to its new angle, with a small pop.
    ///
    /// From code, on the click, rather than from triggers on IsCollapsed and
    /// IsExpanded: a trigger's enter actions also run when a row is made
    /// already folded (at start, after a screen change, on a layout switch),
    /// so every folded heading turned and popped each time the rows were
    /// remade. The arrow's resting angle is bound to the row now; this only
    /// adds the motion, from wherever the arrow is drawn - so a second click
    /// mid-turn turns back from there.
    /// </summary>
    /// <param name="angle">The arrow's resting angle, read after the flip.</param>
    private void TurnArrow(object item, Action flip, Func<double> angle)
    {
        var box = RowsHost.ItemContainerGenerator.ContainerFromItem(item) as DependencyObject;
        var chevron = box is null ? null : FindNamed(box, "Chevron");
        var arrow = box is null ? null : FindNamed(box, "Arrow");

        // Read before the flip, which moves the bound resting angle at once.
        double from = (chevron?.RenderTransform as RotateTransform)?.Angle ?? 0;
        flip();

        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        if (chevron?.RenderTransform is RotateTransform { IsFrozen: false } rotate)
        {
            // Stop hands back to the bound angle, which is where it ends anyway.
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(from, angle(), TimeSpan.FromMilliseconds(200))
                {
                    EasingFunction = ease,
                    FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
                });
        }

        if (arrow?.RenderTransform is ScaleTransform { IsFrozen: false } scale)
        {
            // Swells a quarter and settles with a small overshoot, so the
            // click itself is felt, not only the turn.
            var pop = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames
            {
                FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
            };
            pop.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(1.25, TimeSpan.FromMilliseconds(90), ease));
            pop.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(1, TimeSpan.FromMilliseconds(260),
                new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.6 }));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }
    }

    /// <summary>
    /// The element named <paramref name="name"/> inside a row, by walking its
    /// drawn tree: the row templates are picked by type, so the container
    /// has no template of its own to look the name up in.
    /// </summary>
    private static FrameworkElement? FindNamed(DependencyObject parent, string name)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement { Name: var found } element && found == name)
                return element;
            if (FindNamed(child, name) is { } deeper)
                return deeper;
        }
        return null;
    }

    /// <summary>How long folded rows take to fade out before they are removed.</summary>
    private static readonly TimeSpan FoldOutTime = TimeSpan.FromMilliseconds(140);

    /// <summary>How long each unfolded row takes to fade in.</summary>
    private static readonly TimeSpan FoldInTime = TimeSpan.FromMilliseconds(220);

    /// <summary>The removal waiting for a fade-out to end; null when none is.</summary>
    private Action? _pendingFold;

    /// <summary>
    /// Fades <paramref name="leaving"/> out, then runs
    /// <paramref name="apply"/>, which takes them off the panel. Rows that are
    /// not on screen are skipped; with none left it applies at once.
    /// </summary>
    private void FadeOutThen(IEnumerable<object> leaving, Action apply)
    {
        FinishPendingFold();

        var boxes = leaving.Select(item => RowsHost.ItemContainerGenerator.ContainerFromItem(item))
                           .OfType<UIElement>().ToList();
        if (boxes.Count == 0)
        {
            apply();
            return;
        }

        // The cleanup is part of the pending action: if the list comes out
        // unchanged, the containers survive and would otherwise stay faded.
        Action finish = () =>
        {
            apply();
            foreach (var box in boxes)
                box.BeginAnimation(OpacityProperty, null);
        };
        _pendingFold = finish;

        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn };
        var fade = new System.Windows.Media.Animation.DoubleAnimation(0, FoldOutTime) { EasingFunction = ease };
        // Every box's clock raises Completed; only the first one still finds
        // its own action pending, the rest see null or a newer fold.
        fade.Completed += (_, _) =>
        {
            if (_pendingFold == finish)
                FinishPendingFold();
        };

        foreach (var box in boxes)
            box.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Runs a fold still waiting on its fade at once.</summary>
    private void FinishPendingFold()
    {
        var pending = _pendingFold;
        _pendingFold = null;
        pending?.Invoke();
    }

    /// <summary>
    /// Fades <paramref name="arriving"/> in, each a moment after the one
    /// above, so an unfolded list cascades down instead of popping in.
    /// Call after the rows are on the panel; rows not drawn are skipped.
    /// </summary>
    /// <param name="after">Held clear this long first - while their column widens.</param>
    /// <returns>The rows that have no container yet, to fade once they are drawn.</returns>
    private List<object> FadeIn(IEnumerable<object> arriving, TimeSpan after = default)
    {
        var missing = new List<object>();
        int index = 0;
        foreach (var item in arriving)
        {
            if (RowsHost.ItemContainerGenerator.ContainerFromItem(item) is not UIElement box)
            {
                missing.Add(item);
                continue;
            }

            // Capped, so a long sensor list doesn't take a second to finish.
            var delay = after + TimeSpan.FromMilliseconds(Math.Min(index++, 8) * 25);

            // Key frames that hold the start value through the delay. A plain
            // animation with a BeginTime shows the row at full strength until
            // it starts - a flash before the fade. FillBehavior Stop hands the
            // opacity back to its base value (opaque), which the animation
            // ends on anyway; a held animation would override the dimming a
            // section drag sets on the same rows.
            box.BeginAnimation(OpacityProperty, HeldThenEased(0, 1, delay));
        }
        return missing;
    }

    /// <summary>From <paramref name="from"/>, held for <paramref name="delay"/>, then eased to <paramref name="to"/>.</summary>
    private static System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames HeldThenEased(double from, double to, TimeSpan delay)
    {
        var frames = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames
        {
            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
        };
        frames.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(from, TimeSpan.Zero));
        frames.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteDoubleKeyFrame(from, delay));
        frames.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(to, delay + FoldInTime,
            new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }));
        return frames;
    }

    /// <summary>
    /// The folded sections of the layout in use: the game's while one runs and
    /// GameLayout is on, the desktop's otherwise.
    /// </summary>
    private List<string> CollapsedNow
        => _inGame && _settings.GameLayout ? _settings.CollapsedSectionsInGame : _settings.CollapsedSections;

    /// <summary>
    /// Folds and unfolds the sections to match the layout in use - called as a
    /// game starts and ends, so the widget turns compact for the game and back
    /// for the desktop by itself.
    /// </summary>
    private void ApplyLayout()
    {
        var collapsed = CollapsedNow;

        foreach (var entry in _allItems)
            if (entry.Item is SectionRow section)
                section.IsCollapsed = collapsed.Contains(section.Key, StringComparer.OrdinalIgnoreCase);

        // Always, not only when a fold changed: which sections are shown at
        // all differs between the two layouts too (HiddenSections).
        RefreshVisibleItems();
    }
}
