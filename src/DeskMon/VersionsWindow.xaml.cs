using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeskMon.Sensors;
using DeskMon.Ui;

namespace DeskMon;

/// <summary>
/// What has changed, version by version, from <see cref="Changelog"/>.
///
/// Static content, so it is built once when the window is first opened and
/// never touched again - no timer, nothing to refresh. Like the other secondary
/// windows it hides rather than closes, so reopening it is instant and keeps
/// your scroll position.
/// </summary>
public partial class VersionsWindow : PanelWindow
{
    private readonly AppSettings _settings;
    private readonly UiTheme _theme;

    private bool _allowClose;

    public VersionsWindow(AppSettings settings, UiTheme theme)
    {
        _settings = settings;
        _theme = theme;

        InitializeComponent();
        new Banner(Panel, height: 210).Show(Notes.GameArt.Motif.Timeline);
        ApplyTheme();
        // Hidden, only noted, and redrawn on the next showing: the theme changes
        // on every step of a colour being dragged in the settings window, and
        // rebuilding the whole history each time made that drag lag - for a
        // window nobody could see.
        _theme.Changed += () =>
        {
            if (IsVisible)
                Retheme();
            else
                _themeStale = true;
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _themeStale)
                Retheme();
            if (IsVisible)
                ApplyDeveloperBadge();
        };
        RestorePlacement(_settings.VersionsLeft, _settings.VersionsTop,
                         _settings.VersionsWidth, _settings.VersionsHeight);

        Topmost = _settings.NotesAlwaysOnTop;
        DimDuringGames(_settings, () => _settings.VersionsOpacity);
        BuildHistory();
        _ = ShowRequirementsAsync();
        RefreshUpdate();

