using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskMon.Metrics;

namespace DeskMon.Ui;

/// <summary>
/// A one-line strip - FPS | CPU | GPU - in the top-right corner of the monitor
/// the game is on, for when the widget is too small to read, or hidden, in the
/// middle of a fight.
///
/// It is the opposite of the other windows in every way that matters over a
/// game: it can never be clicked, never take focus and never appear in Alt+Tab.
/// Clicks pass straight through it to the game underneath, so it can sit over
/// the game's own HUD without getting in the way of it.
///
/// On a small dark see-through panel rather than outlined digits: with three
/// readings side by side, outlines turned the line into a black smear, while a
/// panel keeps the small text readable over a bright sky and a dark corridor
/// alike, and the coloured labels tell the readings apart at a glance.
///
/// Placed in device pixels against the monitor rather than in WPF units against
/// the work area: the corner wanted is the game's, and a fullscreen game covers
/// the taskbar, so the work area would leave a gap the size of it.
/// </summary>
public sealed class FpsOverlayWindow : Window
{
    /// <summary>
    /// Gap between the panel and the screen's top and right edges, in WPF
    /// units, so it is scaled like everything else.
    /// </summary>
    private const double CornerGap = 4;   // was 12: tucked right into the corner, clear of the game's own HUD

    /// <summary>
    /// The gap above it, smaller than the side gap: the top edge of the screen
    /// is wasted space in most games, so it sits nearly flush there. One unit
    /// rather than none, so the panel's lit top edge still shows.
    /// </summary>
    private const double TopGap = 1;

    /// <summary>
    /// The labels' colours. Fixed rather than taken from the theme: they are
    /// there to tell the three readings apart at a glance, and a theme with one
    /// accent would make them all the same. Picked to stay clear on the dark
    /// panel whatever the game behind it.
    ///
    /// No green among them: the values are drawn in the theme's normal colour,
    /// which is green, and a green label ran into its own figure.
    /// </summary>
    private static readonly Brush FpsLabel = Frozen(Color.FromRgb(0xB8, 0x8C, 0xFF));   // violet
    private static readonly Brush CpuLabel = Frozen(Color.FromRgb(0x4F, 0xC3, 0xF7));   // sky blue
    private static readonly Brush GpuLabel = Frozen(Color.FromRgb(0xFF, 0xA5, 0x4D));   // orange

    /// <summary>
    /// A soft red for the lowest FPS: it is the "how bad did it get" figure,
    /// and red tells it from the live FPS beside it without a second glance.
    /// </summary>
    private static readonly Brush LowLabel = Frozen(Color.FromRgb(0xFF, 0x6B, 0x7A));

    /// <summary>
    /// The figures, in a near-white rather than the theme's normal colour:
    /// the strip was made smaller, and at the smaller size the theme green on
    /// the dark panel lost too much contrast to read at a glance mid-fight.
    /// White keeps the most contrast and lets the coloured labels and bars
    /// carry the "which reading is which".
    /// </summary>
    private static readonly Brush ValueBrush = Frozen(Color.FromRgb(0xF4, 0xF6, 0xFA));

    /// <summary>
    /// Readings this soon after a reset are not counted toward the lowest: a
    /// game's first seconds are a loading screen or shader compile, and one
    /// 4 FPS reading there would pin the LOW figure for the whole session.
    /// </summary>
    private static readonly TimeSpan LowestWarmUp = TimeSpan.FromSeconds(10);

    private readonly AppSettings _settings;
    private readonly UiTheme _theme;
    private readonly TopmostGuard _topmost;

    private readonly Strip _strip = new();

    private IntPtr _handle;

    /// <summary>
    /// The part of the screen the game is drawn on, in device pixels - what
    /// the overlay sits in the top-right corner of. Empty until it is placed.
    /// </summary>
    private RECT _target;

    private double? _fps;
    private double? _lowest;
    private DateTime _lowestSince = DateTime.UtcNow;
    private double? _cpu;
    private double? _gpu;

    /// <summary>What was last drawn, so an unchanged reading redraws nothing.</summary>
    private string? _drawnKey;

    private bool _allowClose;

