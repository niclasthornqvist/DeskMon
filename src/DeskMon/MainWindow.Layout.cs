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
        double minLeft = SystemParameters.VirtualScreenLeft;
        double minTop = SystemParameters.VirtualScreenTop;
        double maxLeft = minLeft + SystemParameters.VirtualScreenWidth - ActualWidth;
        double maxTop = minTop + SystemParameters.VirtualScreenHeight - ActualHeight;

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

        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Save();
    }

    // --- Moving a section by its heading ----------------------------------

    /// <summary>The heading pressed and not yet let go of; null otherwise.</summary>
    private SectionRow? _pressedSection;

    /// <summary>Where it was pressed, in the panel's coordinates.</summary>
    private Point _pressedAt;

    /// <summary>The press has moved far enough to be a drag rather than a click.</summary>
    private bool _draggingSection;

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
        if (_pressedSection is not { } moving || e.LeftButton != MouseButtonState.Pressed)
            return;

        if (!_draggingSection)
        {
            var at = e.GetPosition(Panel);
            if (Math.Abs(at.Y - _pressedAt.Y) < SystemParameters.MinimumVerticalDragDistance
                && Math.Abs(at.X - _pressedAt.X) < SystemParameters.MinimumHorizontalDragDistance)
                return;

            _draggingSection = true;
            moving.IsDragging = true;
            Mouse.OverrideCursor = Horizontal ? Cursors.SizeWE : Cursors.SizeNS;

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
    private void Panel_LostMouseCapture(object sender, MouseEventArgs e) => EndSectionDrag();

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
    }

    /// <summary>
    /// Puts the dragged section where the mouse is: after every other section
    /// whose middle is above the mouse, before the rest.
    ///
    /// Measured against the middles rather than the edges, and with the
    /// dragged section itself left out, so a short section dragged past a tall
    /// one doesn't swap back and forth: once it has moved, the mouse has to go
    /// back past the other one's middle - its new middle - to move it again.
    /// </summary>
    /// <param name="at">Where the mouse is along the way the sections run: down when stacked, across when side by side.</param>
    private void DragSectionTo(SectionRow moving, double at)
    {
        var sections = VisibleSectionBounds();
        int current = sections.FindIndex(s => s.Section == moving);
        if (current < 0)
            return;

        var others = sections.Where(s => s.Section != moving).ToList();
        int index = others.Count(s => (s.Start + s.End) / 2 < at);

        SectionRow? before = index < others.Count ? others[index].Section : null;
        SectionRow? nowBefore = current + 1 < sections.Count ? sections[current + 1].Section : null;

        if (before != nowBefore)
            MoveSection(moving, before);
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
            if (RowsHost.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement box)
                continue;

            var corner = box.TranslatePoint(new Point(0, 0), RowsHost);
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
    private void MoveSection(SectionRow moving, SectionRow? before)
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

        RefreshVisibleItems();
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
        section.IsCollapsed = !section.IsCollapsed;

        // Into whichever layout is showing: folding a section mid-game folds
        // it in the game's layout, and leaves the desktop's as it was.
        var collapsed = CollapsedNow;
        collapsed.RemoveAll(key => string.Equals(key, section.Key, StringComparison.OrdinalIgnoreCase));

        if (section.IsCollapsed)
            collapsed.Add(section.Key);

        _settings.Save();
        RefreshVisibleItems();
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
