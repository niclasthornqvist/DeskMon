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

/// <summary>
/// A notepad scoped to whichever game is running. Text is saved automatically -
/// there is no save button and no way to lose notes by closing the window.
/// </summary>
public partial class NotesWindow : PanelWindow
{
    private readonly AppSettings _settings;
    private readonly UiTheme _theme;
    private readonly NotesStore _store;
    private readonly SessionHistory _sessions;
    private readonly NotesSearch _search;

    /// <summary>Screenshots shown window-wide and sharp; the file keeps the small preview.</summary>
    private readonly NotesPictures _pictures;
    private readonly DispatcherTimer _autoSave = new() { Interval = TimeSpan.FromSeconds(1.5) };

    /// <summary>
    /// Recounts the words once typing pauses. Counting reads the whole note's
    /// text, which on a long note with pictures is too much for every key.
    /// </summary>
    private readonly DispatcherTimer _wordCount = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private string _currentGame = NotesStore.GeneralNotes;

    /// <summary>The open game's picture behind the header; a drawn notepad for General.</summary>
    private readonly Banner _banner;
    private bool _loading;          // suppresses TextChanged/SelectionChanged while swapping files
    private bool _dirty;
    private bool _allowClose;       // only the app shutting down may really close this
    private bool _syncingFont;      // the pickers are following the caret, not being picked from
    private string _statusState = "";  // the status line's message, without the path after it

    /// <summary>
    /// The size list, in points rather than WPF's 1/96-inch units.
    ///
    /// Points because the notes are RTF, which stores sizes in half-points:
    /// a size in WPF units that isn't a whole number of half-points - 9, 11,
    /// 13 - was rounded on save and came back as 9.33 or 13.33, which matched
    /// nothing in the list. Every size here survives the trip exactly, and
    /// reads the same as Word or WordPad shows it when the file is opened there.
    /// </summary>
    private static readonly double[] PointSizes =
        { 8, 9, 10, 11, 12, 14, 16, 18, 20, 22, 24, 28, 36, 48, 72 };

    private const double DipsPerPoint = 96.0 / 72.0;

    /// <summary>
    /// What text starts at: 10 pt. It was 10.5 - UiTheme.PanelFontSize, 14
    /// units - which put an odd half size in the list for no reason but that
    /// it was the default. Text still at that old size is brought down to
    /// this as notes are opened; see <see cref="FromOldDefaultSize"/>.
    /// </summary>
    private const double DefaultPoints = 10;

    private const double DefaultTextSize = DefaultPoints * DipsPerPoint;

    /// <summary>
    /// The least a line of notes takes: 1.5 times the text, 20 px at 10 pt.
    /// Segoe UI's own line is about 1.33, which packed long notes into a
    /// block that was tiring to read. A least, not an exact height: larger
    /// text and pictures still get the room they need.
    /// </summary>
    private const double TextLineHeight = DefaultTextSize * 1.5;

    /// <summary>
    /// The narrowest a text-width setting above 0 gives. The settings box
    /// takes anything from 0 up and the slider passes through the small
    /// widths on its way to 0; a column of a few words would make the page
    /// look broken rather than narrow.
    /// </summary>
    private const double MinTextColumn = 200;

    /// <summary>The old default, 10.5 pt, in WPF units - as the notes files hold it.</summary>
    private const double OldDefaultTextSize = 14;

    /// <summary>
    /// The document exactly as it was last written - or as it was loaded, which
    /// is the same thing from the file's point of view.
    ///
    /// This, not <see cref="_dirty"/>, is what decides whether a save writes:
    /// see <see cref="SaveNow"/>. Null only before the first load - and while
    /// it is null, nothing is written at all.
    /// </summary>
    private byte[]? _saved;

    /// <summary>
    /// Whether the file the current notes came from is worth a backup copy
    /// before it is first overwritten: it had text in it, or it could not be
    /// read at all. Set on every load, cleared once the copy is made.
    /// </summary>
    private bool _backupBeforeWrite;

    /// <summary>
    /// The notes file's bytes as they are on disk - as loaded, then as last
    /// saved. What the backup before the first write copies, from memory,
    /// so it needs no file read on the UI thread - see NotesStore.BackupLater.
    /// </summary>
    private byte[]? _onDisk;

    /// <summary>
    /// A game's notes file read ahead on a worker - see ShowForAsync - for
    /// LoadInto to use instead of reading it on the UI thread. Null otherwise.
    /// </summary>
    private (string Game, byte[]? Rtf)? _preloaded;

    /// <summary>
    /// The open note's file is there but couldn't be read, so what is on screen
    /// is not those notes. The editor is read-only and _saved stays null, which
    /// SaveNow refuses on: nothing typed or dropped in here may reach the file.
    /// Tried again when the window is next used - see the Activated handler.
    /// </summary>
    private bool _unreadable;

    /// <summary>
    /// The file was read but wouldn't load as notes, so the editor holds at
    /// most part of it. Unlike _unreadable the notes can still be typed in and
    /// saved, a copy of the file being kept first - so this ends with the
    /// first save, when the editor really is what the notes say.
    /// </summary>
    private bool _loadFailed;

    /// <summary>The session the card shows, for its tooltip - made when it opens, see ShowSession.</summary>
    private SessionRecord? _cardSession;

    /// <summary>
    /// A key was pressed in the editor while a load was settling - see
    /// LoadGame's deferred reset, which would otherwise mark that typing saved.
    /// </summary>
    private bool _inputWhileLoading;

    /// <summary>
    /// The editing commands that change how the text looks without changing the
    /// text. WPF does not reliably raise TextChanged for these, so they are
    /// watched directly - and watched by command rather than by button, so a
    /// shortcut typed into the editor counts the same as the toolbar.
    ///
    /// Anything that alters the text itself arrives through TextChanged and
    /// needs no entry here.
    /// </summary>
    private static readonly HashSet<ICommand> FormattingCommands = new()
    {
        EditingCommands.ToggleBold,
        EditingCommands.ToggleItalic,
        EditingCommands.ToggleUnderline,
        EditingCommands.ToggleSubscript,
        EditingCommands.ToggleSuperscript,
        EditingCommands.ToggleBullets,
        EditingCommands.ToggleNumbering,
        EditingCommands.AlignLeft,
        EditingCommands.AlignCenter,
        EditingCommands.AlignRight,
        EditingCommands.AlignJustify,
        EditingCommands.IncreaseFontSize,
        EditingCommands.DecreaseFontSize,
        EditingCommands.IncreaseIndentation,
        EditingCommands.DecreaseIndentation,
    };

