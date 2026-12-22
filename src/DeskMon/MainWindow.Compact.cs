using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DeskMon.Metrics;

namespace DeskMon;

// Compact mode: the widget shrunk to a row of small cards - CPU and RAM load,
// CPU and GPU temperature and FPS - for when the full panel is more than is
// wanted on screen.
public partial class MainWindow
{
    /// <summary>Whether the widget is showing the compact strip instead of its sections.</summary>
    private bool _compact;

    /// <summary>
    /// The room the strip leaves round itself, inside the panel's border. The
    /// full widget's padding (12,9) round one line of cards made the strip
    /// nearly twice as tall as its text; the cards' own shading already
    /// separates them from the edge.
    /// </summary>
    private static readonly Thickness CompactPadding = new(5, 4, 5, 4);

    /// <summary>
    /// What the number slots were last measured for - see FitCompactSlots - so
    /// the per-tick update measures nothing until the font or size changes.
    /// </summary>
    private (FontFamily Family, double Size, double PixelsPerDip)? _compactSlotsFor;

    // The full widget's rows the strip copies. Looked up once by key rather
    // than read from the snapshot again, so the strip shows the same smoothed
    // figure and warning colour as the row it stands in for.
    private MetricRow? _compactCpu, _compactRam, _compactTemp, _compactGpuTemp, _compactFps;

    /// <summary>The strip's cards, made once on first use - see MakeCompactCells.</summary>
    private CompactCell? _cellCpu, _cellRam, _cellTemp, _cellGpuTemp, _cellFps;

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
        MakeCompactCells();

        var full = on ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = full;
        ToolbarDivider.Visibility = full;
        RowsHost.Visibility = full;
        CompactStrip.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

        // Tighter room round the strip by pulling the strip out over the
        // panel's padding, not by changing the padding: the backdrop picture
        // and the frame (Banner, WidgetEdge) set their reach to the border
        // once, from the padding the panel had then. Shrinking the padding
        // pushed both past the border - the picture over the rounded corners
        // and the brackets clipped off by the window's edge.
        var pad = Panel.Padding;
        CompactStrip.Margin = new Thickness(CompactPadding.Left - pad.Left, CompactPadding.Top - pad.Top,
                                            CompactPadding.Right - pad.Right, CompactPadding.Bottom - pad.Bottom);

        // Every row quiet while compact, as folded rows are: their templates
        // are collapsed, yet each change was still bound every tick for
        // nothing. The values are still kept, which is all the strip reads.
        // Leaving wakes them before the re-fit below measures them, so they
        // come back with current figures - see SetQuiet.
        SetQuiet(_foldedItems);

        // Filled before the re-fit, not after: the figures and their slot
        // widths decide how wide the strip is, and fitting the window to an
        // empty strip left it a size behind until something re-fitted it.
        UpdateCompact();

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