        Closing += OnClosing;
        LocationChanged += (_, _) => QueuePlacementSave();
        SizeChanged += (_, _) => QueuePlacementSave();
    }

    /// <summary>The theme changed while the window was hidden - see the constructor.</summary>
    private bool _themeStale;

    private void Retheme()
    {
        _themeStale = false;
        ApplyTheme();
        BuildHistory();   // its version names are in the accent
        ShowCards();      // the cards keep the colours they were made with
    }

    // --- History ----------------------------------------------------------

    /// <summary>
    /// The changelog as one heading per day, each folding its releases away.
    ///
    /// It used to be every release in full, one after another: fifty-odd
    /// versions and nearly two hundred lines, with the same date printed
    /// twenty times over on a busy day. Grouped, the date is said once; folded,
    /// the window opens on what changed most recently - which is what it is
    /// opened for - with the rest one click away. A folded day's cards are made
    /// when it is first opened: the history runs to hundreds of lines, nearly
    /// all of them never looked at.
    /// </summary>
    private void BuildHistory()
    {
        History.Children.Clear();
        var current = Changelog.Releases.FirstOrDefault();

        // GroupBy keeps the order things first appear in, so the days stay
        // newest first, as the changelog lists them.
        bool first = true;
        foreach (var day in Changelog.Releases.GroupBy(r => r.Date))
        {
            var releases = day.ToList();

            var body = new StackPanel
            {
                Margin = new Thickness(0, 2, 0, 8),
                Visibility = first ? Visibility.Visible : Visibility.Collapsed,
            };

            void Fill()
            {
                if (body.Children.Count > 0)
                    return;
                foreach (var release in releases)
                    body.Children.Add(ReleaseBlock(release, ReferenceEquals(release, current)));
            }

            if (first)
                Fill();

            // No rule between days any more: with the releases off their
            // shaded cards, the day headings alone mark where a day starts,
            // and a line under every one was one more stroke in a busy list.
            History.Children.Add(DayHeading(day.Key, releases, body, Fill));
            History.Children.Add(body);
            first = false;
        }
    }

    /// <summary>
    /// "▾ Today · Sunday 19 October", with the versions it holds on the right
    /// - the range, so a folded day still says what is in it. Clicks fold and
    /// unfold the day below, <paramref name="fill"/> making its cards first.
    /// </summary>
    private UIElement DayHeading(string date, IReadOnlyList<Changelog.Release> releases, UIElement body, Action fill)
    {
        var heading = new Grid
        {
            Background = Brushes.Transparent,   // the whole strip clicks, not just the letters
            Cursor = Cursors.Hand,
            Margin = new Thickness(4, 4, 4, 4),
            ToolTip = "This day's changes\nClick to show or hide them.",
        };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var arrow = new TextBlock
        {
            Text = Arrow(body),
            Foreground = _theme.Label,
            Width = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var title = new TextBlock
        {
            Text = DayTitle(date),
            Foreground = _theme.Section,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(title, 1);

        string range = releases.Count == 1
            ? releases[0].Version
            : $"{releases[^1].Version} – {releases[0].Version}";
        var count = new TextBlock
        {
            Text = releases.Count == 1 ? range : $"{range}  ·  {releases.Count} versions",
            Foreground = _theme.Header,
            FontSize = SmallFontSize,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        Grid.SetColumn(count, 2);

        heading.Children.Add(arrow);
        heading.Children.Add(title);
        heading.Children.Add(count);

        // In a strip of its own so the hover can reach past the text on every
        // side - the heading's margin is the room it lights up in.
        var strip = new Grid { Background = Brushes.Transparent };
        strip.Children.Add(HoverStrip(strip));
        strip.Children.Add(heading);

        strip.MouseLeftButtonUp += (_, _) =>
        {
            fill();
            body.Visibility = body.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            arrow.Text = Arrow(body);
        };

        return strip;
    }

    /// <summary>
    /// The widget's row hover (MainWindow's RowHover), for a day heading: the
    /// same faint strip, faded in quickly and out a little slower, so it is
    /// plain which day a click folds. Also on a change with details, where
    /// it shows the line has a tooltip. Behind the text; its colour by
    /// reference, so it follows the theme.
    /// </summary>
    private static Border HoverStrip(FrameworkElement owner)
    {
        var hover = new Border { CornerRadius = new CornerRadius(4), Opacity = 0, IsHitTestVisible = false };
        hover.SetResourceReference(Border.BackgroundProperty, "Theme.Ov.14");

        owner.MouseEnter += (_, _) => hover.BeginAnimation(UIElement.OpacityProperty,
            new System.Windows.Media.Animation.DoubleAnimation(1, TimeSpan.FromSeconds(0.12)));
        owner.MouseLeave += (_, _) => hover.BeginAnimation(UIElement.OpacityProperty,
            new System.Windows.Media.Animation.DoubleAnimation(0, TimeSpan.FromSeconds(0.2)));
        return hover;
    }

    /// <summary>Down while open, right while folded - the same arrows the widget's section headings use.</summary>
    private static string Arrow(UIElement body) => body.Visibility == Visibility.Visible ? "▾" : "▸";

    /// <summary>
    /// "Today · Sunday 19 October", "Yesterday · …", else the day alone - the
    /// year only once it isn't this one. The changelog's own yyyy-MM-dd is
    /// for sorting, not for reading.
    /// </summary>
    private static string DayTitle(string date)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return date;

        string text = day.ToString(day.Year == DateTime.Today.Year ? "dddd d MMMM" : "dddd d MMMM yyyy",
                                   CultureInfo.InvariantCulture);

        return (DateTime.Today - day.Date).Days switch
        {
            0 => "Today  ·  " + text,
            1 => "Yesterday  ·  " + text,
            _ => text,
        };
    }

    /// <summary>One change as shown: its area, what changed, and any detail after it.</summary>
    /// <param name="Area">The heading it goes under; empty for a line that names none.</param>
    /// <param name="Detail">What followed " - " in the line, or null.</param>
    private sealed record Change(string Area, string Headline, string? Detail);

    /// <summary>The heading fixes go under, and last: what is new reads first.</summary>
    private const string FixesArea = "Fixes";

    /// <summary>
    /// Areas the changelog has spelled more than one way, as one heading, or
    /// the same part of the program would come up twice in a release.
    /// </summary>
    private static readonly Dictionary<string, string> AreaNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Fix"] = FixesArea,
        ["Fixed"] = FixesArea,
        ["Hardware window"] = "Hardware",
        ["Settings window"] = "Settings",
        ["Pictures window"] = "Pictures",
        ["Session history"] = "Sessions",
        ["Session history window"] = "Sessions",
        ["FPS overlay"] = "FPS",
        ["New setting"] = "New settings",
        ["Every window"] = "All windows",
        ["Windows"] = "All windows",
    };

    /// <summary>
    /// A line split into its parts. A leading "Sessions:" or "Fixed:" is the
    /// area - only a short phrase counts, or the first half of an ordinary
    /// sentence with a colon in it would be taken for one. A " - " parts what
    /// changed from how: the lines run long, and with the second half set
    /// back the first can be read down the list. Only when both halves are
    /// worth a line: "a - b" in the middle of a short phrase stays whole.
    /// </summary>
    private static Change ParseChange(string line)
    {
        const int LongestArea = 22, ShortestPart = 12;

        string area = string.Empty;
        string text = line;
        int colon = line.IndexOf(": ", StringComparison.Ordinal);
        if (colon is > 0 and <= LongestArea && char.IsUpper(line[0]))
        {
            area = line[..colon];
            area = AreaNames.GetValueOrDefault(area, area);
            text = Capitalised(line[(colon + 2)..]);
        }

        int dash = text.IndexOf(" - ", StringComparison.Ordinal);
        return dash >= ShortestPart && text.Length - dash - 3 >= ShortestPart
            ? new Change(area, text[..dash], Capitalised(text[(dash + 3)..]))
            : new Change(area, text, null);
    }

    /// <summary>
    /// One release: its number at the top, then its changes under a heading
    /// per area, in the order the changelog first names each, fixes last. It
    /// used to be one list in the order the lines were written, with the
    /// number in a column of its own beside it: a release of twenty-odd
    /// changes had to be read through to find what touched one window, and
    /// the column took width the text needed. The running version says so.
    ///
    /// On a shaded card, so where one release ends and the next begins reads
    /// at a glance. The areas inside it are marked by their headings - see
    /// AreaHeading - not by more boxes.
    /// </summary>
    private UIElement ReleaseBlock(Changelog.Release release, bool isCurrent)
    {
        var content = new StackPanel();
        content.Children.Add(ReleaseHeading(release, isCurrent));

        // Stable, so fixes move to the end and the rest keep their order.
        var groups = release.Changes.Select(ParseChange)
                                    .GroupBy(change => change.Area)
                                    .OrderBy(group => group.Key == FixesArea ? 1 : 0)
                                    .ToList();

        bool firstArea = true;
        foreach (var group in groups)
        {
            // Lines naming no area need a heading only among groups that have one.
            if (group.Key.Length > 0 || groups.Count > 1)
                content.Children.Add(AreaHeading(group.Key.Length > 0 ? group.Key : "General", firstArea));
            foreach (var change in group)
                content.Children.Add(ChangeLine(change));
            firstArea = false;
        }

        return new Border
        {
            Background = _theme.Shade(0x0A),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 9, 12, 10),
            Margin = new Thickness(4, 3, 4, 6),
            Child = content,
        };
    }

    /// <summary>
    /// The number large in the accent while it is the one running, with
    /// "running" beside it. The count of changes that sat at the far end is
    /// gone: the lines are right below it, and a figure nobody acts on was
    /// just more to read past.
    /// </summary>
    private UIElement ReleaseHeading(Changelog.Release release, bool isCurrent)
    {
        var heading = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        heading.Children.Add(new TextBlock
        {
            Text = release.Version,
            Foreground = isCurrent ? _theme.Accent : _theme.Section,
            FontWeight = FontWeights.SemiBold,
            FontSize = UiTheme.PanelFontSize + 3,
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (isCurrent)
        {
            var running = new Border
            {
                BorderBrush = _theme.Normal,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 0, 6, 1),
                Margin = new Thickness(9, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock { Text = "running", Foreground = _theme.Normal, FontSize = SmallFontSize },
            };
            Grid.SetColumn(running, 1);
            heading.Children.Add(running);
        }

        return heading;
    }

    /// <summary>
    /// An area's heading, drawn like the widget's own section headings: a
    /// short bar in the accent gradient, the name in capitals, and a fading
    /// accent line running out to the right. Plain small capitals alone read
    /// as just another line of text, so a release's areas ran together;
    /// the bar and the line mark where each one starts. More room above all
    /// but the first, which already sits under the version number.
    /// </summary>
    private UIElement AreaHeading(string area, bool first)
    {
        var row = new Grid { Margin = new Thickness(0, first ? 8 : 16, 0, 5) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        double size = SmallFontSize + 1;
        row.Children.Add(new Border
        {
            Width = 3,
            Height = Math.Round(size * 1.2),
            CornerRadius = new CornerRadius(1.5),
            Background = _theme.SectionAccent,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });

        var name = new TextBlock
        {
            Text = area.ToUpperInvariant(),
            Foreground = _theme.Section,
            FontWeight = FontWeights.SemiBold,
            FontSize = size,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(name, 1);
        row.Children.Add(name);

        var rule = new Border
        {
            Height = 1,
            Background = _theme.SectionRule,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(rule, 2);
        row.Children.Add(rule);

        return row;
    }

    /// <summary>
    /// One change: what changed, in the text colour at full size. A dim
    /// bullet with the text hanging off it: without one, a change that wraps
    /// onto a second line can't be told from the start of the next. A line
    /// height of its own, as the window's default sets long lines too tightly
    /// to follow from one to the next.
    ///
    /// The detail after " - " is the line's tooltip, not a dimmer line under
    /// it: shown always, it doubled the height of every release and turned
    /// the list into a wall of text, when the first half is what is scanned
    /// for. A line that has one lights up under the mouse, so it shows there
    /// is more to read there.
    /// </summary>
    private UIElement ChangeLine(Change change)
    {
        var item = new Grid { Margin = new Thickness(4, 1, 4, 2) };
        item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        double size = UiTheme.PanelFontSize;
        item.Children.Add(new TextBlock
        {
            Text = "•",
            Foreground = _theme.Header,
            FontSize = size,
            Margin = new Thickness(0, 0, 8, 0),
        });

        var text = new StackPanel();
        Grid.SetColumn(text, 1);
        item.Children.Add(text);

        text.Children.Add(new TextBlock
        {
            Text = change.Headline,
            Foreground = _theme.NotesText,
            FontSize = size,
            LineHeight = Math.Round(size * 1.35),
            TextWrapping = TextWrapping.Wrap,
        });

        // Set in 10 on the left, under the area's name rather than its bar,
        // so each area's lines hang off their heading. The item's own 4
        // margin is the room the hover reaches past the text, which is why
        // the right side is pulled out by 4.
        var strip = new Grid { Background = Brushes.Transparent, Margin = new Thickness(6, 0, -4, 1) };
        if (change.Detail is { } detail)
        {
            strip.Children.Add(HoverStrip(strip));
            strip.ToolTip = $"{change.Headline}\n{detail}";
        }
        strip.Children.Add(item);
        return strip;
    }

    /// <summary>"the chart can show…" after its area label reads as the start of a sentence.</summary>
    private static string Capitalised(string text)
        => text.Length > 0 && char.IsLower(text[0]) ? char.ToUpperInvariant(text[0]) + text[1..] : text;

    // --- Requirements -----------------------------------------------------

    /// <summary>What Prerequisites found missing; null while it is still looking.</summary>
    private IReadOnlyList<Prerequisites.Missing>? _missing;

    /// <summary>
    /// What DeskMon needs, each with whether this machine has it - the
    /// question that comes up when setting it up somewhere new, and this is
    /// the window that is about the program rather than the hardware. What is
    /// missing gets a line of its own under the cards, saying how to install
    /// it, since that one does need reading.
    ///
    /// The cards go up at once with "…" and are filled in after: the
    /// PresentMon search walks folders, which has no business on the UI thread.
    /// </summary>
    /// <summary>
    /// <see cref="ShowRequirementsCoreAsync"/> with nothing let out: the
    /// constructor starts it and moves on, so an error in it went nowhere
    /// until a garbage collection reported it as an "unobserved task".
    /// </summary>
    private async Task ShowRequirementsAsync()
    {
        try
        {
            await ShowRequirementsCoreAsync();
        }
        catch (Exception ex)
        {
            App.Log("checking what DeskMon needs", ex);
        }
    }

    private async Task ShowRequirementsCoreAsync()
    {
        _missing = null;
        ShowCards();

        var missing = await Task.Run(() => Prerequisites.Check(_settings));
        _missing = missing;
        ShowCards();

        Requirements.Children.Clear();
        foreach (var item in missing)
        {
            if (item.Name == "PresentMon" && !_settings.MeasureFps)
                continue;

            Requirements.Children.Add(new TextBlock
            {
                Text = $"{item.Name} missing - {item.Install}",
                Foreground = _theme.Warn,
                FontSize = SmallFontSize,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
            });
        }

        // For a "no thanks" at the first start that was thought better of, or
        // a tool that went missing since. The offer itself stays the one place
        // that says what will be installed.
        if (Requirements.Children.Count > 0)
        {
            var install = new Button
            {
                Style = (Style)FindResource("AccentButton"),
                Content = "INSTALL",
                HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 3, 12, 3),
                Margin = new Thickness(0, 0, 0, 8),
            };
            install.Click += (_, _) => InstallRequested?.Invoke(missing);
            Requirements.Children.Add(install);
        }
    }

    /// <summary>INSTALL was pressed, with what is missing.</summary>
    public event Action<IReadOnlyList<Prerequisites.Missing>>? InstallRequested;

    /// <summary>
    /// The cards along the top - RUNNING, UPDATE, then one per thing DeskMon
    /// needs - drawn like the session history's (see StatCard). They were two
    /// lines of small text, "Needs .NET 10 ✓ PawnIO ✓ …" and "Update …", which
    /// read as fine print. Built again whole when either half changes: five
    /// cards, nothing worth keeping between.
    /// </summary>
    private void ShowCards()
    {
        Stats.Children.Clear();

        Stats.Children.Add(StatCard.Make(_theme, "RUNNING", AppUpdate.Running.ToString(),
                                         "Running\nThe DeskMon version open now."));
        Stats.Children.Add(UpdateCard());

        // The runtime is always there: this window could not be on screen without it.
        Stats.Children.Add(RequirementCard(".NET 10", Status.Installed,
                                           ".NET 10 Desktop Runtime\nNeeded to run DeskMon at all."));
        Stats.Children.Add(RequirementCard("PAWNIO", StatusOf("PawnIO"),
                                           "PawnIO\nNeeded for the CPU temperature."));

        // Prerequisites does not look for PresentMon when FPS is switched off,
        // so "not in the missing list" would read as installed when it is
        // really unknown - say why instead.
        Stats.Children.Add(RequirementCard("PRESENTMON", _settings.MeasureFps ? StatusOf("PresentMon") : Status.Off,
                                           "PresentMon\nNeeded for FPS and latency."));
    }

    private enum Status { Checking, Installed, Missing, Off }

    private Status StatusOf(string name)
        => _missing is null ? Status.Checking
         : _missing.Any(m => m.Name == name) ? Status.Missing
         : Status.Installed;

    private Border RequirementCard(string name, Status status, string purpose)
    {
        var (text, brush) = status switch
        {
            Status.Installed => ("✓ installed", _theme.Normal),
            Status.Missing => ("✗ missing", _theme.Warn),
            Status.Off => ("FPS off", _theme.Unavailable),
            _ => ("…", _theme.Unavailable),
        };
        return StatCard.Make(_theme, name, text, purpose, valueBrush: brush);
    }

    private double SmallFontSize => Math.Max(8, UiTheme.PanelFontSize - 3);

    // --- Updates ------------------------------------------------------------

    /// <summary>
    /// The cards again with the update check's latest word. Called whenever a
    /// check finishes - MainWindow calls this - and on every open, since the
    /// check may have been switched on since.
    /// </summary>
    public void RefreshUpdate() => ShowCards();

    /// <summary>
    /// UPDATE: "1.56.0 is out ↗" in the normal colour when the daily check
    /// found one - the card a link to its release page - "up to date ✓" when
    /// it didn't, or that it is off, with how to switch it on in the tooltip.
    /// </summary>
    private Border UpdateCard()
    {
        if (!_settings.CheckForUpdates || string.IsNullOrWhiteSpace(_settings.UpdateRepository))
            return StatCard.Make(_theme, "UPDATE", "not checked",
                                 "Update check off\nSet the release page under Alerts and updates in Settings.",
                                 valueBrush: _theme.Unavailable);

        if (AppUpdate.Newer is { } release)
        {
            var card = StatCard.Make(_theme, "UPDATE", $"{release.Version} is out ↗",
                                     $"{release.Name}\nOpens the release page - you have {AppUpdate.Running}.",
                                     valueBrush: _theme.Normal);
            card.Cursor = Cursors.Hand;
            card.MouseLeftButtonUp += (_, _) =>
            {
                try { WebLink.Open(release.Url); }
                catch { /* no browser */ }
            };
            return card;
        }

        if (AppUpdate.Problem is { } problem)
            return StatCard.Make(_theme, "UPDATE", "couldn't check", $"Couldn't check for updates\n{problem}", valueBrush: _theme.Warn);

        // A name line over each, as every other card has, not a lone sentence.
        return AppUpdate.CheckedAt is { } at
            ? StatCard.Make(_theme, "UPDATE", "up to date ✓", $"Up to date\nChecked at {at:HH:mm} - once a day.", valueBrush: _theme.Normal)
            : StatCard.Make(_theme, "UPDATE", "not yet", "Not checked yet\nChecked once a day, first a minute after start.", valueBrush: _theme.Label);
    }

    // --- Chrome -----------------------------------------------------------

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => HandleHeaderMouseDown(e);

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Hidden rather than closed, so it can be shown again later.</summary>
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        SavePlacementNow();

        if (_allowClose)
            return;

        e.Cancel = true;
        HideSmoothly();   // banner put out on screen first - see PanelWindow
    }

    public void AllowClose() => _allowClose = true;

    public void ShowAndFocus()
    {
        // The settings may have changed since it was last open - the check
        // switched on, or a release page set.
        RefreshUpdate();

        if (!IsOpen)
            Show();

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Topmost = _settings.NotesAlwaysOnTop;
        Activate();
    }

    /// <summary>Where PanelWindow's delayed placement save lands - see PanelWindow.SavePlacementNow.</summary>
    protected override void StorePlacement(double left, double top, double width, double height)
    {
        _settings.VersionsLeft = left;
        _settings.VersionsTop = top;
        _settings.VersionsWidth = width;
        _settings.VersionsHeight = height;
        _settings.Save();
    }

    /// <summary>
    /// The developer badge shown while DeveloperRebuild is on. Checked again
    /// on every showing too, since the setting is changed by hand in
    /// settings.json and the window lives for the whole run.
    /// </summary>
    private void ApplyDeveloperBadge()
        => DevBadge.Visibility = _settings.DeveloperRebuild ? Visibility.Visible : Visibility.Collapsed;

    private void ApplyTheme()
    {
        Panel.Background = _theme.NotesBackground;
        Panel.BorderBrush = _theme.Border;
        _theme.Dress(Panel);
        HeaderRule.Background = _theme.Separator;

        TitleText.Foreground = _theme.Section;
        TitleText.FontSize = Math.Max(9, UiTheme.PanelFontSize - 1);
        RequirementsRule.Background = _theme.Separator;

        // In the warning colour, faint: not an error, but a build that runs
        // the source tree as administrator should never pass for a normal one.
        DevBadge.BorderBrush = _theme.Warn;
        DevBadge.Background = _theme.Warn is SolidColorBrush warn
            ? new SolidColorBrush(Color.FromArgb(0x22, warn.Color.R, warn.Color.G, warn.Color.B))
            : Brushes.Transparent;
        DevBadgeText.Foreground = _theme.Warn;
        DevBadgeText.FontSize = Math.Max(8, UiTheme.PanelFontSize - 2);
        ApplyDeveloperBadge();

        Foreground = _theme.Label;
        FontSize = Math.Max(9, UiTheme.PanelFontSize - 1);
        FontFamily = _theme.PanelFont;
    }
}