    public NotesWindow(AppSettings settings, UiTheme theme, NotesStore store, SessionHistory sessions)
    {
        _settings = settings;
        _theme = theme;
        _store = store;
        _sessions = sessions;
        _search = new NotesSearch(store);

        InitializeComponent();
        _pictures = new NotesPictures(Editor, Page);
        ApplySpellCheck();   // the switch as it was left, on the editor and its button
        // Short and faint: it fades out behind the toolbars, before the notes
        // themselves, which have to stay easy to read.
        _banner = new Banner(Panel, height: 150, strength: 0.26);

        // A picture pasted in gets fitted - widened, spaced from the text -
        // straight away rather than at the next resize. FitSoon waits for the
        // paste to have happened, since this runs just before it.
        DataObject.AddPastingHandler(Editor, (_, _) => _pictures.FitSoon());

        // B, I, U and S follow the text after any editing command too -
        // Ctrl+B with nothing selected moves no selection, so SelectionChanged
        // alone left the button dark while bold was on for the next word.
        // After the command, not during it: it has applied its formatting by then.
        Editor.AddHandler(CommandManager.ExecutedEvent,
                          new ExecutedRoutedEventHandler((_, _) => SyncSoon()),
                          handledEventsToo: true);

        // A link added or removed, a colour set or taken back - in their own
        // popups, which move no selection either.
        LinkPopup.Closed += (_, _) => SyncFormatButtons();
        ColorPopup.Closed += (_, _) => SyncFormatButtons();

        // The mouse move that lights a picture's outline doesn't come when the
        // mouse leaves the editor straight off a picture at its edge.
        Editor.MouseLeave += (_, _) =>
        {
            _pictures.Hover(null);
            _pictures.IsOnBin(null, default, hover: true);
        };
        // On the button's release, before the editor sees it: the editor opens
        // its own Cut/Copy/Paste menu from its class handler for
        // ContextMenuOpening, which marks the event handled before a handler
        // added here is ever asked - so the picture's menu never showed.
        Editor.PreviewMouseRightButtonUp += Editor_PreviewMouseRightButtonUp;

        // Typing while a load settles: TextChanged ignores it then (_loading),
        // so it is noted here - see the deferred reset at the end of LoadGame.
        Editor.PreviewKeyDown += (_, _) =>
        {
            if (_loading)
                _inputWhileLoading = true;
        };
        ApplyTheme();
        _theme.Changed += ApplyTheme;   // a theme picked, or a colour changed, in the settings window
        SetUpPicker();
        SetUpFontPickers();
        RestorePlacement();

        // Once, the first time the window has the notes list: it was sized for
        // the old layout, and at that width the list would open folded away -
        // the new layout hidden behind a button. Widened by the list's width,
        // so the page keeps the room it had. A width picked after this stays.
        if (!_settings.NotesListWidened)
        {
            _settings.NotesListWidened = true;
            // The constant, not Sidebar.Width: a folded list has set that to
            // the icon strip's width already.
            if (_settings.NotesWidth is double width && width < ListFoldWidth + ListWidth)
                Width = width + ListWidth;
        }

        Topmost = _settings.NotesAlwaysOnTop;
        DimDuringGames(_settings, () => _settings.NotesOpacity);

        // Queued, not waited for: this fires as you type, and every window
        // shares the thread a wait on a busy disk would stop - see SaveCore.
        _autoSave.Tick += (_, _) => SaveCore(background: true);
        _wordCount.Tick += (_, _) => { _wordCount.Stop(); ShowWordCount(); };
        _disarmDelete.Tick += (_, _) => DisarmDelete();

        // Made as they open: a game starting or leaving loads notes, and two
        // of these cards built each time, mostly never seen, were part of
        // that stall on the UI thread. Hooked up once, as ShowSession runs
        // for every load.
        SessionText.ToolTipOpening += SessionTip_Opening;
        SessionPeaks.ToolTipOpening += SessionTip_Opening;
        // Re-fitted as the window is resized, like the status line - and as
        // the card first shows, which is a width change from nothing.
        SessionStrip.SizeChanged += (_, e) => { if (e.WidthChanged) FitSession(); };
        TitleCell.SizeChanged += (_, e) => { if (e.WidthChanged) FitTitle(); };

        // Catches a formatting command however it was given - Ctrl+I as well as
        // the toolbar button, which runs the same command. PreviewExecuted
        // rather than Executed: the editor's own command bindings mark Executed
        // handled, so a handler there would never be called.
        CommandManager.AddPreviewExecutedHandler(Editor, OnEditorCommand);

        Closing += OnClosing;
        PreviewKeyDown += OnWindowKeyDown;
        // Clicking back to the game saves - but only when something is waiting
        // to be: SaveNow serialises the whole document to compare it, and doing
        // that on every focus change put an RTF pass on the UI thread at the
        // exact moment you returned to the game. Every edit marks the notes
        // dirty (typing via TextChanged, formatting via OnEditorCommand and
        // ApplyToSelection), and closing, switching game and exit still do the
        // full comparison regardless.
        // Whatever held the file has often let go by the time the window is
        // used again, and there is no event to say so.
        Activated += (_, _) =>
        {
            if (_unreadable && !_loading)
                LoadGame(_currentGame);
        };
        Deactivated += (_, _) =>
        {
            SearchPopup.IsOpen = false;

            // Queued: clicking back to a game is when the disk is likely busy,
            // and waiting for it here stalled every window as play resumed.
            if (_dirty)
                SaveCore(background: true);
            else
                SavePlacementNow();
        };
        // The search list is a popup, a window of its own: it would stay put
        // while this one moved away from under it.
        LocationChanged += (_, _) =>
        {
            SearchPopup.IsOpen = false;
            QueuePlacementSave();
        };
        SizeChanged += (_, _) =>
        {
            if (SearchPopup.IsOpen)
                AlignSearchPopup();
            FitList();
            QueuePlacementSave();
        };
        PreviewMouseDown += (_, _) =>
        {
            // A click anywhere but the box or its list puts the list away.
            if (SearchPopup.IsOpen && !SearchBox.IsMouseOver && !SearchPanel.IsMouseOver)
                SearchPopup.IsOpen = false;

            // The notes list laid over the page goes the same way, as a menu
            // does: it covers the button that brought it, so a click beside
            // it is the way to put it back.
            if (_listOverlay && !Sidebar.IsMouseOver)
                HideListOverlay();
        };
        // The line's own width, not the path's: the path is sized to fit it.
        StatusBar.SizeChanged += (_, e) => { if (e.WidthChanged) FitStatus(); };

        LoadGame(NotesStore.GeneralNotes);
    }

    // --- Frameless window behaviour --------------------------------------

    // --- Window lifetime --------------------------------------------------

    /// <summary>
    /// Closing hides instead: a WPF window cannot be shown again once really
    /// closed, and the next game launch needs this one back.
    /// </summary>
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // Queued when only hiding: the window stays alive to hear how it went,
        // and it shouldn't sit on screen waiting for a busy disk. Closing for
        // real there is no later, so that waits.
        SaveCore(background: !_allowClose);

        if (_allowClose)
            return;

