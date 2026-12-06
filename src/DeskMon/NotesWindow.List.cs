using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DeskMon.Notes;
using DeskMon.Ui;

namespace DeskMon;

// The notes list - split out of NotesWindow.xaml.cs by area.
public partial class NotesWindow
{
    // --- The notes list -------------------------------------------------

    /// <summary>The game being played, for the list's PLAYING NOW - see SwitchTo. Null between games.</summary>
    private string? _playing;

    /// <summary>
    /// When each note was last played or edited, and the line its row shows
    /// for it, by file name. Read on a worker - see LoadActivityLater - and
    /// kept, so a rebuilt list has its lines at once instead of blinking empty.
    /// </summary>
    private readonly Dictionary<string, (DateTime When, string Line, TimeSpan Played)> _activity = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Only the newest read is used: an older one finishing late would put back stale lines.</summary>
    private int _activityTicket;

    /// <summary>The notes the list was last built from, for a late answer to rebuild it with.</summary>
    private List<string> _listed = new();

    /// <summary>
    /// Below this width the list folds away behind a button: at the old
    /// window's width the list and a page beside it would both be too
    /// narrow to use.
    /// </summary>
    private const double ListFoldWidth = 560;

    /// <summary>The list laid over the page on a narrow window, from the button by the title.</summary>
    private bool _listOverlay;

    /// <summary>The window is under <see cref="ListFoldWidth"/>, and the list is folded away - see FitList.</summary>
    private bool _narrow;

    /// <summary>
    /// The list open, and folded down to its icons. The strip is the 24 px
    /// icon, the rows' 6 px margins and 8 px padding each side, the list's
    /// 1 px inset each side and the 1 px edge: 55 exactly. Not a pixel to
    /// spare on purpose - at 58 the centred icons had 3 px more room than
    /// they needed and sat 1.5 px further right than in the open list, so
    /// every icon, New note's most visibly, shifted on each fold. At 52 it
    /// came out short and cut the icons' right edge off.
    /// </summary>
    private const double ListWidth = 210;
    private const double IconRailWidth = 55;

    /// <summary>
    /// The list shows only its icons (the « button). Never laid over the page:
    /// opened from the narrow window's button it is wanted in full.
    /// </summary>
    private bool ListFolded => _settings.NotesListFolded && !_narrow;

    /// <summary>Whether the list on screen is folded - what FitList last laid out.</summary>
    private bool _shownFolded;

    /// <summary>
    /// The list shows every note there is, which is what makes this useful
    /// away from the game: you can read up on a puzzle months later.
    /// </summary>
    private void RefreshList()
    {
        // General is added by BuildList, pinned first, whether or not it has a
        // file: deleting it only clears it, and a cleared General has no file
        // until something is typed into it - which left it missing from the
        // list once you had switched away.
        var games = _store.ListGames().Where(g => !IsGeneral(g)).ToList();

        // The list is made from file names, which have the characters Windows
        // forbids replaced: "The Witcher 3: Wild Hunt" is listed as "The
        // Witcher 3- Wild Hunt". Compared by name alone, the running game
        // wasn't found and was added a second time - two entries for one
        // file. Its file's entry takes the real name instead. The game being
        // played is listed even before it has notes, like the one on screen.
        void Include(string? game)
        {
            if (game is null || IsGeneral(game))
                return;
            int listed = games.FindIndex(g => SameNote(g, game));
            if (listed >= 0)
                games[listed] = game;
            else
                games.Add(game);
        }
        Include(_currentGame);
        Include(_playing);

        _listed = games;
        BuildList();
        LoadActivityLater(games);
    }

