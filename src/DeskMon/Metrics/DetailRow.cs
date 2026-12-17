using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows.Media;

namespace DeskMon.Metrics;

/// <summary>
/// One line of an expanded metric's list: a sensor's own name and its current
/// value.
///
/// Plainer than a <see cref="MetricRow"/> - a little bar rather than a full
/// one, a smaller font, all of it on a faint card under the row. These are
/// reference readings, there to be compared against another tool or to answer
/// "which one is it showing?". The row above them is still the number the
/// widget is for, and it should stay the thing the eye lands on; the card and
/// the amber or red of a hot line only make the list quicker to read.
/// </summary>
public sealed class DetailRow : INotifyPropertyChanged, IPanelRow
{
    private readonly UiTheme _theme;
    private readonly AppSettings _settings;
    private readonly string _unit;
    private readonly string _note;
    private string _value = "n/a";
    private string _label;

    /// <summary>The metric the list belongs to: its range sizes the little bar, its limits colour the value.</summary>
    private readonly Metric? _metric;

    /// <param name="note">What these rows are, for the tooltip - see <see cref="Metric.DetailNote"/>.</param>
    /// <param name="metric">Optional so a caller without one still builds a plain line, bar and colours left at rest.</param>
    public DetailRow(string name, string unit, string note, UiTheme theme, AppSettings settings, Metric? metric = null)
    {
        _theme = theme;
        _settings = settings;
        _unit = unit;
        _note = note;
        _label = name;
        _metric = metric;
    }

    // --- The card ------------------------------------------------------------
    //
    // The list is drawn as one soft card under its row, every line a slice of
    // it: the lines were loose grey text on a guide line, hard to tell apart
    // over a game and easy to read as part of the next row. Each line knows
    // its place - see SetPlace - so the first rounds the card's top, the last
    // its bottom, and every other line is a shade lighter to lead the eye
    // across from name to value.

    private int _index;
    private int _count = 1;

    /// <summary>
    /// Called by the metric row once the list is built: where this line sits
    /// in it. Read again on the next refresh - a list rebuilt to another length
    /// moves its ends.
    /// </summary>
    public void SetPlace(int index, int count)
    {
        _index = index;
        _count = count;
        if (!_quiet)
            Refresh();
    }

    private bool IsFirst => _index == 0;
    private bool IsLast => _index == _count - 1;

    /// <summary>Rounded only at the card's own corners, so the slices join into one shape.</summary>
    public System.Windows.CornerRadius CardCorner
        => new(IsFirst ? 6 : 0, IsFirst ? 6 : 0, IsLast ? 6 : 0, IsLast ? 6 : 0);

    /// <summary>A little room above the card and below it, none between its slices.</summary>
    public System.Windows.Thickness CardMargin => new(14, IsFirst ? 2 : 0, 0, IsLast ? 3 : 0);

    /// <summary>Inside the card, more room at its top and bottom edge than between lines.</summary>
    public System.Windows.Thickness CardPadding => new(8, IsFirst ? 3 : 1, 8, IsLast ? 3 : 1);

    /// <summary>The card itself: the panel's shade, faint, so it shows on a light theme as on a dark one.</summary>
    public Brush CardBrush => _theme.Shade(0x0E);

    /// <summary>Every other line a touch lighter, over the card - the stripes a long table uses.</summary>
    public Brush StripeBrush => _index % 2 == 1 ? _theme.Shade(0x08) : Brushes.Transparent;

    /// <summary>An accent edge down the card's left, as the hover strip has - it ties the card to its row.</summary>
    // The theme's shared brush, not AccentAt: that made a new brush per line
    // on every settings keystroke, each Refresh reading it again.
    public Brush CardEdgeBrush => _theme.DetailEdge;

    // --- The little bar ------------------------------------------------------

    /// <summary>
    /// How far along its little bar the reading is, 0 to 1. A number in the
    /// metric's own unit - a temperature, a drive's use - against the metric's
    /// range, so a line's bar means what the row's bar means. One with its own
    /// text - the memory lists, in GB under a row in % - against the biggest
    /// in its list, which shows how they rank.
    /// </summary>
    private double _fraction;

    public System.Windows.GridLength BarShare => new(_fraction, System.Windows.GridUnitType.Star);
    public System.Windows.GridLength BarRestShare => new(1 - _fraction, System.Windows.GridUnitType.Star);