    public FpsOverlayWindow(AppSettings settings, UiTheme theme)
    {
        _settings = settings;
        _theme = theme;

        Title = "DeskMon FPS";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = true;   // always: it is no use behind the game
        UseLayoutRounding = true;

        // Off screen until it is anchored, so the first show doesn't flash it
        // up wherever Windows would have put a new window.
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;

        Content = _strip;

        _topmost = new TopmostGuard(this);

        // Kept to the corner as it grows and shrinks: SizeToContent keeps the
        // left edge where it was, so 99 turning into 100 would otherwise push
        // the figure off the right of the screen.
        //
        // Twice: now, by the new layout size, and again once the window has
        // really been resized. SizeChanged arrives before Windows has resized
        // the window, so the window's own rectangle still has the old width
        // at that point - anchoring by it alone put the right edge of a wider
        // figure, the "FPS", off the screen.
        SizeChanged += (_, _) =>
        {
            Anchor();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Anchor));
        };

        // The text is built for one DPI; another monitor needs it again.
        DpiChanged += (_, _) => Redraw();

        ApplyStyle();
    }

    /// <summary>
    /// Hidden rather than closed, like the other windows: a closed window can
    /// never be shown again, and the next refresh would throw. A WM_CLOSE can
    /// reach it from outside - Build.ps1 asks the first visible DeskMon window
    /// it finds to close, and during a game this one is on top.
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);

        if (_allowClose)
            return;

        e.Cancel = true;
        Hide();
    }

    public void AllowClose() => _allowClose = true;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;

        // Click-through, never activated, kept out of Alt+Tab. These are also
        // the styles ForegroundState reads as "an overlay, not a game", so the
        // overlay can never be mistaken for one.
        int style = GetWindowLong(_handle, GWL_EXSTYLE);
        SetWindowLong(_handle, GWL_EXSTYLE,
                      style | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

        if (PresentationSource.FromVisual(this) is HwndSource source)
            _topmost.Attach(source);   // see TopmostGuard for how it gets lost
    }

    /// <summary>
    /// Shows it in the top-right corner of the game - see <see cref="TargetFor"/>
    /// - or of the primary monitor if there is no window to go by. Cheap
    /// enough to call on every refresh: it only moves when the game did.
    /// </summary>
    public void ShowOn(IntPtr gameWindow)
    {
        var target = TargetFor(gameWindow);

        bool moved = !Same(target, _target);
        _target = target;

        // The monitor first, so that the size settling during Show() already
        // anchors it to the right corner.
        if (!IsVisible)
            Show();

        if (moved)
            Anchor();
        else
            _topmost.Check();

        // A borderless game is often topmost itself, and brought forward after
        // the overlay it covers it - the figure is no use under the game. The
        // game is passed so the guard never backs off from it - see KeepAbove.
        _topmost.KeepAbove(gameWindow);
    }

    /// <summary>
    /// The frame rate, always in the theme's normal colour - see <see cref="BrushFor"/>.
    /// A dash while there is no reading yet.
    /// </summary>
    public void SetFps(double? fps)
    {
        _fps = Clean(fps);

        // Only real readings past the warm-up count: a dash is "no reading",
        // not zero, and would otherwise read as the worst moment of the game.
        if (_fps is double now && now > 0 && DateTime.UtcNow - _lowestSince >= LowestWarmUp)
            _lowest = _lowest is double low ? Math.Min(low, now) : now;

        Refresh();
    }

    /// <summary>
    /// Starts the lowest FPS over, for a new game: the overlay window outlives
    /// a game, and the last one's worst moment means nothing in the next.
    /// </summary>
    public void ResetLowest()
    {
        _lowest = null;
        _lowestSince = DateTime.UtcNow;
        Refresh();
    }

    /// <summary>
    /// CPU and GPU load, %. Set from the sensor tick rather than the overlay's
    /// own timer: the sensors are read there anyway, and reading them twice
    /// would cost more than the overlay is worth.
    /// </summary>
    public void SetLoads(double? cpu, double? gpu)
    {
        _cpu = Clean(cpu);
        _gpu = Clean(gpu);
        Refresh();
    }

    /// <summary>A NaN is shown as a dash, like no reading at all, not as "NaN".</summary>
    private static double? Clean(double? value)
        => value is double v && double.IsNaN(v) ? null : value;

    /// <summary>
    /// Redraws only when what is shown has changed: SetFps comes twice a
    /// second and SetLoads every tick, and most of the time nothing did.
    /// </summary>
    private void Refresh()
    {
        string key = $"{FpsText(_fps)}|{FpsText(_lowest)}|{LoadText(_cpu)}|{LoadText(_gpu)}";
        if (key == _drawnKey)
            return;

        _drawnKey = key;
        Redraw();
    }

    /// <summary>
    /// One decimal, asked for so small changes show (59.4 vs 60.0). Invariant
    /// culture keeps it a dot rather than a Swedish comma.
    /// </summary>
    private static string FpsText(double? fps)
        => fps is double shown ? shown.ToString("0.0", CultureInfo.InvariantCulture) : "–";

    /// <summary>Whole percent: a tenth of a percent of load is only noise.</summary>
    private static string LoadText(double? load)
        => load is double shown ? Math.Round(shown).ToString("0", CultureInfo.InvariantCulture) + "%" : "–";

    /// <summary>
    /// An alert under the figure - "CPU temperature 92 °C" - in the red of a
    /// critical reading, for <see cref="AlertShownFor"/>. Over a fullscreen
    /// game this is the one place a warning can be seen: Windows holds
    /// notifications back until the game is left.
    /// </summary>
    public void ShowAlert(string text)
    {
        _alert = text;
        _alertTimer ??= new DispatcherTimer(AlertShownFor, DispatcherPriority.Normal, (_, _) =>
        {
            _alertTimer!.Stop();
            _alert = null;
            Redraw();
        }, Dispatcher);
        _alertTimer.Stop();
        _alertTimer.Start();
        Redraw();
    }

    private static readonly TimeSpan AlertShownFor = TimeSpan.FromSeconds(12);
    private string? _alert;
    private DispatcherTimer? _alertTimer;

    /// <summary>
    /// Re-reads the font, size, opacity and colours. The theme's brushes are
    /// replaced rather than edited when a colour changes, so they have to be
    /// fetched again - see UiTheme.Apply.
    /// </summary>
    public void ApplyStyle()
    {
        Opacity = Math.Clamp(_settings.FpsOverlayOpacity, 0.1, 1.0);

        _drawnKey = null;   // force the redraw: the font or size may be new
        Refresh();
    }

    private void Redraw()
    {
        // 0.4 of the setting (was 0.5): the strip still covered too much of
        // the game. The default 36 now gives ~14 px text; readability is kept
        // by the brighter figures, smaller decimals and bolder labels rather
        // than by size. A floor of 8 so the smallest setting stays legible.
        double size = Math.Max(8, Math.Clamp(_settings.FpsOverlaySize, 12, 160) * 0.4);

        // The widest each value is likely to get, so the strip keeps its width
        // as the digits change instead of twitching left and right every tick.
        // FPS is drawn larger than the rest: it is what the overlay is for, so
        // it is the figure the eye should land on first. LOW sits right after
        // it, joined without a divider, since the two read as one FPS group.
        // The FPS decimals are drawn small so the whole number is what reads;
        // CPU and GPU get a thin load bar, readable from the corner of the eye
        // without reading the digits at all.
        var parts = new[]
        {
            new Strip.Part("FPS", FpsLabel, FpsText(_fps), BrushFor(_fps), "000.0", Scale: 1.3, SmallDecimals: true),
            new Strip.Part("LOW", LowLabel, FpsText(_lowest), BrushFor(_lowest), "000.0", Joined: true, SmallDecimals: true),
            new Strip.Part("CPU", CpuLabel, LoadText(_cpu), BrushFor(_cpu), "100%", Fill: _cpu / 100),
            new Strip.Part("GPU", GpuLabel, LoadText(_gpu), BrushFor(_gpu), "100%", Fill: _gpu / 100),
        };

        _strip.Draw(parts, _alert, SafeFont(_settings.FontFamily), size, _theme.Crit,
                    VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }

    /// <summary>
    /// Where the game is drawn: its window's inside - the client area, without
    /// title bar or borders - cut to the monitor it is on.
    ///
    /// For a fullscreen game that is the whole monitor, so the overlay is in
    /// the screen's corner as before. For a game played in a window, one on
    /// the "always a game" list, it is the window's own corner, and it follows
    /// the window when it is moved. The cut keeps it on screen for a window
    /// pushed partly off the edge.
    /// </summary>
    private static RECT TargetFor(IntPtr gameWindow)
    {
        IntPtr monitor = gameWindow != IntPtr.Zero
            ? MonitorFromWindow(gameWindow, MONITOR_DEFAULTTONEAREST)
            : MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY);

        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info))
            return default;

        var screen = info.rcMonitor;

        if (gameWindow == IntPtr.Zero || IsIconic(gameWindow) || !GetClientRect(gameWindow, out var client))
            return screen;

        var corner = new POINT { X = client.Left, Y = client.Top };
        if (!ClientToScreen(gameWindow, ref corner))
            return screen;

        var drawn = new RECT
        {
            Left = Math.Max(corner.X, screen.Left),
            Top = Math.Max(corner.Y, screen.Top),
            Right = Math.Min(corner.X + client.Right - client.Left, screen.Right),
            Bottom = Math.Min(corner.Y + client.Bottom - client.Top, screen.Bottom),
        };

        // A window entirely off this monitor, or one too small to matter.
        return drawn.Right - drawn.Left > 0 && drawn.Bottom - drawn.Top > 0 ? drawn : screen;
    }

    private static bool Same(RECT a, RECT b)
        => a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    /// <summary>Moves it to the top-right corner of <see cref="_target"/>.</summary>
    private void Anchor()
    {
        if (_handle == IntPtr.Zero || Same(_target, default) || !GetWindowRect(_handle, out var bounds))
            return;

        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int gap = (int)Math.Round(CornerGap * scale);
        int topGap = (int)Math.Round(TopGap * scale);

        // The wider of what the window is and what the layout says it is about
        // to be - see the SizeChanged handler for why they can differ.
        int width = Math.Max(bounds.Right - bounds.Left, (int)Math.Ceiling(ActualWidth * scale));

        SetWindowPos(_handle, HWND_TOPMOST,
                     _target.Right - width - gap, _target.Top + topGap,
                     0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// One colour whatever the reading. The FPS used to turn amber and red
    /// with the FPS row's thresholds, but over a game the shifting colour was
    /// more distracting than useful, and the amber was hard to read on light
    /// HUDs - the loads follow the same rule so the line reads as one. White
    /// rather than the theme colour - see <see cref="ValueBrush"/>.
    /// </summary>
    private Brush BrushFor(double? value)
        => value is double ? ValueBrush : _theme.Unavailable;

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>The font asked for last and what it gave, as every changed reading asks.</summary>
    private static (string Name, FontFamily Family)? _font;

    private static FontFamily SafeFont(string name)
    {
        if (_font is { } known && known.Name == name)
            return known.Family;

        FontFamily family;
        try { family = new FontFamily(name); }
        catch { family = new FontFamily("Consolas"); }

        _font = (name, family);
        return family;
    }

    /// <summary>
    /// The strip itself: "FPS 120.0  LOW 84.2 | CPU 23% | GPU 94%" on a
    /// rounded dark panel, with an alert line under it when there is one.
    ///
    /// Drawn by hand rather than built from TextBlocks and Borders: it is
    /// redrawn up to twice a second over a game, and a handful of FormattedText
    /// is far lighter than a layout pass through a tree of elements.
    /// </summary>
    private sealed class Strip : FrameworkElement
    {
        /// <param name="Label">"FPS", "CPU"...</param>
        /// <param name="Value">What is shown after the label.</param>
        /// <param name="Widest">The widest the value is likely to get - the room kept for it.</param>
        /// <param name="Scale">The value's size against the others - the headline figure is drawn larger.</param>
        /// <param name="Joined">Follows the part before it without a divider, as one group.</param>
        /// <param name="Fill">0-1 for a thin bar under the value in the label's colour; null for none.</param>
        /// <param name="SmallDecimals">Draws ".4" smaller and dimmer, so the whole number is what reads.</param>
        public readonly record struct Part(string Label, Brush LabelBrush, string Value, Brush ValueBrush, string Widest,
                                           double Scale = 1.0, bool Joined = false, double? Fill = null,
                                           bool SmallDecimals = false);

        /// <summary>
        /// Dark but not opaque, so the game still shows faintly through, and
        /// dark whatever the theme: a light theme's panel would wash the text
        /// out over a bright game. A slight top-to-bottom shade gives it the
        /// same lit-glass feel as the widget instead of a flat grey slab.
        /// </summary>
        // A touch more opaque than before: smaller text needs a calmer background.
        private static readonly Brush PanelBrush = FrozenGradient(Color.FromArgb(0xE4, 0x1A, 0x1D, 0x26),
                                                                  Color.FromArgb(0xD8, 0x08, 0x09, 0x0D));

        /// <summary>Brighter along the top than the bottom, like light falling on the panel's rim.</summary>
        private static readonly Pen PanelEdge = FrozenPen(FrozenGradient(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF),
                                                                         Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)));

        private static readonly Brush DividerBrush = Frozen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));

        /// <summary>
        /// Under every piece of text, a pixel down: keeps thin digits readable
        /// where the see-through panel lets a bright game through.
        /// </summary>
        private static readonly Brush ShadowBrush = Frozen(Color.FromArgb(0xA0, 0x00, 0x00, 0x00));

        /// <summary>The empty part of a load bar: faint, so the filled part is what shows.</summary>
        private static readonly Brush TrackBrush = Frozen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));

        /// <summary>
        /// The glow line along the bottom edge, running through the three label
        /// colours. It replaced the violet stripe down the left: it marks the
        /// strip as DeskMon's just as well, ties the readings' colours
        /// together, and costs no width.
        /// </summary>
        private static readonly Brush GlowBrush = FrozenGlow();

        private readonly List<(FormattedText Text, FormattedText Shadow, Point At)> _texts = new();
        private readonly List<Rect> _dividers = new();
        private readonly List<(Rect Track, Rect Fill, Brush Brush)> _bars = new();

        // Kept between redraws: the FPS decimal changes on nearly every
        // update over a game, and each redraw made the labels, their shadows
        // and the fixed "widest" texts again although none of them can change
        // until the font, size or DPI does. Dropped when one of those changes.
        private (FontFamily Family, double Size, double PixelsPerDip)? _cachedFor;
        private readonly Dictionary<(string Text, Brush Brush), FormattedText> _labels = new();
        private readonly Dictionary<(string Text, double Size, bool SmallDecimals), double> _widest = new();

        /// <summary>
        /// The dimmed copy of each brush the small decimals are drawn in, made
        /// once per brush rather than cloned and frozen on every redraw. Weak,
        /// so a theme brush replaced by a colour change isn't kept alive here.
        /// </summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Brush, Brush> Dimmed = new();
        private Size _size;
        private double _radius;
        private double _glowHeight;

        /// <param name="alert">A line under the readings, right-aligned; null for none.</param>
        public void Draw(IReadOnlyList<Part> parts, string? alert, FontFamily family, double size,
                         Brush alertBrush, double pixelsPerDip)
        {
            _texts.Clear();
            _dividers.Clear();
            _bars.Clear();

            var bold = new Typeface(family, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

            // The cached texts were measured for one font, size and DPI.
            var style = (family, size, pixelsPerDip);
            if (_cachedFor != style)
            {
                _cachedFor = style;
                _labels.Clear();
                _widest.Clear();
            }

            // Everything in proportion to the text, so the size setting scales
            // the whole strip and not just the letters inside a fixed box.
            // Tighter than before all round, so the smaller strip is smaller
            // in its padding too and not just in its letters.
            _glowHeight = Math.Max(1.5, Math.Round(size * 0.12 * 2) / 2);
            double padLeft = size * 0.6;
            double padRight = size * 0.6;
            double padY = size * 0.25;
            double labelGap = size * 0.28;
            double divider = size * 1.0;   // the room between two readings, line in its middle
            double joinGap = size * 0.65;  // between joined parts: closer than a divider, so they read as one
            double barHeight = Math.Max(2, Math.Round(size * 0.12));
            var bars = new List<(double X, double Width, double Fill, Brush Brush)>();

            // Laid out from x = 0 first; moved right afterwards if the alert
            // under it is the wider of the two, so both end on the right edge.
            var line = new List<(FormattedText Text, FormattedText Shadow, double X)>();
            double x = 0;
            double height = 0;

            for (int i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                double valueSize = size * part.Scale;

                if (i > 0 && part.Joined)
                {
                    x += joinGap;
                }
                else if (i > 0)
                {
                    _dividers.Add(new Rect(x + divider / 2, 0, 1, 0));   // height set once the line's is known
                    x += divider;
                }

                // Labels smaller and lighter than the values, so the numbers
                // are what the eye lands on; the same size for every label so
                // the larger FPS doesn't drag its own label up with it.
                // Bold labels (were semi-bold): at the smaller size the thinner
                // strokes of a semi-bold faded into the panel.
                var label = Label(part.Label, bold, size * 0.68, part.LabelBrush, pixelsPerDip);
                var value = Value(part.Value, bold, valueSize, part.ValueBrush, pixelsPerDip, part.SmallDecimals);
                double room = Math.Max(value.Width, Widest(part.Widest, bold, valueSize, pixelsPerDip, part.SmallDecimals));

                // Baselines lined up: the label's smaller text would otherwise
                // sit high, its top level with the value's.
                line.Add((label, Label(part.Label, bold, size * 0.68, ShadowBrush, pixelsPerDip), x));
                x += label.Width + labelGap;
                line.Add((value, Value(part.Value, bold, valueSize, ShadowBrush, pixelsPerDip, part.SmallDecimals),
                          x + room - value.Width));   // right-aligned in its room, so digits stay put

                // Under the whole room, not just the digits, so the bar keeps
                // its length as "9%" turns into "90%".
                if (part.Fill is double fill && !double.IsNaN(fill))
                    bars.Add((x, room, Math.Clamp(fill, 0, 1), part.LabelBrush));
                x += room;

                height = Math.Max(height, value.Height);
            }

            double stripWidth = x;
            double baseline = line.Count > 0 ? line.Max(t => t.Text.Baseline) : 0;

            FormattedText? alertText = alert is null ? null : Text(alert, bold, size * 0.85, alertBrush, pixelsPerDip);
            double innerWidth = Math.Max(stripWidth, alertText?.Width ?? 0);
            double shift = innerWidth - stripWidth;

            foreach (var (text, shadow, at) in line)
                _texts.Add((text, shadow, new Point(padLeft + shift + at, padY + baseline - text.Baseline)));

            // The dividers a little shorter than the text, so they read as
            // separators and not as a box drawn round each reading.
            for (int i = 0; i < _dividers.Count; i++)
            {
                var d = _dividers[i];
                _dividers[i] = new Rect(padLeft + shift + d.X, padY + height * 0.22, 1, height * 0.56);
            }

            // Just under the digits' baseline, in the room the line keeps for
            // descenders - which digits and % never use - so the bars add no
            // height to the strip.
            double barTop = padY + baseline + Math.Max(1, size * 0.14);
            foreach (var (bx, width, fill, brush) in bars)
            {
                double left = padLeft + shift + bx;
                _bars.Add((new Rect(left, barTop, width, barHeight),
                           new Rect(left, barTop, Math.Round(width * fill), barHeight), brush));
            }

            double totalHeight = padY * 2 + height;
            if (alertText is not null)
            {
                double top = padY + height + size * 0.2;
                var alertShadow = Text(alert!, bold, size * 0.85, ShadowBrush, pixelsPerDip);
                _texts.Add((alertText, alertShadow, new Point(padLeft + innerWidth - alertText.Width, top)));
                totalHeight = top + alertText.Height + padY;
            }

            _size = new Size(Math.Ceiling(innerWidth + padLeft + padRight), Math.Ceiling(totalHeight));
            _radius = Math.Min(size * 0.35, _size.Height / 2);   // squarer than before: crisper, more HUD-like

            InvalidateMeasure();
            InvalidateVisual();
        }

        protected override Size MeasureOverride(Size available) => _size;

        protected override void OnRender(DrawingContext context)
        {
            if (_size.Width <= 0 || _size.Height <= 0)
                return;

            // Inset half a pixel so the 1 px edge lands on whole pixels and
            // stays sharp rather than smeared over two.
            var panel = new Rect(0.5, 0.5, _size.Width - 1, _size.Height - 1);
            context.DrawRoundedRectangle(PanelBrush, null, panel, _radius, _radius);

            // The glow line along the bottom, clipped to the panel's rounded
            // shape so it follows the corners instead of poking square out of
            // them - see GlowBrush.
            context.PushClip(new RectangleGeometry(panel, _radius, _radius));
            context.DrawRectangle(GlowBrush, null, new Rect(0, _size.Height - _glowHeight, _size.Width, _glowHeight));
            context.Pop();

            // The edge last, so it runs over the glow line's ends too.
            context.DrawRoundedRectangle(null, PanelEdge, panel, _radius, _radius);

            foreach (var d in _dividers)
                context.DrawRectangle(DividerBrush, null, d);

            // Rounded ends so a thin bar reads as a gauge, not a stray line.
            foreach (var (track, fill, brush) in _bars)
            {
                double r = track.Height / 2;
                context.DrawRoundedRectangle(TrackBrush, null, track, r, r);
                if (fill.Width > 0)
                    context.DrawRoundedRectangle(brush, null, fill, r, r);
            }

            foreach (var (text, shadow, at) in _texts)
            {
                context.DrawText(shadow, new Point(at.X, at.Y + 1));
                context.DrawText(text, at);
            }
        }

        private static FormattedText Text(string text, Typeface typeface, double size, Brush brush, double pixelsPerDip)
            => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                   typeface, size, brush, pixelsPerDip);

        /// <summary>
        /// A label or its shadow, made once per font, size and DPI - see
        /// <see cref="_cachedFor"/>. Safe to hand out again: a FormattedText
        /// that isn't changed can be drawn any number of times.
        /// </summary>
        private FormattedText Label(string text, Typeface typeface, double size, Brush brush, double pixelsPerDip)
        {
            if (!_labels.TryGetValue((text, brush), out var label))
                _labels[(text, brush)] = label = Text(text, typeface, size, brush, pixelsPerDip);
            return label;
        }

        /// <summary>
        /// The width of a part's "widest" text ("000.0", "100%") - only ever
        /// measured, never drawn, so only the number is kept.
        /// </summary>
        private double Widest(string text, Typeface typeface, double size, double pixelsPerDip, bool smallDecimals)
        {
            if (!_widest.TryGetValue((text, size, smallDecimals), out double width))
                _widest[(text, size, smallDecimals)] = width =
                    Value(text, typeface, size, ShadowBrush, pixelsPerDip, smallDecimals).Width;
            return width;
        }

        /// <summary>
        /// A value whose decimals ("120.4" -> ".4") are drawn at two-thirds
        /// size and dimmed: the decimal was asked for so small changes show,
        /// but at full size it made the figure as loud as it was long. The
        /// shadow copy is built the same way so it stays under its digits.
        /// The dimmed brush comes from <see cref="Dimmed"/>, made once per brush.
        /// </summary>
        private static FormattedText Value(string text, Typeface typeface, double size, Brush brush,
                                           double pixelsPerDip, bool smallDecimals)
        {
            var formatted = Text(text, typeface, size, brush, pixelsPerDip);
            int dot = smallDecimals ? text.IndexOf('.') : -1;
            if (dot < 0)
                return formatted;

            var dim = Dimmed.GetValue(brush, original =>
            {
                var copy = original.CloneCurrentValue();
                copy.Opacity *= 0.6;
                copy.Freeze();
                return copy;
            });

            formatted.SetFontSize(size * 0.66, dot, text.Length - dot);
            formatted.SetForegroundBrush(dim, dot, text.Length - dot);
            return formatted;
        }

        /// <summary>Violet to blue to orange, left to right - the label colours in order.</summary>
        private static Brush FrozenGlow()
        {
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xE0, 0xB8, 0x8C, 0xFF), 0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xE0, 0x4F, 0xC3, 0xF7), 0.55));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xE0, 0xFF, 0xA5, 0x4D), 1));
            brush.Freeze();
            return brush;
        }

        private static Brush FrozenGradient(Color top, Color bottom)
        {
            var brush = new LinearGradientBrush(top, bottom, 90);
            brush.Freeze();
            return brush;
        }

        private static Pen FrozenPen(Brush brush)
        {
            var pen = new Pen(brush, 1);
            pen.Freeze();
            return pen;
        }
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
