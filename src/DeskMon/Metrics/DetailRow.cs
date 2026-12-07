using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows.Media;

namespace DeskMon.Metrics;

/// <summary>
/// One line of an expanded metric's list: a sensor's own name and its current
/// value.
///
/// Deliberately plainer than a <see cref="MetricRow"/> - no bar, no warning
/// colours, a smaller and dimmer font. These are reference readings, there to
/// be compared against another tool or to answer "which one is it showing?".
/// The row above them is still the number the widget is for, and it should stay
/// the thing the eye lands on.
/// </summary>
public sealed class DetailRow : INotifyPropertyChanged, IPanelRow
{
    private readonly UiTheme _theme;
    private readonly AppSettings _settings;
    private readonly string _unit;
    private readonly string _note;
    private string _value = "n/a";
    private string _label;

    /// <param name="note">What these rows are, for the tooltip - see <see cref="Metric.DetailNote"/>.</param>
    public DetailRow(string name, string unit, string note, UiTheme theme, AppSettings settings)
    {
        _theme = theme;
        _settings = settings;
        _unit = unit;
        _note = note;
        _label = name;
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

    /// <summary>
    /// The thin accent line down the left of an unfolded list, tying its
    /// lines to the row they belong to - without it, a few grey lines under
    /// CPU read as loose text rather than CPU's own sensors.
    /// </summary>
    public Brush GuideBrush => _theme.AccentAt(0x59);

    /// <summary>Re-reads everything, for a settings change.</summary>
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public Brush LabelBrush => _theme.Label;

    /// <summary>
    /// The text colour, a step brighter than the names: with name and value
    /// in the same grey, the eye had nothing to find the reading by. Still
    /// plain text, not the metric rows' level colours, so the row above
    /// keeps the warnings.
    /// </summary>
    public Brush ValueBrush => _theme.NotesText;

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
    public void Set(Sensors.SensorReading reading)
    {
        Label = reading.Name;
        Key = reading.Key;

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