    /// <summary>The little bar's groove - the card's shade, a step stronger.</summary>
    public Brush BarTrackBrush => _theme.Shade(0x14);

    /// <summary>The accent while calm, amber or red once past the metric's limits, as the row's own bar.</summary>
    public Brush BarBrush => _level switch
    {
        2 => _theme.Crit,
        1 => _theme.Warn,
        // Read from the theme each time rather than cached here: a copy kept
        // in the line stayed in the old accent after a theme change, while
        // the card edge beside it took the new one. The theme makes it once
        // per look, so this still builds nothing when a value moves.
        _ => _theme.DetailBar,
    };

    /// <summary>With the widget's bars, so turning those off leaves the list as plain as the rows.</summary>
    public System.Windows.Visibility BarVisibility
        => _settings.ShowBars ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    /// <summary>0 calm, 1 past the metric's warning, 2 past its critical - only for a number in the metric's own unit.</summary>
    private int _level;

    /// <summary>
    /// Works out the bar and the colour for a new reading. <paramref name="biggest"/>
    /// is the largest in the list, for a line with its own text - see _fraction.
    /// </summary>
    private void Measure(Sensors.SensorReading reading, double biggest)
    {
        double fraction = 0;
        int level = 0;

        if (reading.Value is double value && !double.IsNaN(value))
        {
            if (reading.Text is not null)
            {
                fraction = biggest > 0 ? value / biggest : 0;
            }
            else if (_metric is { } metric)
            {
                // A sensor built to run above the row's own gets limits of its
                // own - see RunsHot - or it read amber or red on a card that
                // was fine. Its bar's range ends with them, so it isn't pinned
                // full either.
                var (warn, crit, max) = RunsHot(reading.Name) ?? (metric.Warn, metric.Crit, metric.Max);
                double span = max - metric.Min;
                fraction = span > 0 ? (value - metric.Min) / span : 0;
                level = metric.Exceeds(value, crit) ? 2 : metric.Exceeds(value, warn) ? 1 : 0;
            }
        }

        fraction = System.Math.Clamp(fraction, 0, 1);

        // Told only when it moved: most of these stand still for seconds.
        if (fraction != _fraction)
        {
            _fraction = fraction;
            Announce(nameof(BarShare));
            Announce(nameof(BarRestShare));
        }

        if (level != _level)
        {
            _level = level;
            Announce(nameof(BarBrush));
            Announce(nameof(ValueBrush));
        }
    }

    /// <summary>
    /// Limits for the graphics card's sensors that run hotter than its core
    /// by design, or null for one that goes by the row's. Measured against
    /// the core's 78 / 85 °C, the hot spot - 10-15 K above the core - turned
    /// amber or red in an ordinary game. The hot spot throttles at about
    /// 105-110 °C and GDDR6X memory is rated to about 110, so amber at 95
    /// and red at 105 still warn before either slows down. By name, as the
    /// library reports them: "GPU Hot Spot", "GPU Memory Junction".
    /// </summary>
    private static (double Warn, double Crit, double Max)? RunsHot(string name)
        => name.Contains("Hot Spot", System.StringComparison.OrdinalIgnoreCase)
           || name.Contains("Memory Junction", System.StringComparison.OrdinalIgnoreCase)
            ? (95, 105, 110)
            : null;

    private void Announce(string name)
    {
        if (!_quiet)
            PropertyChanged?.Invoke(this, ChangeArgs.For(name));
    }