    /// <summary>
    /// Lays the list out from <see cref="_listed"/> and what is known of when
    /// each was played: General, PLAYING NOW, then RECENT with the newest
    /// first, so the notes you are likely to want are at the top rather than
    /// somewhere in the alphabet.
    /// </summary>
    private void BuildList()
    {
        double small = Math.Max(9, UiTheme.PanelFontSize - 3);
        bool folded = ListFolded;
        NoteEntry Row(string name, string? detail, Brush? detailBrush = null) => new()
        {
            Name = name, Detail = detail, SmallFontSize = small, Folded = folded,
            NameBrush = _theme.NotesText, DetailBrush = detailBrush ?? _theme.Header,
        };
        NoteEntry Heading(string text) => new()
        {
            Name = text, IsHeading = true, SmallFontSize = small, NameBrush = _theme.Header,
        };
        // Folded to icons there is no room for PLAYING NOW or RECENT: the
        // headings go, and the order alone says which is which.
        void AddHeading(List<NoteEntry> list, string text)
        {
            if (!folded)
                list.Add(Heading(text));
        }
        string? LineFor(string game) => _activity.TryGetValue(NotesStore.SafeFileName(game), out var a) ? a.Line : null;
        DateTime WhenFor(string game) => _activity.TryGetValue(NotesStore.SafeFileName(game), out var a) ? a.When : DateTime.MinValue;

        string? playing = _playing is null ? null : _listed.FirstOrDefault(g => SameNote(g, _playing));
        // A line under General, which belongs to no game, to set it apart from
        // the games - folded too, where there are no headings to do it.
        var entries = new List<NoteEntry>
        {
            Row(NotesStore.GeneralNotes, "Notes for any game"),
            new() { IsHeading = true, IsDivider = true },
        };
        if (playing is not null)
        {
            AddHeading(entries, "PLAYING NOW");
            entries.Add(Row(playing, "● Playing now", _theme.Normal));
        }

        // The order and filter from the sort menu. The note on screen is never
        // hidden, or the list would lose its selection under you; nor is a
        // game whose dates aren't read yet (MinValue) - it would blink out and
        // back as the activity arrives.
        DateTime yearAgo = DateTime.Now.AddYears(-1);
        TimeSpan PlayedFor(string game) => _activity.TryGetValue(NotesStore.SafeFileName(game), out var a) ? a.Played : TimeSpan.Zero;
        var others = _listed.Where(g => playing is null || !SameNote(g, playing))
                            .Where(g => !_settings.NotesHideOld || SameNote(g, _currentGame)
                                        || WhenFor(g) == DateTime.MinValue || WhenFor(g) >= yearAgo);
        var rest = (_settings.NotesSort switch
                    {
                        "name" => others.OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase),
                        "played" => others.OrderByDescending(PlayedFor).ThenByDescending(WhenFor),
                        _ => others.OrderByDescending(WhenFor),
                    })
                   .ThenBy(g => g, StringComparer.CurrentCultureIgnoreCase)
                   .ToList();
        if (rest.Count > 0)
        {
            // The heading says the order, so a list in A-Z isn't still called RECENT.
            AddHeading(entries, _settings.NotesSort switch { "name" => "A–Z", "played" => "MOST PLAYED", _ => "RECENT" });
            // Sorted by hours, the line under the name says the hours: the
            // order would otherwise look random next to dates.
            entries.AddRange(rest.Select(g => _settings.NotesSort == "played" && PlayedFor(g) > TimeSpan.Zero
                ? Row(g, SessionRecord.Describe(PlayedFor(g)) + " played")
                : Row(g, LineFor(g))));
        }

        // Guarded like a load: setting the selection here is the list
        // following the notes on screen, not someone picking a note.
        bool wasLoading = _loading;
        _loading = true;
        try
        {
            NoteList.ItemsSource = entries;
            NoteList.SelectedItem = entries.FirstOrDefault(n => !n.IsHeading && SameNote(n.Name, _currentGame));
        }
        finally
        {
            _loading = wasLoading;
        }