        e.Cancel = true;
        HideSmoothly();   // banner put out on screen first - see PanelWindow
    }

    /// <summary>Called by the app on shutdown, when closing for real is correct.</summary>
    public void AllowClose() => _allowClose = true;

    private void RestorePlacement()
        => RestorePlacement(_settings.NotesLeft, _settings.NotesTop,
                            _settings.NotesWidth, _settings.NotesHeight);

    /// <summary>Where PanelWindow's delayed placement save lands - see PanelWindow.SavePlacementNow.</summary>
    protected override void StorePlacement(double left, double top, double width, double height)
    {
        _settings.NotesLeft = left;
        _settings.NotesTop = top;
        _settings.NotesWidth = width;
        _settings.NotesHeight = height;
        _settings.Save();
    }

    /// <summary>
    /// Which side the pictures window is joined to: true for the left, false
    /// for the right, null when it isn't. Kept so a theme change, which
    /// rounds every corner, can square that side again.
    /// </summary>
    private bool? _picturesOnLeft;

    /// <summary>
    /// Called by the pictures window as it docks or lets go. The joined side's
    /// corners are squared, so the two panels and the seam between them make
    /// one shape - rounded, they left a notch at each end of the seam.
    /// </summary>
    public void JoinPictures(bool? onLeft)
    {
        if (_picturesOnLeft == onLeft)
            return;   // the pictures window docks on every move of the pair
        _picturesOnLeft = onLeft;
        SquareJoinedSide();
    }

    private void SquareJoinedSide()
    {
        double r = _theme.Corner.TopLeft;
        Panel.CornerRadius = _picturesOnLeft switch
        {
            true => new CornerRadius(0, r, r, 0),
            false => new CornerRadius(r, 0, 0, r),
            null => _theme.Corner,
        };
    }

    private void ApplyTheme()
    {
        var background = _theme.NotesBackground;
        var text = _theme.NotesText;

        // Same shell as the widget: translucent panel, hairline border.
        Panel.Background = background;
        Panel.BorderBrush = _theme.Border;
        _theme.Dress(Panel);
        // Dress rounded every corner again: the side the pictures window is
        // joined to stays square - see JoinPictures.
        SquareJoinedSide();
        Sidebar.BorderBrush = _theme.Separator;
        ListFoot.BorderBrush = _theme.Separator;
        // The colours and sizes of a list row's name and detail (BuildList),
        // so NEW NOTE matches the rows it is shaped like.
        NewNoteTitle.Foreground = _theme.NotesText;
        NewNoteSub.Foreground = _theme.Header;
        NewNoteSub.FontSize = Math.Max(9, UiTheme.PanelFontSize - 3);
        ListHeading.Foreground = _theme.Section;
        ListHeading.FontSize = Math.Max(9, UiTheme.PanelFontSize - 1);
        FitList();   // the list's ground is a theme colour too

        // The window's own text in the theme's font; the notes themselves keep
        // theirs - the editor's font is part of what is saved.
        FontFamily = _theme.PanelFont;
        _pictures.ApplyTheme(_theme);

        // The note's name, a few steps over the text: the drop-down that
        // named it is gone, so this is what says whose notes these are.
        TitleText.Foreground = _theme.NotesText;
        TitleText.FontSize = UiTheme.PanelFontSize + 4;
        FitTitle();   // a new font size changes whether the name fits
        // One step under the text rather than three: at -3 the date was too
        // small to read at a glance beside the large name. FitTitle still
        // hides it when the header gets narrow.
        NoteDetail.FontSize = Math.Max(9, UiTheme.PanelFontSize - 1);

        // The rows carry their colours, so a theme change needs them made again.
        if (NoteList.ItemsSource is not null)
            BuildList();

        Editor.Foreground = text;
        Editor.CaretBrush = text;
        // WPF's own highlight clear: SelectionHighlight draws the selection
        // in this colour instead, without the space WPF drew for line breaks.
        Editor.SelectionBrush = Brushes.Transparent;
        _selectionFill = _theme.Section;
        if (_selectionHighlight is not null)
        {
            _selectionHighlight.Fill = _selectionFill;
            RedrawSelection();
        }
        Editor.FontFamily = new FontFamily(NotesFontFamily);
        Editor.FontSize = DefaultTextSize;
        ApplyDocumentDefaults(Editor.Document);

        // Set here, not left to ToolIcon: outside a button, the style's
        // binding to the button's colour has nothing to find.
        SearchIcon.Stroke = _theme.Label;
        SearchPlaceholder.Foreground = _theme.Header;
        StatusText.Foreground = _theme.Label;
        // Two points under the window's text, not three: at three the line
        // was small as well as dim, and hard to read.
        StatusText.FontSize = Math.Max(9, UiTheme.PanelFontSize - 2);

        // The path the same size as the state beside it. Its colour is left to
        // ToolButton, so it lights up on hover like every other button.
        PathButton.FontSize = StatusText.FontSize;
        // Its colour is set with the status cards below.
        WordCountText.FontSize = StatusText.FontSize;
        // One width for every note, wide enough for a long one: sized to its
        // text, the card grew and shrank as games were switched ("1 word" next
        // to "1,234 words") and pushed the path about. Measured in the card's
        // own font so it follows the font size; a note past this still grows
        // it rather than cutting the count off.
        // Both forms measured: FitStatus shows the short one, at its own fixed
        // width, when the line is narrow.
        _wordsFullWidth = CardWidth("9,999 words  ·  50 min read");
        _wordsShortWidth = CardWidth("9,999 words");
        double CardWidth(string widest) => Math.Ceiling(new FormattedText(
                widest, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(WordCountText.FontFamily, WordCountText.FontStyle, WordCountText.FontWeight, WordCountText.FontStretch),
                WordCountText.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(this).PixelsPerDip).Width)
            + WordCountPill.Padding.Left + WordCountPill.Padding.Right + 2;   // + the 1 px rim each side
        SetUpHighlighter();   // a light theme needs the light set of colours
        FitStatus();   // a new font size changes what fits

        // The panel's shade at a few percent rather than fixed greys, like the
        // controls in PanelStyles: lifted off whatever the window colour is,
        // light or dark. The page a touch fainter than the toolbar and session
        // cards, so the notes - the one thing here that is read - stay the
        // calmest surface.
        var card = _theme.Shade(0x0E);
        SessionStrip.Background = card;
        // The toolbar in the game list's dress: a glow of the accent at the
        // top fading into the plain card, and a thin accent rim. Still opaque
        // at both ends, the reason it was opaque before; the accent is mixed
        // in here rather than laid over it. Fainter than the status cards -
        // this is a whole row of buttons, and a strong tint would drown them.
        var accent = _theme.AccentColor;
        // Opaque hands back anything but a plain colour unchanged; the window
        // colour then, rather than a cast that would throw on a theme change.
        var cardColor = Opaque(card) is SolidColorBrush solidCard ? solidCard.Color : _theme.WindowColor;
        var toolbarFill = new LinearGradientBrush(Mix(cardColor, accent, 0x1C / 255.0), cardColor, 90);
        toolbarFill.Freeze();
        ToolbarCard.Background = toolbarFill;
        ToolbarCard.BorderBrush = _theme.AccentAt(0x40);
        // The header's wash: the list's open-note wash, but fading all the
        // way out, so the buttons at the right sit on the plain window.
        var headerWash = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(0x40, accent.R, accent.G, accent.B), 0),
                new GradientStop(Color.FromArgb(0x10, accent.R, accent.G, accent.B), 0.45),
                new GradientStop(Color.FromArgb(0, accent.R, accent.G, accent.B), 0.75),
            },
            new Point(0, 0), new Point(1, 0));
        headerWash.Freeze();
        HeaderWash.Background = headerWash;
        // To-do boxes in the accent: an open box halfway from the text colour
        // to the accent, so it is clearly a box yet quieter than a ticked one
        // in the full accent. Opaque, as the RTF keeps no transparency.
        var openBox = new SolidColorBrush(Mix(_theme.NotesTextColor, accent, 0.55));
        openBox.Freeze();
        var doneBox = new SolidColorBrush(accent);
        doneBox.Freeze();
        Checklist.OpenBrush = openBox;
        Checklist.DoneBrush = doneBox;

        // Tip boxes, dividers, code and to-do boxes in the new accent and the
        // right ground for a light or dark theme.
        // Flagged, and as one change, so TextChanged - raised when the change
        // ends - sees the flag and doesn't take it for an edit; see _dressing.
        if (Editor.Document is { } shown)
        {
            _dressing = true;
            Editor.BeginChange();
            try
            {
                DressBlocks(shown);
                Checklist.TidyAll(shown);
            }
            finally
            {
                Editor.EndChange();
                _dressing = false;
            }
        }
        // The status line's cards in the accent rather than the plain shade:
        // grey on grey they were hard to tell from the window. A faint wash of
        // the accent, stronger at the top like light on a key, and a thin
        // accent rim, so they follow whatever accent the theme has.
        var pillFill = new LinearGradientBrush(
            Color.FromArgb(0x30, _theme.AccentColor.R, _theme.AccentColor.G, _theme.AccentColor.B),
            Color.FromArgb(0x10, _theme.AccentColor.R, _theme.AccentColor.G, _theme.AccentColor.B),
            90);
        pillFill.Freeze();
        _pillRim = _theme.AccentAt(0x60);
        foreach (var pill in new[] { StatusPill, WordCountPill, PathPill })
        {
            pill.Background = pillFill;
            // The rim's thickness is in the XAML, not set here: set here, after
            // FitStatus above had measured the cards, each grew 2 px past its
            // measure and the word count card was squeezed, its right rim cut.
            pill.BorderBrush = _pillRim;
        }
        // FitStatus ran above, before the rim existed: keep a shown problem's
        // warning rim rather than painting over it with the calm one.
        if (_statusProblem)
            StatusPill.BorderBrush = _theme.Warn;
        // The count in the bright accent: it is the one figure on the line.
        WordCountText.Foreground = _theme.AccentLit;
        Page.Background = _theme.Shade(0x08);
        // A new brush per theme, so the rim takes the new accent at once
        // rather than fading over from the old one.
        _pageRim = new SolidColorBrush();
        Page.BorderBrush = _pageRim;
        FitPageRim(animate: false);
        // In the notes' own font, size and spacing, so the hint sits exactly
        // where the first line will; dimmed like the search box's hint.
        EditorPlaceholder.FontFamily = new FontFamily(NotesFontFamily);
        EditorPlaceholder.FontSize = DefaultTextSize;
        EditorPlaceholder.LineHeight = TextLineHeight;
        EditorPlaceholder.Foreground = _theme.Header;
        SessionHeading.Foreground = _theme.Section;
        SessionHeading.FontSize = Math.Max(9, UiTheme.PanelFontSize - 2.5);
        // Inherited by the summary's items: it is a WrapPanel now, which has
        // no Foreground of its own.
        TextElement.SetForeground(SessionText, _theme.NotesText);
        TextElement.SetFontSize(SessionText, Math.Max(9, UiTheme.PanelFontSize - 2.5));

        // Dressed like the colour popup, so the popups read as one family.
        foreach (var panel in new[] { TodoPopupPanel, SearchPanel, LinkPopupPanel, NewNotePanel, HistoryPanel })
        {
            panel.Background = _theme.NotesBackground;
            panel.BorderBrush = _theme.Border;
        }

        HistoryHeading.Foreground = _theme.Section;
        HistoryHint.Foreground = _theme.Label;
        HistoryHint.FontSize = Math.Max(9, UiTheme.PanelFontSize - 3);

        NewNoteHeading.Foreground = _theme.Section;
        NewNoteNameLabel.Foreground = _theme.Label;
        NewNoteHint.FontSize = Math.Max(9, UiTheme.PanelFontSize - 3);

        LinkHeading.Foreground = _theme.Section;
        LinkTextLabel.Foreground = _theme.Label;
        LinkAddressLabel.Foreground = _theme.Label;
        LinkHint.FontSize = Math.Max(9, UiTheme.PanelFontSize - 3);

        SearchHint.Foreground = _theme.Label;
        SearchHint.FontSize = Math.Max(9, UiTheme.PanelFontSize - 3);
        TodoHeading.Foreground = _theme.Section;
        TodoChecksHint.Foreground = _theme.Header;
        TodoChecksHint.FontSize = Math.Max(9, UiTheme.PanelFontSize - 3);
    }

    /// <summary>
    /// A see-through shade worked out as the solid colour it gives over the
    /// window, for the formatting toolbar: it sits where the game's picture
    /// behind the header (the banner) is still showing, and a bright picture
    /// through the see-through card made the buttons hard to read. Looks the
    /// same as the shade over a plain window, but nothing shows through it.
    /// </summary>
    private Brush Opaque(Brush shade)
    {
        if (shade is not SolidColorBrush { Color: var over })
            return shade;

        double amount = over.A / 255.0;
        var window = _theme.WindowColor;
        byte Channel(byte under, byte top) => (byte)Math.Round(under + (top - under) * amount);
        var solid = new SolidColorBrush(Color.FromRgb(Channel(window.R, over.R), Channel(window.G, over.G), Channel(window.B, over.B)));
        solid.Freeze();
        return solid;
    }

    // --- Last session -----------------------------------------------------

    /// <summary>
    /// Shows the newest line of the open game's session history under its
    /// notes. Nothing under General: those notes belong to no game, so no
    /// session is theirs. It used to show the last game played there, which
    /// put one game's session under notes that had nothing to do with it.
    ///
    /// Safe from any thread, because sessions are finished by the game
    /// watcher, which is not guaranteed to be on this one.
    /// </summary>
    public void RefreshLastSession()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(RefreshLastSession));
            return;
        }

        ShowLastSession();

        // A session just written moves its game up the list and changes its
        // line. Not done from a load, whose list refresh reads them already.
        LoadActivityLater(_listed);
    }

    /// <summary>
    /// Three: Usage, Disk and Network have three readings each, so they fill
    /// a line exactly and only Game's six go onto two.
    /// </summary>
    private const int PeaksPerLine = 3;

    /// <summary>Counts reads of the log, so a slow one finishing after a switch doesn't show the wrong game's session.</summary>
    private int _lastSessionTicket;

    /// <summary>
    /// The card itself, for a load - see <see cref="RefreshLastSession"/>. The
    /// log is read on a worker: this runs in every load, so as a game started
    /// or quit a whole log went through the disk on the UI thread, with
    /// antivirus on the file. Caught here as this is async void.
    /// </summary>
    private async void ShowLastSession()
    {
        int ticket = ++_lastSessionTicket;
        string game = _currentGame;

        try
        {
            bool general = string.Equals(game, NotesStore.GeneralNotes, StringComparison.OrdinalIgnoreCase);
            var last = general ? null : await Task.Run(() => _sessions.LastSession(game));

            if (ticket != _lastSessionTicket)
                return;

            if (last is null)
            {
                SessionStrip.Visibility = Visibility.Collapsed;
                return;
            }

            ShowSession(last);
            SessionStrip.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            App.Log("showing the last session", ex);
        }
    }

    /// <summary>
    /// The last session, readable: when, how long and the average on the
    /// first line, then the worst readings grouped by the widget's sections.
    ///
    /// This used to be the log line as written - a dozen readings run
    /// together with dots, CPU twice with nothing but the unit to tell the
    /// two apart. Grouped, the CPU under Usage is load and the one under
    /// Temperature is heat, the same way the widget shows them.
    /// </summary>
    private void ShowSession(SessionRecord session)
    {
        // One item each, kept whole by the WrapPanel, so a narrow window moves
        // an item down rather than splitting "61" from "fps avg". The figure
        // bright and semi-bold, its words dim - the same weighting as the
        // readings below and the session tooltip, so the eye finds the numbers
        // first instead of reading one long grey sentence.
        // "LAST SESSION" itself is in the XAML, in the table's first column.
        SessionText.Children.Clear();

        TextBlock Item(params Run[] runs)
        {
            // Trimmed: an item wider than the whole line - on a very narrow
            // window - ends in "…" rather than being cut off mid-letter.
            var item = new TextBlock { Margin = new Thickness(0, 0, 14, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            item.Inlines.AddRange(runs);
            SessionText.Children.Add(item);
            return item;
        }
        Run Figure(string text) => new(text) { FontWeight = FontWeights.SemiBold };
        Run Words(string text) => new(text) { Foreground = _theme.Label };

        // The date and its times as two items, not one: as one, a narrow
        // window couldn't move the times down and cut them off after "20".
        // The date's own gap kept small, so on a wide line the pair still
        // reads as one "Fri 4 Dec  20:14–23:50".
        Item(new Run(session.Start.ToString("ddd d MMM", CultureInfo.InvariantCulture))).Margin = new Thickness(0, 0, 8, 0);
        Item(Words($"{session.Start:HH:mm}–{session.End:HH:mm}"));
        Item(Figure(SessionRecord.Describe(session.Length)));

        if (session.AverageFps is double fps)
            Item(Figure($"{fps:0}"), Words(" fps avg"));

        // Only "cut short" is called out: it changes what the numbers mean.
        if (session.CutShort)
        {
            var cut = Item(new Run("cut short") { Foreground = _theme.Warn });
            cut.ToolTip = "Cut short\nDeskMon was closed during the game, so the session may have run longer than this.";
        }

        // A table, not a line of text per section: the readings used to run
        // on in one wrapped TextBlock each, so each line's CPU, GPU... started
        // wherever the one before ended. Here each reading's label and value
        // is a column of its own, sized to the widest in it, so the first
        // reading of every line - CPU, CPU, FPS - sits under the others, the
        // second under the second, and so on. The first column is shared with
        // the "Last session" heading above (SessionName in the XAML), so the
        // date lines up with the readings too.
        SessionPeaks.Children.Clear();
        SessionPeaks.RowDefinitions.Clear();
        SessionPeaks.ColumnDefinitions.Clear();

        var sections = session.PeaksBySection().ToList();
        int readings = sections.Count == 0 ? 0 : Math.Min(PeaksPerLine, sections.Max(s => s.Peaks.Count));

        SessionPeaks.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "SessionName" });
        for (int i = 0; i < readings * 2; i++)
            SessionPeaks.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        double small = Math.Max(9, UiTheme.PanelFontSize - 3);

        TextBlock Cell(Brush brush, int row, int column, Thickness margin)
        {
            var cell = new TextBlock { Foreground = brush, FontSize = small, Margin = margin };
            Grid.SetRow(cell, row);
            Grid.SetColumn(cell, column);
            SessionPeaks.Children.Add(cell);
            return cell;
        }

        int line = 0;
        foreach (var (section, peaks) in sections)
        {
            // At most PeaksPerLine readings to a line, the rest on the next
            // under the same columns: Game has six, and its line ran past the
            // card's edge with GPU and VRAM cut off, on any normal width.
            for (int first = 0; first < peaks.Count; first += PeaksPerLine, line++)
            {
                SessionPeaks.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                // The name once, on its section's first line, so a
                // continued line reads as more of the same section. The same
                // 12 after it as after "LAST SESSION" above, so the shared
                // column is as wide in both. Two pixels between lines: at one
                // the rows ran together into a block of grey.
                // Four pixels between lines and wider gaps along them - 10
                // from a label to its value, 28 to the next label: at 2, 6 and
                // 18 the table read as one dense block, and a value sat
                // nearly as close to the next label as to its own.
                if (first == 0)
                    Cell(_theme.Header, line, 0, new Thickness(0, 4, 12, 0)).Text = section;

                for (int i = first; i < Math.Min(first + PeaksPerLine, peaks.Count); i++)
                {
                    var peak = peaks[i];
                    int column = 1 + (i - first) * 2;
                    Cell(_theme.Label, line, column, new Thickness(0, 4, 10, 0)).Text = peak.Label;

                    // Weighted like the session tooltip: the arrow and unit
                    // dim, the number bright, so the number is what is read.
                    var value = Cell(_theme.NotesText, line, column + 1, new Thickness(0, 4, 28, 0));
                    value.Inlines.Add(new Run(peak.LowerIsWorse ? "↓" : "↑") { Foreground = _theme.Header });
                    value.Inlines.Add(new Run(peak.Value) { FontWeight = FontWeights.SemiBold });
                    if (peak.Unit.Length > 0)
                        value.Inlines.Add(new Run(" " + peak.Unit) { Foreground = _theme.Label });
                }
            }
        }

        // The session in full on hover, the same tooltip as the session
        // history's (see Ui/SessionTip): the card only had room for the date,
        // length and peaks, and the score, lows and stutters were a window
        // away. Empty for now, which is still enough for it to open - see
        // SessionTip_Opening, which makes it.
        _cardSession = session;
        SessionText.ToolTip = string.Empty;
        SessionPeaks.ToolTip = string.Empty;
        FitSession();   // new items may be wider than the last session's
    }

    /// <summary>
    /// The note's name in the header, or the game's icon when the name won't
    /// fit whole: trimmed, a long name on a narrow window came down to a lone
    /// "…". The name moves to the tooltip. Run on every width change and new name.
    /// </summary>
    private void FitTitle()
    {
        // Not laid out yet: leave the name, the SizeChanged to come fits it.
        if (TitleCell.ActualWidth <= 0)
            return;

        static double Measured(FrameworkElement e)
        {
            e.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return e.DesiredSize.Width;
        }

        // The room as if the "Last 4 Dec…" detail were showing, whether it is
        // or not: hiding it widens this cell, and judging from the cell alone
        // would then show it again, narrow the cell, hide it... - a flicker.
        // Shown to be measured: a collapsed element measures as nothing. The
        // same for the icon below; both are set for real at the end.
        bool hasDetail = NoteDetail.Text.Length > 0;
        double cell = TitleCell.ActualWidth;
        if (hasDetail && NoteDetail.Visibility != Visibility.Visible)
        {
            NoteDetail.Visibility = Visibility.Visible;
            cell -= Measured(NoteDetail);   // margin included
        }

        // Measured at full width - the block may be trimmed right now. Half a
        // pixel's grace, so rounding can't flip a name that just fits.
        double name = Measured(TitleText);
        TitleIcon.Visibility = Visibility.Visible;
        double icon = Measured(TitleIcon);
        bool fits = name <= cell + 0.5;
        // The icon cut off is no better than "…": the detail beside it gives
        // way first, to the tooltip, so the icon always has its room.
        bool detailShown = hasDetail && (fits || icon <= cell + 0.5);

        NoteDetail.Visibility = detailShown ? Visibility.Visible : Visibility.Collapsed;
        TitleText.Visibility = fits ? Visibility.Visible : Visibility.Hidden;
        TitleIcon.Visibility = fits ? Visibility.Collapsed : Visibility.Visible;
        TitleCell.ToolTip = fits ? null
                          : detailShown || !hasDetail ? TitleText.Text
                          : TitleText.Text + "\n" + NoteDetail.Text;
    }

    /// <summary>
    /// Shrinks ALL SESSIONS to its clock when the line is too narrow for the
    /// widest of the summary's items beside it - the same give-way as the
    /// status line's cards, so the date and figures keep the room and aren't
    /// cut. Its name stays in the tooltip. Run on every width change.
    /// </summary>
    private void FitSession()
    {
        // The heading's column comes from the layout - it is shared with the
        // section names below - so nothing to fit until there is one.
        double heading = SessionFoldStrip.ColumnDefinitions[0].ActualWidth;
        if (SessionStrip.ActualWidth <= 0 || heading <= 0)
            return;

        static double Measured(FrameworkElement e)
        {
            e.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return e.DesiredSize.Width;
        }

        // With the label, then judged: measured each time, not remembered,
        // since the font size can change with the settings.
        AllSessionsLabel.Visibility = Visibility.Visible;
        double button = Measured(AllSessionsButton);
        double widest = SessionText.Children.OfType<FrameworkElement>().Select(Measured).DefaultIfEmpty(0).Max();
        double room = SessionStrip.ActualWidth - SessionStrip.Padding.Left - SessionStrip.Padding.Right
                      - SessionStrip.BorderThickness.Left - SessionStrip.BorderThickness.Right
                      - heading - button;
        if (widest > room)
            AllSessionsLabel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// The session card's tooltip, made as it is about to show. Replaces the
    /// empty text ShowSession left, before anything is drawn. One each - a
    /// ToolTip can only belong to one element.
    /// </summary>
    private void SessionTip_Opening(object sender, ToolTipEventArgs e)
    {
        if (_cardSession is { } session && sender is FrameworkElement element)
            element.ToolTip = DeskMon.Ui.SessionTip.Make(_theme, _settings, session);
    }

    /// <summary>
    /// Folds or unfolds the last session's readings. Folded by default, so the
    /// notes are what the window is about and the card is a single line; it
    /// stays as left while the window is open, but isn't saved - each start
    /// begins on the notes again.
    /// </summary>
    private void SessionFold_Click(object sender, MouseButtonEventArgs e)
    {
        bool open = SessionPeaks.Visibility != Visibility.Visible;
        SessionPeaks.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SessionHeading.Text = (open ? "▾ " : "▸ ") + "LAST SESSION";
        e.Handled = true;
    }

    /// <summary>The ALL SESSIONS button: the widget owns that window, so it is asked to open or close it.</summary>
    public event Action<string>? SessionsRequested;

    /// <summary>
    /// Lights ALL SESSIONS while the session history is on screen - told by
    /// the widget, as for <see cref="SetPicturesOpen"/>, so the window being
    /// put away from anywhere else unlights it too.
    /// </summary>
    public void SetSessionsOpen(bool open) => AllSessionsButton.IsChecked = open;

    private void AllSessions_Click(object sender, RoutedEventArgs e) => SessionsRequested?.Invoke(_currentGame);

    // --- Links -----------------------------------------------------------
    //
    // A web link around the selected text, or a new one at the caret. Opened
    // with Ctrl+click, like Word - see Editor_PreviewMouseLeftButtonDown - so
    // a plain click can still put the caret inside it to edit the text.

    /// <summary>
    /// The accent blue the toolbars light up in, rather than WPF's default
    /// link blue, which is made for white pages and is hard to read on the
    /// dark notepad. Set on the link itself, so it is saved in the RTF.
    /// </summary>
    private static readonly Brush LinkBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA)));

    private static Brush Freeze(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    /// <summary>The link the caret was in when the popup opened - edited rather than nested inside a new one.</summary>
    private Hyperlink? _editingLink;

    /// <summary>
    /// The selection when the popup opened. Kept as pointers, which follow the
    /// text, because the popup's text boxes take the focus and the editor's own
    /// selection is not to be trusted after that.
    /// </summary>
    private TextPointer? _linkStart, _linkEnd;

    private void Link_Click(object sender, RoutedEventArgs e) => LinkPopup.IsOpen = true;

    /// <summary>
    /// Filled from what is there: an existing link to edit, else the selected
    /// text - and its address too, if the selection is one - else an address
    /// on the clipboard, which is where a link usually comes from.
    /// </summary>
    private void LinkPopup_Opened(object? sender, EventArgs e)
    {
        _linkStart = Editor.Selection.Start;
        _linkEnd = Editor.Selection.End;

        // A whole line picked by triple-click ends at the very start of the
        // next paragraph. Taken as it is, linking it would delete the line
        // break between the two and join them; pulled back, it is the one line.
        if (_linkEnd.Paragraph is { } endParagraph
            && !ReferenceEquals(endParagraph, _linkStart.Paragraph)
            && new TextRange(endParagraph.ContentStart, _linkEnd).IsEmpty
            && _linkEnd.GetNextInsertionPosition(LogicalDirection.Backward) is { } lineEnd
            && lineEnd.CompareTo(_linkStart) >= 0)
            _linkEnd = lineEnd;

        _editingLink = TextLinkAt(_linkStart);

        LinkHint.Text = "Ctrl+click a link in the notes to open it.";
        LinkHint.Foreground = _theme.Label;

        if (_editingLink is { } link)
        {
            LinkHeading.Text = "Edit link";
            LinkApply.Content = "Save";
            LinkRemove.Visibility = Visibility.Visible;
            LinkText.Text = new TextRange(link.ContentStart, link.ContentEnd).Text;
            LinkAddress.Text = link.NavigateUri?.ToString() ?? string.Empty;
        }
        else
        {
            string selected = OneLine(new TextRange(_linkStart, _linkEnd).Text);
            LinkHeading.Text = "Add link";
            LinkApply.Content = "Add";
            LinkRemove.Visibility = Visibility.Collapsed;
            LinkText.Text = selected;
            LinkAddress.Text = LooksLikeAddress(selected) ? selected : ClipboardAddress() ?? string.Empty;
        }

        // Straight to whichever box still needs filling in. Deferred for the
        // same reason as the to-do popup: not focusable while it opens.
        var first = LinkAddress.Text.Length == 0 || LinkText.Text.Length > 0 ? LinkAddress : LinkText;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            Keyboard.Focus(first);
            first.SelectAll();
        }));
    }

    private void LinkBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyLink();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            LinkPopup.IsOpen = false;
            Editor.Focus();
            e.Handled = true;
        }
    }

    private void LinkApply_Click(object sender, RoutedEventArgs e) => ApplyLink();

    private void ApplyLink()
    {
        if (WebAddress(LinkAddress.Text) is not { } uri)
        {
            // Kept open with what was typed, rather than closing on a mistake.
            LinkHint.Text = "That doesn't look like a web address - e.g. wiki.example.com/page";
            LinkHint.Foreground = _theme.Warn;
            return;
        }

        // The address itself when no text is given, so the link is never
        // an invisible, unclickable nothing.
        string text = LinkText.Text.Trim();
        if (text.Length == 0)
            text = LinkAddress.Text.Trim();

        LinkPopup.IsOpen = false;

        // One undo step for the whole thing, not one per inline moved.
        string? failed = null;
        Editor.BeginChange();
        try
        {
            var link = _editingLink is { } existing
                ? EditLink(existing, text, uri)
                : NewLink(text, uri);

            if (link is not null)
                Editor.CaretPosition = AfterLink(link);
        }
        catch (Exception ex)
        {
            // WPF refuses some placements - a link inside another one, say.
            // Said in the status line; never worth taking the notepad down.
            failed = ex.Message;
        }
        finally
        {
            Editor.EndChange();
        }

        Editor.Focus();
        if (failed is not null)
        {
            ShowStatus("Could not make the link here: " + failed, problem: true);
            return;
        }

        MarkDirty();
        ShowStatus("Link added successfully - Ctrl+click it to open");
    }

    /// <summary>
    /// Where to leave the caret: in the text after the link, never at its edge.
    /// The editor treats the position right after a link's end as still inside
    /// it, so the next word typed there became part of the link. When nothing
    /// follows - a link at the end of a line - a space is put after it to type
    /// into instead.
    /// </summary>
    private static TextPointer AfterLink(Hyperlink link)
    {
        // Qualified: this window has a method called Run as well.
        if (link.NextInline is System.Windows.Documents.Run or Span)
            return link.NextInline.ContentStart;

        var space = new System.Windows.Documents.Run(" ");
        link.SiblingInlines.InsertAfter(link, space);
        return space.ContentEnd;
    }

    /// <summary>A selection as one line, for the one-line text box: line breaks and runs of spaces as single spaces.</summary>
    private static string OneLine(string text)
        => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static Hyperlink EditLink(Hyperlink link, string text, Uri uri)
    {
        link.NavigateUri = uri;

        // Replaced only if it was changed: its own bold or colour would be lost.
        if (new TextRange(link.ContentStart, link.ContentEnd).Text != text)
        {
            link.Inlines.Clear();
            link.Inlines.Add(new Run(text));
        }

        return link;
    }

    /// <summary>
    /// Wraps the selection as it is - formatting and all - when the text was
    /// left alone and it lies within one paragraph. Otherwise the selection is
    /// replaced by the typed text, since a link cannot run across paragraphs.
    /// </summary>
    private Hyperlink? NewLink(string text, Uri uri)
    {
        if (_linkStart is null || _linkEnd is null)
            return null;

        var range = new TextRange(_linkStart, _linkEnd);
        Hyperlink? link = null;

        // Compared the way the text box was filled, so a double space in the
        // selection doesn't count as the text having been changed.
        if (!range.IsEmpty && OneLine(range.Text) == text && _linkStart.Paragraph is { } paragraph
            && ReferenceEquals(paragraph, _linkEnd.Paragraph))
        {
            try
            {
                link = new Hyperlink(_linkStart.GetInsertionPosition(LogicalDirection.Forward),
                                     _linkEnd.GetInsertionPosition(LogicalDirection.Backward));
            }
            catch (InvalidOperationException)
            {
                // A selection that starts inside bold text and ends outside
                // it can't be wrapped whole; replaced below instead, which
                // loses the bold but makes the link.
            }
        }

        if (link is null)
        {
            range.Text = string.Empty;
            link = new Hyperlink(new Run(text), range.Start.GetInsertionPosition(LogicalDirection.Forward));
        }

        link.NavigateUri = uri;
        link.Foreground = LinkBrush;
        return link;
    }

    /// <summary>The text stays where it was, with its formatting; only the link around it goes.</summary>
    private void LinkRemove_Click(object sender, RoutedEventArgs e)
    {
        LinkPopup.IsOpen = false;
        if (_editingLink is not { } link)
            return;

        InlineCollection? siblings = link.Parent switch
        {
            Paragraph p => p.Inlines,
            Span s => s.Inlines,
            _ => null,
        };
        if (siblings is null)
            return;

        Editor.BeginChange();
        try
        {
            foreach (var inline in link.Inlines.ToList())
            {
                link.Inlines.Remove(inline);
                siblings.InsertBefore(link, inline);
            }
            siblings.Remove(link);
        }
        finally
        {
            Editor.EndChange();
        }

        MarkDirty();
        Editor.Focus();
    }

    /// <summary>
    /// The text link around this point, if any. Screenshot links are left
    /// out: their address is the picture's file, and editing it here would
    /// cut the picture off from its full-size copy.
    /// </summary>
    private static Hyperlink? TextLinkAt(TextPointer at)
    {
        for (DependencyObject? node = at.Parent; node is TextElement element; node = element.Parent)
            if (element is Hyperlink link)
                return link.Inlines.OfType<InlineUIContainer>().Any() || link.NavigateUri is { IsFile: true }
                    ? null
                    : link;

        return null;
    }

    /// <summary>
    /// A web address, with https:// added when it was typed without one.
    /// Only http and https: OpenLink opens nothing else, and a link that
    /// does nothing when clicked would look broken.
    /// </summary>
    private static Uri? WebAddress(string typed)
    {
        string address = typed.Trim();
        if (address.Length == 0 || address.Any(char.IsWhiteSpace))
            return null;

        if (!address.Contains("://", StringComparison.Ordinal))
            address = "https://" + address;

        return Uri.TryCreate(address, UriKind.Absolute, out var uri)
               && uri.Scheme is "http" or "https"
               && uri.Host.Length > 0
            ? uri
            : null;
    }

    /// <summary>
    /// Strict on purpose - only what starts like an address - so an ordinary
    /// word with a full stop in it isn't put in the address box.
    /// </summary>
    private static bool LooksLikeAddress(string text)
        => !text.Any(char.IsWhiteSpace)
           && (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("www.", StringComparison.OrdinalIgnoreCase));

    private static string? ClipboardAddress()
    {
        try
        {
            string text = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : string.Empty;
            return LooksLikeAddress(text) ? text : null;
        }
        catch
        {
            // Another program can hold the clipboard open; an empty box is fine.
            return null;
        }
    }

    // --- To-do list -------------------------------------------------------
    //
    // The items are typed into the popup, a box per item, and go into the
    // notes as one list. It used to ask only how many, and put in that many
    // empty lines to be filled in the editor afterwards.

    /// <summary>The item boxes in the popup, top to bottom.</summary>
    private readonly List<TextBox> _todoBoxes = new();

    private void Todo_Click(object sender, RoutedEventArgs e) => TodoPopup.IsOpen = true;

    /// <summary>
    /// Puts the cursor in the last item, ready to type. Items from a popup
    /// that was clicked away from are still there: a stray click outside it
    /// shouldn't cost a list half written. Deferred because the popup's
    /// contents are not ready to take focus while it is opening.
    /// </summary>
    private void TodoPopup_Opened(object? sender, EventArgs e)
    {
        if (_todoBoxes.Count == 0)
            AddTodoBox(0, "");

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => FocusTodoBox(_todoBoxes[^1])));
    }

    private void TodoCreate_Click(object sender, RoutedEventArgs e) => CreateTodoList();

    /// <summary>
    /// The markers beside the items follow the kind picked. Raised once
    /// while the window is still being built, before the items exist.
    /// </summary>
    private void TodoKind_Checked(object sender, RoutedEventArgs e)
    {
        if (TodoItems is null)
            return;

        for (int i = 0; i < _todoBoxes.Count; i++)
            ((TextBlock)((Grid)TodoItems.Children[i]).Children[0]).Text = TodoMarker(i);
    }

    /// <summary>What goes before item <paramref name="index"/>, as the notes will show it.</summary>
    private string TodoMarker(int index)
        => TodoChecks.IsChecked == true ? Checklist.Open
         : TodoNumbered.IsChecked == true ? $"{index + 1}."
         : "•";

    /// <summary>A row - marker and box - at <paramref name="index"/>, holding <paramref name="text"/>.</summary>
    private TextBox AddTodoBox(int index, string text)
    {
        var box = new TextBox
        {
            Style = (Style)FindResource("DarkTextBox"),
            Text = text,
            Margin = new Thickness(0, 0, 0, 4),
        };
        box.PreviewKeyDown += TodoBox_PreviewKeyDown;
        DataObject.AddPastingHandler(box, TodoBox_Pasting);

        var marker = new TextBlock
        {
            Foreground = _theme.Label,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
        };

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(marker);
        Grid.SetColumn(box, 1);
        row.Children.Add(box);

        _todoBoxes.Insert(index, box);
        TodoItems.Children.Insert(index, row);
        TodoKind_Checked(this, new RoutedEventArgs());   // numbers below it move down one
        return box;
    }

    private void RemoveTodoBox(int index)
    {
        _todoBoxes.RemoveAt(index);
        TodoItems.Children.RemoveAt(index);
        TodoKind_Checked(this, new RoutedEventArgs());
    }

    private static void FocusTodoBox(TextBox box)
    {
        Keyboard.Focus(box);
        box.CaretIndex = box.Text.Length;
        box.BringIntoView();
    }

    /// <summary>
    /// Typed like a list in a word processor: Enter starts the next item, and
    /// Enter on an empty last item ends the list and puts it in - so a whole
    /// list goes in without touching the mouse. Backspace in an empty item
    /// takes it away; the arrows move between items.
    /// </summary>
    private void TodoBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var box = (TextBox)sender;
        int index = _todoBoxes.IndexOf(box);
        bool empty = box.Text.Length == 0;
        bool last = index == _todoBoxes.Count - 1;

        switch (e.Key)
        {
            case Key.Enter when Keyboard.Modifiers == ModifierKeys.Control:
                CreateTodoList();
                break;
            case Key.Enter when empty && last:
                // The empty item is only the signal to stop - unless it is
                // the only one, which gives an empty list to type into.
                if (index > 0)
                    RemoveTodoBox(index);
                CreateTodoList();
                break;
            case Key.Enter when empty && !last:
                FocusTodoBox(_todoBoxes[index + 1]);
                break;
            case Key.Enter:
                // What is after the caret goes down with the new item, as
                // Enter in the middle of a line does in the notes.
                string rest = box.Text[box.CaretIndex..];
                box.Text = box.Text[..box.CaretIndex];
                var added = AddTodoBox(index + 1, rest);
                FocusTodoBox(added);
                added.CaretIndex = 0;
                break;
            case Key.Back when empty && _todoBoxes.Count > 1:
                RemoveTodoBox(index);
                FocusTodoBox(_todoBoxes[Math.Max(0, index - 1)]);
                break;
            case Key.Up when index > 0:
                FocusTodoBox(_todoBoxes[index - 1]);
                break;
            case Key.Down when !last:
                FocusTodoBox(_todoBoxes[index + 1]);
                break;
            case Key.Escape:
                TodoPopup.IsOpen = false;
                Editor.Focus();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>
    /// Several lines pasted in become an item each - a list copied from a
    /// guide or a chat goes in whole. A box of one line would otherwise keep
    /// only the first.
    /// </summary>
    private void TodoBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || !text.Contains('\n'))
            return;

        e.CancelCommand();

        var box = (TextBox)sender;
        var lines = text.Replace("\r", "").Split('\n')
                        .Select(line => line.Trim())
                        .Where(line => line.Length > 0)
                        .ToList();
        if (lines.Count == 0)
            return;

        box.SelectedText = lines[0];
        int index = _todoBoxes.IndexOf(box);
        TextBox lastAdded = box;
        for (int i = 1; i < lines.Count; i++)
            lastAdded = AddTodoBox(index + i, lines[i]);

        FocusTodoBox(lastAdded);
    }

    /// <summary>
    /// Puts the items in the notes and empties the popup for the next list.
    /// Empty items are left out; with none written at all, one empty item goes
    /// in for the caret to start in, as the button used to give.
    /// </summary>
    private void CreateTodoList()
    {
        var texts = _todoBoxes.Select(b => b.Text.Trim()).Where(t => t.Length > 0).ToList();
        if (texts.Count == 0)
            texts.Add("");

        TodoPopup.IsOpen = false;
        _todoBoxes.Clear();
        TodoItems.Children.Clear();

        if (TodoChecks.IsChecked == true)
            InsertChecklist(texts);
        else
            InsertList(texts, TodoNumbered.IsChecked == true
                ? TextMarkerStyle.Decimal
                : TextMarkerStyle.Disc);
    }

    /// <summary>
    /// Adds a list after the paragraph the cursor is in, and puts the cursor
    /// at the end of its last item, so Enter carries the list on.
    ///
    /// After the whole top-level block rather than at the cursor itself:
    /// splitting a paragraph, or nesting inside a list the cursor happens to
    /// be in, is never what "new to-do list" means. An empty paragraph at the
    /// cursor is replaced instead, or every list would sit under a blank line.
    /// </summary>
    private void InsertList(IReadOnlyList<string> texts, TextMarkerStyle marker)
    {
        // Fully qualified: List alone is System.Collections.Generic's here.
        var list = new System.Windows.Documents.List { MarkerStyle = marker };
        foreach (string text in texts)
            list.ListItems.Add(new ListItem(new Paragraph(new Run(text))));

        InsertBlocks(new Block[] { list },
                     () => list.ListItems.LastListItem.Blocks.LastBlock.ContentEnd);
    }

    /// <summary>
    /// Tickable items: plain paragraphs that start with a box, rather than a
    /// list - see <see cref="Checklist"/> for why.
    /// </summary>
    private void InsertChecklist(IReadOnlyList<string> texts)
    {
        var items = new List<Paragraph>();
        foreach (string text in texts)
            items.Add(new Paragraph(new Run(Checklist.NewItem + text)));

        InsertBlocks(items, () => items[^1].ContentEnd);

        // Once they are in the document: the indent is measured in the size
        // they are drawn at, which they only have from the document.
        Editor.BeginChange();
        try
        {
            foreach (var item in items)
                Checklist.Tidy(item);
        }
        finally
        {
            Editor.EndChange();
        }
    }

    /// <summary>
    /// Puts blocks after the one the caret is in - or in place of it, when it
    /// is an empty line - as one undo step, and then moves the caret to where
    /// typing should continue. Shared by the lists and the screenshots.
    /// </summary>
    /// <param name="focus">
    /// False for a screenshot taken from inside a game: focusing the editor
    /// there would be asking to pull the notepad over the game.
    /// </param>
    private void InsertBlocks(IReadOnlyList<Block> added, Func<TextPointer> caret, bool focus = true)
    {
        var blocks = Editor.Document.Blocks;
        Block? anchor = TopLevelBlock(Editor.CaretPosition);

        Editor.BeginChange();
        try
        {
            if (anchor is null)
            {
                foreach (var block in added)
                    blocks.Add(block);
            }
            else
            {
                Block after = anchor;
                foreach (var block in added)
                {
                    blocks.InsertAfter(after, block);
                    after = block;
                }

                if (anchor is Paragraph paragraph
                    && new TextRange(paragraph.ContentStart, paragraph.ContentEnd).IsEmpty)
                    blocks.Remove(paragraph);
            }
        }
        finally
        {
            Editor.EndChange();
        }

        if (focus)
            Editor.Focus();
        Editor.CaretPosition = caret();

        // TextChanged would usually see to this, but it is not guaranteed for
        // a change made through the document rather than by typing - the same
        // gap that once lost formatting; see OnEditorCommand.
        MarkDirty();
    }

    /// <summary>The block directly under the document that holds this position, or null.</summary>
    private static Block? TopLevelBlock(TextPointer position)
    {
        DependencyObject? node = position.Parent;
        while (node is TextElement element)
        {
            if (element is Block block && block.Parent is FlowDocument)
                return block;
            node = element.Parent;
        }
        return null;
    }

    /// <summary>
    /// A row of the notes list: a note, or a heading over a group of them.
    /// Made fresh for each build rather than changed in place, like the
    /// hardware window's rows - see BuildList.
    /// </summary>
    private sealed class NoteEntry
    {
        public string Name { get; init; } = "";
        public bool IsHeading { get; init; }
        public string? Detail { get; init; }
        public Brush? NameBrush { get; init; }
        public Brush? DetailBrush { get; init; }
        public double SmallFontSize { get; init; }

        /// <summary>The list folded down to its icons: the name goes to the tooltip.</summary>
        public bool Folded { get; init; }
        public Visibility TextVisibility => Folded ? Visibility.Collapsed : Visibility.Visible;
        public Thickness IconMargin => Folded ? new Thickness(0) : new Thickness(0, 0, 9, 0);

        /// <summary>Folded, the icon in the middle of the strip, not at its left with the spare room after it.</summary>
        public HorizontalAlignment RowAlignment => Folded ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        // A line under the name even with no detail, so it is a title and a
        // line like every other card, not a lone name.
        public string? IconToolTip => !Folded ? null : $"{Name}\n{(string.IsNullOrEmpty(Detail) ? "Click to open its notes." : Detail)}";

        /// <summary>
        /// The line under General. A heading underneath, so the mouse and the
        /// arrow keys pass it by and nothing can select it, without its words.
        /// </summary>
        public bool IsDivider { get; init; }
        public Visibility DividerVisibility => IsDivider ? Visibility.Visible : Visibility.Collapsed;

        public Visibility HeadingVisibility => IsHeading && !IsDivider ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RowVisibility => IsHeading ? Visibility.Collapsed : Visibility.Visible;
        public Visibility DetailVisibility => string.IsNullOrEmpty(Detail) ? Visibility.Collapsed : Visibility.Visible;
    }
}