        if (save)
        {
            _settings.CompactMode = on;
            _settings.Save();
        }
    }

    /// <summary>
    /// Puts the five cards in the strip, once. In code rather than markup:
    /// each is the same small stack of parts, and five copies of it in XAML
    /// would have to be kept in step by hand.
    /// </summary>
    private void MakeCompactCells()
    {
        if (_cellCpu is not null)
            return;

        // Two words for the temperatures, not a bare "CPU": a second CPU card
        // would read as the load again.
        _cellCpu = new CompactCell("CPU", "%");
        _cellRam = new CompactCell("RAM", "%");
        _cellTemp = new CompactCell("CPU TEMP", "°C");
        _cellGpuTemp = new CompactCell("GPU TEMP", "°C");
        _cellFps = new CompactCell("FPS", null);

        foreach (var cell in new[] { _cellCpu, _cellRam, _cellTemp, _cellGpuTemp, _cellFps })
            CompactCells.Children.Add(cell.Root);

        // The last card needs no gap before the key that follows it.
        _cellFps.Root.Margin = new Thickness(0);
    }

    /// <summary>
    /// Copies the five rows' text, colour and bar into the cards. Called
    /// every tick, so it also picks up a theme or font change without a hook
    /// of its own; does nothing while the full widget is showing.
    /// </summary>
    private void UpdateCompact()
    {
        if (!_compact || _cellCpu is null || _cellRam is null || _cellTemp is null
            || _cellGpuTemp is null || _cellFps is null)
            return;

        // The number above the text size, the label below it: the figure is
        // what the eye should land on, and the label only says which is
        // which. Kept modest (+3, not more) since the strip is one line: a
        // bigger number made the whole widget taller.
        double numberSize = FontSize + 3;
        double labelSize = Math.Max(8, FontSize - 2);
        FitCompactSlots(numberSize);

        _cellCpu.Show(_compactCpu, _theme, numberSize, labelSize, show: true);
        _cellRam.Show(_compactRam, _theme, numberSize, labelSize, show: true);
        _cellTemp.Show(_compactTemp, _theme, numberSize, labelSize, show: true);
        _cellGpuTemp.Show(_compactGpuTemp, _theme, numberSize, labelSize, show: true);
        // A dash rather than the row's "n/a" with no game running: there is
        // nothing wrong to report, just nothing being measured.
        _cellFps.Show(_compactFps, _theme, numberSize, labelSize, show: _inGame);
    }

    /// <summary>
    /// Gives every card's number a slot as wide as three digits - 100 %, a
    /// temperature past 100 °C, FPS up to 999 - at the size and font it is
    /// drawn in, so the unit after it keeps its place as the number gains or
    /// loses a digit, and the cards keep their widths. Measured again only
    /// when the font, size or DPI changes.
    /// </summary>
    private void FitCompactSlots(double numberSize)
    {
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var key = (FontFamily, numberSize, pixelsPerDip);
        if (_compactSlotsFor == key)
            return;
        _compactSlotsFor = key;

        var bold = new Typeface(FontFamily, FontStyle, FontWeights.Bold, FontStretch);
        double widest = 0;
        // "n/a" too, which a proportional font can draw wider than "100".
        foreach (string text in new[] { "100", "999", "n/a" })
            widest = Math.Max(widest, new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                                        bold, numberSize, Brushes.White, pixelsPerDip).WidthIncludingTrailingWhitespace);

        foreach (var cell in new[] { _cellCpu, _cellRam, _cellTemp, _cellGpuTemp, _cellFps })
            if (cell is not null)
                cell.Number.MinWidth = Math.Ceiling(widest);
    }

    /// <summary>
    /// One card of the strip, on a single line: a small dim label, then the
    /// number with its smaller unit. The card is faintly shaded so the five
    /// read as separate gauges rather than one run of text. One line, with no
    /// bar under it: a label above the number and a bar below made the
    /// widget twice as tall for what one line says.
    /// </summary>
    private sealed class CompactCell
    {
        public Border Root { get; }
        public TextBlock Number { get; }
        private readonly TextBlock _label;
        private readonly TextBlock? _unit;

        public CompactCell(string label, string? unit)
        {
            // All three on the bottom edge, nudged up to the number's baseline
            // in Show: centred, the smaller label and unit sat visibly high.
            _label = new TextBlock
            {
                Text = label, FontWeight = FontWeights.SemiBold, Opacity = 0.8,
                VerticalAlignment = VerticalAlignment.Bottom,
            };

            // The number left-aligned in a slot sized for three digits (see
            // FitCompactSlots) and the unit after the slot: both keep their
            // place whatever the reading.
            Number = new TextBlock { FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Bottom };

            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(_label);
            line.Children.Add(Number);
            if (unit is not null)
            {
                // Smaller and dimmer than the number, so the digits carry the
                // reading and the unit only qualifies it.
                _unit = new TextBlock
                {
                    Text = unit, FontWeight = FontWeights.SemiBold, Opacity = 0.65,
                    VerticalAlignment = VerticalAlignment.Bottom,
                };
                line.Children.Add(_unit);
            }

            Root = new Border
            {
                Child = line,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 1, 7, 1),
                Margin = new Thickness(0, 0, 4, 0),
                // Not hit-testable, so a press anywhere on the strip still
                // reaches the panel and drags the widget.
                IsHitTestVisible = false,
            };
            Root.SetResourceReference(Border.BackgroundProperty, "Theme.Ov.0F");
        }

        /// <param name="show">False shows a dim dash.</param>
        public void Show(MetricRow? row, UiTheme theme, double numberSize, double labelSize, bool show)
        {
            _label.Foreground = theme.Label;
            _label.FontSize = labelSize;
            Number.FontSize = numberSize;

            // Bottom-aligned text sits on its descent, which grows with size,
            // so the smaller texts are lifted by the difference - about a fifth
            // of the size gap - to share the number's baseline.
            _label.Margin = new Thickness(0, 0, 5, (numberSize - labelSize) * 0.2);
            if (_unit is not null)
            {
                double unitSize = Math.Max(8, numberSize * 0.7);
                _unit.FontSize = unitSize;
                _unit.Margin = new Thickness(2, 0, 0, (numberSize - unitSize) * 0.2);
            }

            // A row missing from the registry (renamed or commented out) shows
            // a dash rather than leaving a stale figure or throwing every tick.
            if (row is null || !show)
            {
                Fill("–", theme.Unavailable, withUnit: false);
                return;
            }

            // MetricRow writes "15 %" - the number, a space, the unit - or
            // "n/a", which has no space and no unit to show.
            string text = row.Value;
            int space = text.LastIndexOf(' ');
            Fill(space > 0 ? text[..space] : text, row.ValueBrush, withUnit: space > 0);
        }

        /// <summary>
        /// The number and its unit in the same colour. A missing reading hides
        /// the unit but keeps its room, so the card keeps its width.
        /// </summary>
        private void Fill(string number, Brush brush, bool withUnit)
        {
            Number.Text = number;
            Number.Foreground = brush;
            if (_unit is null)
                return;

            _unit.Foreground = brush;
            _unit.Visibility = withUnit ? Visibility.Visible : Visibility.Hidden;
        }
    }
}