        ShowNoteDetail();
    }

    /// <summary>
    /// The grey line under the title: playing now, or when the note was last
    /// played or edited. Nothing for General, which belongs to no game.
    /// </summary>
    private void ShowNoteDetail()
    {
        bool playing = _playing is not null && SameNote(_currentGame, _playing);
        string? line = IsGeneral(_currentGame) ? null
                     : playing ? "● Playing now"
                     : _activity.TryGetValue(NotesStore.SafeFileName(_currentGame), out var a) ? "Last " + a.Line : null;

        NoteDetail.Text = line ?? "";
        // The note's own text colour, not the dim header grey: over the accent
        // wash and a dark theme the grey all but vanished.
        NoteDetail.Foreground = playing ? _theme.Normal : _theme.NotesText;
        NoteDetail.Visibility = line is null ? Visibility.Collapsed : Visibility.Visible;
        FitTitle();   // the detail takes from the name's room, or gives way to its icon
    }

    /// <summary>
    /// Reads when every listed note was last played and edited, on a worker:
    /// it opens every session log, the very read that froze the sessions
    /// window on the UI thread (bugtest M5). The list is up already, by name;
    /// this only adds the lines and the order.
    /// </summary>
    private async void LoadActivityLater(IReadOnlyList<string> games)
    {
        int ticket = ++_activityTicket;
        Dictionary<string, (DateTime When, string Line, TimeSpan Played)> found;
        try
        {
            found = await Task.Run(() => ReadActivity(games));
        }
        catch
        {
            return;   // only ever a footnote under a name - never worth an error
        }

        if (ticket != _activityTicket)
            return;

        // Rebuilt only when something changed: a new ItemsSource scrolls the
        // list back to the top, which would be a jolt for nothing.
        bool changed = found.Count != _activity.Count
                    || found.Any(kv => !_activity.TryGetValue(kv.Key, out var old) || old != kv.Value);
        if (!changed)
            return;

        _activity.Clear();
        foreach (var (key, value) in found)
            _activity[key] = value;
        BuildList();
    }

    /// <summary>Off the UI thread: file reads only, no WPF.</summary>
    private Dictionary<string, (DateTime When, string Line, TimeSpan Played)> ReadActivity(IReadOnlyList<string> games)
    {
        var found = new Dictionary<string, (DateTime When, string Line, TimeSpan Played)>(StringComparer.OrdinalIgnoreCase);
        // The hours played need every session of every game parsed, not just
        // the last line, so only while the list is sorted by them: picking
        // that order re-reads the list (see SetListSort).
        bool byPlayed = _settings.NotesSort == "played";
        foreach (string game in games)
        {
            var last = _sessions.LastSession(game);
            DateTime? edited = _store.LastSaved(game);
            if (last is null && edited is null)
                continue;

            // Whichever was later counts as "recent": notes read up on away
            // from the game belong near the top as much as the game last played.
            DateTime when = last is null ? edited!.Value
                          : edited is DateTime e && e > last.End ? e
                          : last.End;
            // The session says more than the edit - how long it ran - so it
            // wins the line even when the notes were edited after it.
            string line = last is not null
                ? $"{last.Start.ToString("d MMM", CultureInfo.InvariantCulture)} · {SessionRecord.Describe(last.Length)}"
                : $"edited {edited!.Value.ToString("d MMM", CultureInfo.InvariantCulture)}";
            TimeSpan played = byPlayed && last is not null
                ? _sessions.Sessions(game).Aggregate(TimeSpan.Zero, (sum, s) => sum + s.Length)
                : TimeSpan.Zero;
            found[NotesStore.SafeFileName(game)] = (when, line, played);
        }
        return found;
    }

    /// <summary>One note's file, however its name is spelled - see RefreshList.</summary>
    private static bool SameNote(string a, string b)
        => string.Equals(NotesStore.SafeFileName(a), NotesStore.SafeFileName(b), StringComparison.OrdinalIgnoreCase);

    private void NoteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || NoteList.SelectedItem is not NoteEntry { IsHeading: false } note)
            return;

        // Laid over the page, the list has done its job once a note is picked.
        HideListOverlay();

        // Refused, the list goes back to the notes still on screen.
        if (!string.Equals(note.Name, _currentGame, StringComparison.OrdinalIgnoreCase)
            && !LoadGame(note.Name, mayRefuse: true))
            Dispatcher.BeginInvoke(new Action(BuildList));
    }

    /// <summary>
    /// Docks the list beside the page, or on a narrow window folds it away
    /// behind the button by the title - and lays it over the page while that
    /// button is on. The page then takes the list's column too.
    /// </summary>
    private void FitList()
    {
        bool narrow = ActualWidth > 0 && ActualWidth < ListFoldWidth;
        if (!narrow)
            _listOverlay = false;

        Grid.SetColumn(NotePane, narrow ? 0 : 1);
        Grid.SetColumnSpan(NotePane, narrow ? 2 : 1);
        Sidebar.Visibility = !narrow || _listOverlay ? Visibility.Visible : Visibility.Collapsed;
        ListButton.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        ListButton.IsChecked = _listOverlay;

        // Over the page it needs a solid ground, or the notes would show
        // through it; beside the page, the faint shade the cards have.
        Sidebar.Background = narrow ? new SolidColorBrush(_theme.WindowColor) : _theme.Shade(0x08);

        // Against what is on screen, not ListFolded before: the « button
        // changes the setting first and then calls this, so the setting read
        // here was already the new one, no change was ever seen - and nothing
        // animated or rebuilt.
        bool wasFolded = _shownFolded;
        bool wasNarrow = _narrow;
        _narrow = narrow;
        bool folded = ListFolded;
        _shownFolded = folded;

        // Folded, everything with words gives way: the heading, the search
        // box (to its magnifier) and NEW NOTE's label. The fold button stays,
        // centred in the strip, and has nothing to do on a narrow window,
        // whose list is either away or wanted in full.
        //
        // Animated only for the « button itself: a window opening, or one
        // dragged across the narrow line, just takes its layout.
        double width = folded ? IconRailWidth : ListWidth;
        if (folded != wasFolded && narrow == wasNarrow && IsVisible)
        {
            AnimateFold(width, folded);
        }
        else
        {
            Sidebar.BeginAnimation(WidthProperty, null);
            Sidebar.Width = width;
            FoldTurn.BeginAnimation(RotateTransform.AngleProperty, null);
            FoldTurn.Angle = folded ? 180 : 0;
        }
        ListHeading.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
        SearchRow.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
        SearchRailButton.Visibility = folded ? Visibility.Visible : Visibility.Collapsed;
        // Folded like the rows above it: the tile alone, in the middle of the
        // strip, without the gap it keeps from the name - see NoteEntry.
        //
        // The label hidden at no width rather than collapsed: collapsed, the
        // button lost its two lines of height, and as the foot of the list
        // shrank the tile jumped down a few pixels on every fold and back up
        // on every open. Hidden keeps its height, so only the width changes.
        NewNoteLabel.Visibility = folded ? Visibility.Hidden : Visibility.Visible;
        NewNoteLabel.MaxWidth = folded ? 0 : double.PositiveInfinity;
        NewNoteButton.HorizontalContentAlignment = folded ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        NewNoteTile.Margin = folded ? new Thickness(0) : new Thickness(0, 0, 9, 0);
        // The 18 px scrollbar would take most of the strip's room from the
        // icons; hidden, the wheel still scrolls a long list.
        ScrollViewer.SetVerticalScrollBarVisibility(NoteList, folded ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto);

        FoldListButton.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        // Three columns since the sort button came in beside it; folded, the
        // strip has no room for both in a row, so each takes the whole width
        // to centre in, the sort button on a row under the fold one - kept
        // rather than hidden, so the order can be changed without opening
        // the list out first.
        Grid.SetRow(SortListButton, folded ? 1 : 0);
        Grid.SetColumn(SortListButton, folded ? 0 : 1);
        Grid.SetColumnSpan(SortListButton, folded ? 3 : 1);
        SortListButton.HorizontalAlignment = folded ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        SortListButton.Margin = folded ? new Thickness(0, 2, 0, 0) : new Thickness(0);
        Grid.SetColumn(FoldListButton, folded ? 0 : 2);
        Grid.SetColumnSpan(FoldListButton, folded ? 3 : 1);
        FoldListButton.HorizontalAlignment = folded ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        ListTop.Margin = folded ? new Thickness(0, 6, 0, 4) : new Thickness(0, 6, 6, 4);
        // In the narrow strip the line keeps closer to the edges, or it would be a dash.
        ListRule.Margin = folded ? new Thickness(8, 0, 8, 8) : new Thickness(10, 0, 10, 8);
        FoldListButton.ToolTip = folded ? "Show the names\nOpen the list out again." : "Only the icons\nFold the list down to its icons, for more room on the page.";

        // The rows carry whether they show their names - see NoteEntry.
        if (folded != wasFolded && NoteList.ItemsSource is not null)
            BuildList();
    }

    /// <summary>
    /// The fold, as one smooth movement: the list slides to its new width
    /// with an ease at both ends, its rows fade up as the names come or go -
    /// so the swap to icons, which happens all at once, reads as part of
    /// the slide - and the « turns round to » on the way. A quarter of a
    /// second: long enough to see where the list went, short enough not to
    /// wait on.
    /// </summary>
    private void AnimateFold(double to, bool folded)
    {
        var time = TimeSpan.FromMilliseconds(260);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

        // From the width it has on screen right now, so a click mid-slide
        // turns it round from there instead of jumping. FillBehavior.Stop
        // hands back to the local value, already the end width, once done.
        double from = Sidebar.ActualWidth > 0 ? Sidebar.ActualWidth : to;
        Sidebar.Width = to;
        Sidebar.BeginAnimation(WidthProperty,
            new DoubleAnimation(from, to, time) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });

        NoteList.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.15, 1, time) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });

        FoldTurn.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(folded ? 180 : 0, time) { EasingFunction = ease });
    }

    private void FoldList_Click(object sender, RoutedEventArgs e)
    {
        SetListFolded(!_settings.NotesListFolded);
    }

    /// <summary>
    /// The sort button's menu: the three orders with a tick on the one in
    /// use, and the switch that hides games not touched in a year. Built on
    /// each click, so the ticks always match the settings.
    /// </summary>
    private void SortList_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenu"),
            PlacementTarget = SortListButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        void Order(string header, string key)
        {
            var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = SortKey == key };
            item.Click += (_, _) => SetListSort(key, _settings.NotesHideOld);
            menu.Items.Add(item);
        }

        Order("Recent first", "recent");
        Order("Name, A–Z", "name");
        Order("Most played", "played");
        menu.Items.Add(new Separator());
        var hide = new MenuItem { Header = "Hide games not played in a year", IsCheckable = true, IsChecked = _settings.NotesHideOld };
        hide.Click += (_, _) => SetListSort(SortKey, !_settings.NotesHideOld);
        menu.Items.Add(hide);

        menu.IsOpen = true;
    }

    /// <summary>The order in use, with anything unknown read as recent - see AppSettings.NotesSort.</summary>
    private string SortKey => _settings.NotesSort is "name" or "played" ? _settings.NotesSort : "recent";

    /// <summary>
    /// Remembered, like the fold. Re-read rather than only re-laid out:
    /// the hours behind "Most played" are only read while that order is on.
    /// </summary>
    private void SetListSort(string sort, bool hideOld)
    {
        if (SortKey == sort && _settings.NotesHideOld == hideOld)
            return;
        _settings.NotesSort = sort;
        _settings.NotesHideOld = hideOld;
        _settings.Save();
        RefreshList();
    }

    /// <summary>Remembered, like the widget's folded sections: the room on the page is wanted every time, not once.</summary>
    private void SetListFolded(bool folded)
    {
        if (_settings.NotesListFolded == folded)
            return;
        _settings.NotesListFolded = folded;
        _settings.Save();
        FitList();
    }

    /// <summary>The magnifier on the folded list: open it out, into the box, as Ctrl+F does.</summary>
    private void SearchRail_Click(object sender, RoutedEventArgs e) => FocusSearch();

    /// <summary>
    /// Into the search box, ready to type over - opening the list first,
    /// laid over the page on a narrow window or out of its icons, since the
    /// box is in it.
    /// </summary>
    private void FocusSearch()
    {
        ShowListOverlay();
        // Laid over the page the list is shown in full anyway, so the folded
        // setting - for the wide window - is left as it was.
        if (!_narrow)
            SetListFolded(false);
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
    }

    private void ListButton_Click(object sender, RoutedEventArgs e)
    {
        _listOverlay = ListButton.IsChecked == true;
        FitList();
    }

    private void ShowListOverlay()
    {
        if (ListButton.Visibility != Visibility.Visible || _listOverlay)
            return;
        _listOverlay = true;
        FitList();
    }

    private void HideListOverlay()
    {
        if (!_listOverlay)
            return;
        _listOverlay = false;
        FitList();
    }

    private bool _tidying;

    /// <summary>
    /// Set while a theme change re-dresses tip boxes, dividers and code. That
    /// is an edit to the document, and taken as one it marked the note unsaved
    /// and rewrote it - moving it to the top of RECENT - on every colour step
    /// of a dragged accent. The file takes the new colours with the next real edit.
    /// </summary>
    private bool _dressing;

    /// <summary>Starts or restarts the pause before the count - see <see cref="_wordCount"/>.</summary>
    private void QueueWordCount()
    {
        _wordCount.Stop();
        _wordCount.Start();
    }

    /// <summary>
    /// "412 words · 2 min read" on the status line, hidden for an empty note.
    /// A word is a run without spaces that has a letter or digit in it, so the
    /// bullets, to-do boxes and dashes the notes are full of don't count.
    /// Reading time at 200 words a minute, the usual figure for screen text,
    /// and never under a minute - "0 min" reads like a fault.
    /// </summary>
    private void ShowWordCount()
    {
        string text = new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd).Text;
        int words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                        .Count(w => w.Any(char.IsLetterOrDigit));
        string count = $"{words.ToString("N0", CultureInfo.InvariantCulture)} {(words == 1 ? "word" : "words")}";
        string shown = words == 0 ? ""
            : $"{count}  ·  {Math.Max(1, (int)Math.Round(words / 200.0))} min read";
        // Against the kept full text, not the block's: on a narrow window the
        // block shows the short one, and would never match.
        if (shown == _wordsFull)
            return;

        // Both kept: FitStatus shows the short one when the line is narrow.
        _wordsFull = shown;
        _wordsShort = words == 0 ? "" : count;
        // The card, not just the text: an empty card would sit on the line.
        WordCountPill.Visibility = words == 0 ? Visibility.Collapsed : Visibility.Visible;
        // The path shares the line with it - see FitStatus.
        FitStatus();
    }

    private void Editor_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        // Before the loading check: a note being put in the editor needs its
        // count as much as one being typed.
        QueueWordCount();
        // Text added or taken away moves the selected text after it.
        RedrawSelection();
        // At once, not with the count: the hint must go with the first key.
        ShowPlaceholder();

        if (_loading || _dressing)
            return;

        // The line being typed on, laid out as a to-do item if it has become
        // one - a box typed or pasted by hand - or back to an ordinary line if
        // its box was deleted. Guarded, since tidying is an edit too and
        // raises this again; it changes nothing the second time.
        if (!_tidying && Editor.CaretPosition.Paragraph is { } line)
        {
            _tidying = true;
            try
            {
                Checklist.Tidy(line);
                UndressTypedDivider(line);
                if (OnlyRemoved(e))
                    UndressDeletedDivider(line);
            }
            finally { _tidying = false; }
        }

        // Restarting the timer inside MarkDirty means the write happens once
        // you pause, not on every keystroke.
        MarkDirty();
    }

    /// <summary>
    /// The document as it would be written: RTF, with the window's own text
    /// colour taken back out.
    ///
    /// WPF records the colour the text is drawn in, inherited or not, so the
    /// near-white this window draws in has to come out again - otherwise the
    /// file opens as near-white on white in WordPad. See NotesRtf.
    ///
    /// Pictures go out as the file has always held them - the small preview at
    /// its own width - however wide and sharp they are on screen. See NotesPictures.
    ///
    /// Through NotesPictures.Serialise, which writes the pictures from what it
    /// learned at the last full save rather than encoding each one again - the
    /// part that made saving notes full of screenshots stall typing.
    /// </summary>
    private byte[] Serialise()
    {
        byte[] rtf = _pictures.Serialise(() =>
        {
            using var stream = new MemoryStream();
            Contents.Save(stream, DataFormats.Rtf);
            return stream.ToArray();
        });

        // After the pictures are put back, not inside the save: the colour
        // table is the document's, and stripping it before the stand-ins were
        // swapped would make the two saves NotesPictures compares differ.
        return NotesRtf.WithoutColour(rtf, _theme.NotesTextColor);
    }

    /// <summary>
    /// Saves and waits for the disk, for callers that act on the result right
    /// after: a switch of notes, a delete, DeskMon closing.
    /// </summary>
    public void SaveNow() => SaveCore(background: false);

    /// <summary>
    /// The bytes of a background save not yet known to have landed, or null.
    /// Compared against instead of <see cref="_saved"/> while it is on its way:
    /// the file is about to hold these, whatever it holds now.
    /// </summary>
    private byte[]? _writing;

    /// <summary>
    /// Goes up with every write. A queued write that finds it moved on gives
    /// way: a newer save has the newer text, and landing after it would put
    /// the older text back.
    /// </summary>
    private int _writeGeneration;

    /// <summary>
    /// Held through a write of the notes file. Without it a background write
    /// already past its generation check could finish after a direct save
    /// and replace the newer text.
    /// </summary>
    private readonly object _writeGate = new();

    /// <param name="background">
    /// Write on the writer thread and return. The flush waits until the disk
    /// has the data, which took seconds on a busy disk with every DeskMon
    /// window frozen behind it.
    /// </param>
    private void SaveCore(bool background)
    {
        SavePlacementNow();   // whatever a drag left pending goes down with it
        _autoSave.Stop();

        // Nothing has been loaded yet, so what the editor holds is the blank
        // document it was built with - it belongs to no file and must never be
        // written to one.
        //
        // This is not hypothetical. The constructor's first LoadGame calls
        // SaveNow before loading anything, and from 1.20.1 to 1.28.2 that call
        // compared the blank document with a baseline that did not exist yet,
        // judged them different, and wrote the blank document over
        // General.rtf. Every start of DeskMon emptied the General notes.
        if (_saved is null)
            return;

        try
        {
            var timer = Stopwatch.StartNew();
            byte[] rtf = Serialise();
            PaceAutoSave(timer.Elapsed);

            // Whether to write is decided by the content, not by _dirty.
            //
            // Trusting the flag is what lost formatting: WPF does not reliably
            // raise TextChanged for a change that only alters how text looks,
            // so an edit nothing had announced was skipped here and the file
            // kept its old formatting. The flag still decides *when* to try -
            // it runs the autosave clock - but what gets written is settled by
            // comparing the document with what the file already holds.
            //
            // It also means an edit typed and undone writes nothing, where it
            // used to rewrite the file with identical content.
            //
            // With a write on its way only that write's bytes say nothing is
            // needed, and only for another background save: a direct save has
            // to know the result, so it writes and overtakes it.
            if (_writing is { } writing)
            {
                if (background && rtf.AsSpan().SequenceEqual(writing))
                {
                    _dirty = false;
                    return;
                }
            }
            else if (_saved is not null && rtf.AsSpan().SequenceEqual(_saved))
            {
                _dirty = false;
                ShowStatus(RestingText());   // typed and undone: nothing to save
                return;
            }

            // Before the first write after a load, keep a copy of what the file
            // held. Done here rather than on load, so merely opening notes
            // never writes anything - and only when the file had something in
            // it, so a run of empty saves can never push the last good copy out.
            // From the bytes in hand, on the writer thread - see BackupLater.
            if (_backupBeforeWrite)
            {
                if (_onDisk is { } original)
                    _store.BackupLater(_currentGame, original);
                _backupBeforeWrite = false;
            }

            // Pictures count as content. They add no characters to the text,
            // so new notes that held only a screenshot - taken in a game with
            // no notes yet - read as empty, were never written, and lost the
            // picture while the status line said they were saved.
            bool hasContent = !string.IsNullOrWhiteSpace(Contents.Text) || NotesPictures.HasAny(Editor.Document);

            if (background)
            {
                WriteLater(rtf, hasContent);
                return;
            }

            // Whatever is queued gives way, and one already writing is waited
            // for, so this text is the last to land.
            Interlocked.Increment(ref _writeGeneration);
            _writing = null;

            string? error;
            lock (_writeGate)
                error = _store.SaveRtf(_currentGame, rtf, hasContent);

            _dirty = error is not null;
            if (error is null)
            {
                _saved = rtf;
                _onDisk = rtf;   // what the next backup (after Clear history) copies
                _loadFailed = false;   // the file now holds what the editor does
            }

            // Date as well as time. Notes outlive the session they were written
            // in, so "Saved 21:04" is no use the next day - it reads as though
            // the file was touched this evening when it may be weeks old.
            if (error is null)
            {
                ShowStatus(SavedNowText());
            }
            else
            {
                ShowStatus("Save failed: " + error, problem: true);
                TrySaveAgainLater();
            }
        }
        catch (Exception ex)
        {
            _dirty = true;
            ShowStatus("Save failed: " + ex.Message, problem: true);
            TrySaveAgainLater();
        }
    }

    /// <summary>
    /// Sends the notes to the writer thread. The baseline moves only once they
    /// have landed: until then the file doesn't hold them, and a failed write
    /// has to leave the notes counted as unsaved.
    /// </summary>
    private void WriteLater(byte[] rtf, bool hasContent)
    {
        int generation = Interlocked.Increment(ref _writeGeneration);
        string game = _currentGame;
        var store = _store;

        // Cleared before the write, not after: a key pressed while it is on
        // its way sets this again, and the finished write must not hide that.
        _dirty = false;
        _writing = rtf;

        AtomicFile.Later(() =>
        {
            string? error;
            lock (_writeGate)
            {
                if (Volatile.Read(ref _writeGeneration) != generation)
                    return;
                error = store.SaveRtf(game, rtf, hasContent);
            }

            Dispatcher.BeginInvoke(new Action(() => WriteLanded(generation, game, rtf, error)));
        });
    }

    /// <summary>A background write's result, back on the UI thread. See <see cref="SaveCore"/> for the direct save's.</summary>
    private void WriteLanded(int generation, string game, byte[] rtf, string? error)
    {
        // Overtaken: the newer save reports for itself.
        if (generation != _writeGeneration)
            return;

        _writing = null;

        // Other notes loaded meanwhile, after a save that threw before it
        // could overtake this: these bytes aren't the editor's baseline.
        if (_saved is null || !string.Equals(game, _currentGame, StringComparison.Ordinal))
            return;

        if (error is null)
        {
            _saved = rtf;
            _onDisk = rtf;
            _loadFailed = false;
            ShowStatus(SavedNowText());
            return;
        }

        _dirty = true;
        ShowStatus("Save failed: " + error, problem: true);
        TrySaveAgainLater();
    }

    /// <summary>
    /// Whatever made a save fail is usually gone in a moment, but nothing
    /// asked again until the next edit - so text typed last stayed unsaved
    /// however long the window was left. At the slowest pace, as each try
    /// costs a pass over the whole document on the UI thread.
    /// </summary>
    private void TrySaveAgainLater()
    {
        _autoSave.Interval = SlowestAutoSave;
        _autoSave.Start();
    }

    /// <summary>
    /// <see cref="SaveNow"/> for DeskMon going away. A save that fails here has
    /// no later try, so the notes on screen go to HISTORY as they do when a
    /// switch to other notes can't save them - or to the log, if that fails too.
    /// </summary>
    public void SaveForExit()
    {
        SaveNow();
        _autoSave.Stop();   // the try SaveNow may have queued: there is no later

        if (!_dirty || _saved is null)
            return;

        App.Log("closing the notes", KeepUnsavedCopy()
            ? $"{_currentGame} couldn't be saved, so what was on screen is kept in its HISTORY."
            : $"{_currentGame} couldn't be saved or kept as a copy, so the last edits are lost.");
    }

    /// <summary>The autosave's wait while saving is quick, and the longest it may stretch to.</summary>
    private static readonly TimeSpan QuickestAutoSave = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan SlowestAutoSave = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Waits longer before the next autosave when the last one took a while.
    ///
    /// A save has to turn the whole document into RTF to tell whether anything
    /// changed, and WPF re-encodes every picture as PNG while doing it - with
    /// twenty screenshots that is a pause of 100 ms or more on the UI thread,
    /// and it came 1.5 s into every break in typing. Twenty times the last
    /// save's cost, between 1.5 and 8 s, makes those pauses rarer without
    /// leaving much unsaved: leaving the window, switching notes and closing
    /// still save straight away, whatever the wait.
    /// </summary>
    private void PaceAutoSave(TimeSpan lastSave)
    {
        var wait = TimeSpan.FromTicks(Math.Clamp(lastSave.Ticks * 20, QuickestAutoSave.Ticks, SlowestAutoSave.Ticks));
        if (Math.Abs((wait - _autoSave.Interval).TotalMilliseconds) > 100)
            _autoSave.Interval = wait;
    }
}