    /// <summary>
    /// The sensor's name as the library reports it, e.g. "CCD1 (Tdie)" - or
    /// for a list of things that change, like the programs using the most
    /// memory, whichever is in this place now.
    /// </summary>
    public string Label
    {
        get => _label;
        private set
        {
            if (_label == value)
                return;

            _label = value;
            if (_quiet)
                return;   // shown when unfolded - see SetQuiet
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tooltip)));
        }
    }

    /// <summary>
    /// The full name - a long one is cut short with "…" on the panel - and
    /// what these rows are, as a card like the metric rows' (see Ui.InfoTip).
    /// A "Right-click …" line in the note goes to the card's foot with the
    /// other hints, rather than reading as part of the explanation. Made when
    /// drawn (InfoTip.Later): the memory list's names change as programs swap
    /// places, and each change built a card nobody had asked to see.
    /// </summary>
    public object Tooltip
    {
        get
        {
            var lines = _note.Split('\n');
            bool IsHint(string line) => line.StartsWith("Right-click", System.StringComparison.Ordinal)
                                        || line.StartsWith("Click", System.StringComparison.Ordinal);
            return Ui.InfoTip.Later(_theme, null, Label,
                                    string.Join("\n", lines.Where(l => !IsHint(l))),
                                    hints: lines.Where(IsHint));
        }
    }

    public double ValueWidth => _settings.ValueWidth;
    /// <summary>
    /// Half a point under a metric row, as the peaks are: smaller keeps the
    /// list from competing with the row above, but a full point under, in
    /// grey, Core, CCD1 and Package were still hard to make out over a game.
    /// The guide line and the brighter values do the setting apart now.
    /// </summary>
    public double FontSize => System.Math.Max(8, _settings.FontSize - 0.5);

    /// <summary>Re-reads everything, for a settings change.</summary>
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    /// <summary>
    /// The names - Core, CCD1, Package - brighter than the label grey, which
    /// was hard to read in a smaller font over a game. See UiTheme.LabelBright,
    /// shared with the peaks so the two kinds of small text match.
    /// </summary>
    public Brush LabelBrush => _theme.LabelBright;

    /// <summary>
    /// The text colour, a step brighter than the names: with name and value
    /// in the same grey, the eye had nothing to find the reading by. Still
    /// plain text, not the metric rows' level colours, so the row above
    /// keeps the warnings.
    /// </summary>
    // Amber or red past the metric's limits, as the row's own value turns: a
    // hot spot in the list was the same grey as a cool one, so the line worth
    // looking at had to be read for.
    public Brush ValueBrush => _level switch
    {
        2 => _theme.Crit,
        1 => _theme.Warn,
        _ => _theme.NotesText,
    };

    public string Value
    {
        get => _value;
        private set
        {
            if (_value == value)
                return;

            _value = value;
            if (_quiet)
                return;   // shown when unfolded - see SetQuiet
            // Every tick for an unfolded list: shared args - see ChangeArgs.
            PropertyChanged?.Invoke(this, ChangeArgs.For(nameof(Value)));
        }
    }

    private bool _quiet;

    /// <summary>
    /// Quiet while the row's section is folded - same reasoning as
    /// MetricRow.SetQuiet: hidden but still measured, so each announced
    /// change cost a measure for nothing. Everything is shown again at once.
    /// </summary>
    public void SetQuiet(bool quiet)
    {
        if (_quiet == quiet)
            return;

        _quiet = quiet;
        if (!quiet)
            Refresh();
    }

    /// <summary>
    /// The program's process name when this row is one of the memory lists -
    /// what right-click > End acts on. Null for a sensor or a drive, which
    /// get no menu of their own.
    /// </summary>
    public string? Key { get; private set; }

    /// <summary>Name and value both - the name changes in a list of things that come and go.</summary>
    /// <param name="biggest">The largest value in the list, for the little bar of a line with its own text - see Measure.</param>
    public void Set(Sensors.SensorReading reading, double biggest = 0)
    {
        Label = reading.Name;
        Key = reading.Key;
        Measure(reading, biggest);

        if (reading.Text is { } text)
        {
            Value = text;
            _shown = double.NaN;   // what is on screen isn't a number SetValue can compare with
        }
        else
        {
            SetValue(reading.Value);
        }
    }

    /// <summary>
    /// The number the row shows, so an unchanged one builds no string. Most of
    /// these change only every few seconds, and were formatted every tick.
    /// NaN for none, which equals nothing.
    /// </summary>
    private double _shown = double.NaN;

    /// <summary>
    /// One decimal, unlike the row above. These are for comparing against
    /// another tool, and that is where the tenths matter.
    /// </summary>
    public void SetValue(double? reading)
    {
        if (reading is not double value || double.IsNaN(value))
        {
            _shown = double.NaN;
            Value = "n/a";
            return;
        }

        if (value == _shown)
            return;
        _shown = value;

        string text = value.ToString("0.0", CultureInfo.InvariantCulture);
        Value = _unit.Length > 0 ? text + " " + _unit : text;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
