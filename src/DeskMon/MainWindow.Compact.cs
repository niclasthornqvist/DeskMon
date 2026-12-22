using System;
using System.Windows;
using System.Windows.Controls;
using DeskMon.Metrics;

namespace DeskMon;

// Compact mode: the widget shrunk to one line of CPU load, CPU temperature
// and FPS - plus RAM load and GPU temperature - for when the full panel
// is more than is wanted on screen.
public partial class MainWindow
{
    /// <summary>Whether the widget is showing the compact strip instead of its sections.</summary>
    private bool _compact;

    /// <summary>The panel's padding from the markup, put back on leaving compact mode.</summary>
    private Thickness? _fullPadding;

    // The full widget's rows the strip copies. Looked up once by key rather
    // than read from the snapshot again, so the strip shows the same smoothed
    // figure and warning colour as the row it stands in for.
    private MetricRow? _compactCpu, _compactRam, _compactTemp, _compactGpuTemp, _compactFps;

    /// <summary>Both keys - the one in the corner and the one on the strip - flip the mode.</summary>
    private void ToolCompact_Click(object sender, RoutedEventArgs e) => SetCompact(!_compact);

    /// <summary>The right-click menu's tick, which WPF has already flipped by the time this runs.</summary>
    private void MenuCompact_Click(object sender, RoutedEventArgs e) => SetCompact(MenuCompact.IsChecked);

    /// <summary>
    /// Swaps the toolbar and sections for the strip, or back.
    ///
    /// The sections are hidden, not taken out of the list: the rows keep
    /// reading every tick, so peaks, alerts and session history are the same
    /// either way, and coming back costs no rebuild.
    /// </summary>
    /// <param name="save">False when only putting back what settings.json already says.</param>
    private void SetCompact(bool on, bool save = true)
    {
        _compact = on;
        // Kept in step here, the one place the mode changes, rather than in
        // WidgetMenu_Opened: the keys and the tray change it too.
        MenuCompact.IsChecked = on;

        _compactCpu ??= _rows.Find(row => row.Key == "Usage/CPU");
        _compactRam ??= _rows.Find(row => row.Key == "Usage/RAM");
        _compactTemp ??= _rows.Find(row => row.Key == "Temperature/CPU");
        _compactGpuTemp ??= _rows.Find(row => row.Key == "Temperature/GPU");
        _compactFps ??= _rows.Find(row => row.Key == "Game/FPS");

        var full = on ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = full;
        ToolbarDivider.Visibility = full;
        RowsHost.Visibility = full;
        CompactStrip.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

        // Tighter padding while compact: the full widget's 12,9 round a single
        // line made the strip nearly twice as tall as its text.
        _fullPadding ??= Panel.Padding;
        Panel.Padding = on ? new Thickness(9, 4, 9, 4) : _fullPadding.Value;

        if (on)
        {
            // The full widget's pinned width would hold the strip at its size;
            // let go so the window shrinks to the strip.
            _widthLocked = false;
            Width = double.NaN;
            ResizeToContent();
        }
        else if (!Horizontal && _detailsBuilt)
        {
            // Measured again now, as at startup: while compact, LockPanelWidth
            // was skipped, so nothing has pinned the full width yet.
            RelockWidth();
        }
        else
        {
            // Side by side the width follows the columns; before the sensor
            // lists exist the first tick will pin it. Either way only a re-fit.
            RefreshVisibleItems(refit: true);
        }

        UpdateCompact();

        if (save)
        {
            _settings.CompactMode = on;
            _settings.Save();
        }
    }

    /// <summary>
    /// Copies the three rows' text and colour into the strip. Called every
    /// tick, so it also picks up a theme or font change without a hook of its
    /// own; does nothing while the full widget is showing.
    /// </summary>
    private void UpdateCompact()
    {
        if (!_compact)
            return;

        // A little larger than the labels, so the figures are what the eye
        // lands on - the point of a strip this small.
        double valueSize = FontSize + 2;
        ShowCompact(CompactCpuLabel, CompactCpu, _compactCpu, valueSize, show: true);
        ShowCompact(CompactRamLabel, CompactRam, _compactRam, valueSize, show: true);
        ShowCompact(CompactCpuTempLabel, CompactTemp, _compactTemp, valueSize, show: true);
        ShowCompact(CompactGpuTempLabel, CompactGpuTemp, _compactGpuTemp, valueSize, show: true);
        // The TEMP heading has no figure of its own, only the colour to follow.
        CompactTempLabel.Foreground = _theme.Label;
        // A dash rather than the row's "n/a" with no game running: there is
        // nothing wrong to report, just nothing being measured.
        ShowCompact(CompactFpsLabel, CompactFps, _compactFps, valueSize, show: _inGame);
    }

    /// <summary>One label and figure of the strip, from <paramref name="row"/>.</summary>
    /// <param name="show">False shows a dim dash in place of the figure.</param>
    private void ShowCompact(TextBlock label, TextBlock value, MetricRow? row, double valueSize, bool show)
    {
        label.Foreground = _theme.Label;
        value.FontSize = valueSize;

        // A row missing from the registry (renamed or commented out) shows a
        // dash rather than leaving a stale figure or throwing every tick.
        if (row is null || !show)
        {
            value.Text = "–";
            value.Foreground = _theme.Unavailable;
            return;
        }

        value.Text = row.Value;
        value.Foreground = row.ValueBrush;
    }
}
