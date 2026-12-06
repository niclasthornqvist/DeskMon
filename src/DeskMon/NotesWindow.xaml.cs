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
    /// Collapses a drag or a resize into one write. WPF raises
    /// LocationChanged and SizeChanged once per mouse move, and each one used
    /// to rewrite the whole of settings.json - dozens of synchronous writes a
    /// second for a window being nudged across the desk.
    /// </summary>
    private readonly DispatcherTimer _placementSave = new() { Interval = TimeSpan.FromMilliseconds(500) };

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
        _placementSave.Tick += (_, _) => SavePlacementNow();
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

    // --- Formatting ------------------------------------------------------
    //
    // These are WPF's own editing commands, which is why the usual keyboard
    // shortcuts work without being wired up: the buttons just run the same
    // command the shortcut would. Focus is handed back to the editor so a
    // click on the toolbar doesn't leave the caret stranded.

    private void Bold_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.ToggleBold);
    private void Italic_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.ToggleItalic);
    private void Underline_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.ToggleUnderline);
    private void AlignLeft_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.AlignLeft);
    private void AlignCenter_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.AlignCenter);
    private void AlignRight_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.AlignRight);
    private void Numbering_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.ToggleNumbering);
    private void Bullets_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.ToggleBullets);

    private void Run(RoutedUICommand command)
    {
        Editor.Focus();
        command.Execute(null, Editor);
    }

    /// <summary>
    /// Crosses the selection out, or takes the line through it away again.
    ///
    /// Not a command like bold: WPF has none for it. Underline lives in the same
    /// property, so the decorations already there are kept and only the
    /// strikethrough is added or removed - setting it outright would wipe the
    /// underline off underlined text.
    /// </summary>
    private void Strike_Click(object sender, RoutedEventArgs e)
    {
        object current = Editor.Selection.GetPropertyValue(Inline.TextDecorationsProperty);
        var existing = current as TextDecorationCollection;
        bool struck = existing?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true;

        var next = new TextDecorationCollection(
            existing?.Where(d => d.Location != TextDecorationLocation.Strikethrough) ?? []);
        if (!struck)
            next.Add(TextDecorations.Strikethrough);
        next.Freeze();

        ApplyToSelection(Inline.TextDecorationsProperty, next);
    }

    // WPF's own indent commands: in a list they move the item a level in or
    // out, elsewhere they move the paragraph's left edge.
    private void Indent_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.IncreaseIndentation);
    private void Outdent_Click(object sender, RoutedEventArgs e) => Run(EditingCommands.DecreaseIndentation);

    // --- Clear formatting -------------------------------------------------

    private void ClearFormat_Click(object sender, RoutedEventArgs e) => ClearFormatting();

    /// <summary>
    /// Takes the selection - or what is typed next - back to plain text.
    ///
    /// Property by property rather than WPF's TextRange.ClearAllProperties:
    /// tried, that takes Hyperlinks out along with the formatting, and every
    /// screenshot in the notes is a picture inside a link - cleared, they
    /// could no longer be opened. Paragraph formatting - alignment, lists,
    /// tip boxes - stays, as in a word processor: this is about how the text
    /// looks, not where it sits.
    /// </summary>
    private void ClearFormatting()
    {
        Editor.Focus();
        var selection = Editor.Selection;
        var noDecorations = new TextDecorationCollection();
        noDecorations.Freeze();

        // One undo step for the lot.
        Editor.BeginChange();
        try
        {
            selection.ApplyPropertyValue(TextElement.FontWeightProperty, FontWeights.Normal);
            selection.ApplyPropertyValue(TextElement.FontStyleProperty, FontStyles.Normal);
            selection.ApplyPropertyValue(Inline.TextDecorationsProperty, noDecorations);
            selection.ApplyPropertyValue(Inline.BaselineAlignmentProperty, BaselineAlignment.Baseline);
            selection.ApplyPropertyValue(TextElement.BackgroundProperty, null!);
            selection.ApplyPropertyValue(TextElement.FontFamilyProperty, new FontFamily(NotesFontFamily));
            selection.ApplyPropertyValue(TextElement.FontSizeProperty, DefaultTextSize);
            // The window's own colour is "no colour": it is stripped out again
            // when the notes are saved - see NotesRtf.
            selection.ApplyPropertyValue(TextElement.ForegroundProperty, _theme.NotesText);

            if (!selection.IsEmpty)
            {
                // A link keeps its own blue, or it would no longer look like one.
                foreach (var run in RunsIn(selection))
                    if (InLink(run.ContentStart))
                        run.ClearValue(TextElement.ForegroundProperty);

                // A heading's size and weight are on its line as well as its
                // text (see ToggleHeading), and typing at the end of a cleared
                // heading would pick them up again.
                foreach (var line in LinesIn(selection))
                {
                    line.ClearValue(TextElement.FontSizeProperty);
                    line.ClearValue(TextElement.FontWeightProperty);
                }
            }
        }
        finally
        {
            Editor.EndChange();
        }

        MarkDirty();
        SyncSoon();
    }

    /// <summary>The runs of text a range touches, collected before anything is changed.</summary>
    private static List<Run> RunsIn(TextRange range)
    {
        var runs = new List<Run>();
        for (var at = range.Start; at is not null && at.CompareTo(range.End) < 0; at = at.GetNextContextPosition(LogicalDirection.Forward))
            if (at.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart
                && at.GetAdjacentElement(LogicalDirection.Forward) is Run run)
                runs.Add(run);
        return runs;
    }

    /// <summary>
    /// Every line the range touches, first to last. Stepped through by
    /// position, as in ToggleHeading: the lines can be in different lists,
    /// and NextBlock from a line outside a list walks on past it.
    /// </summary>
    private static List<Paragraph> LinesIn(TextRange range)
    {
        var lines = new List<Paragraph>();
        var first = range.Start.Paragraph;
        var last = range.End.Paragraph;
        if (first is null || last is null)
            return lines;
        for (Paragraph? line = first;
             line is not null && line.ContentStart.CompareTo(last.ContentStart) <= 0;
             line = line.ContentEnd.GetNextInsertionPosition(LogicalDirection.Forward)?.Paragraph)
            lines.Add(line);
        return lines;
    }

    // --- Code, tip boxes and dividers --------------------------------------
    //
    // All three are kept in the file as plain RTF formatting - a font and a
    // highlight, a paragraph's border and shading - since RTF has no notion of
    // any of them. WordPad shows them close enough. Coming back, they are
    // recognised by that formatting and dressed in the current theme again:
    // see DressBlocks.

    /// <summary>The code font: on every Windows, and its 0 and O, 1 and l are easy to tell apart.</summary>
    private const string CodeFont = "Consolas";

    /// <summary>
    /// The ground under code, opaque as RTF keeps no transparency - a set for
    /// each kind of theme, like the highlighter's: a dark slate under light
    /// text, a pale grey under dark.
    /// </summary>
    private static readonly Color CodeGroundDark = Color.FromRgb(0x2B, 0x31, 0x3C);
    private static readonly Color CodeGroundLight = Color.FromRgb(0xE6, 0xE9, 0xEF);

    private Color CodeGround => _theme.IsLight ? CodeGroundLight : CodeGroundDark;

    private void Code_Click(object sender, RoutedEventArgs e)
    {
        bool code = Editor.Selection.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily font
                    && string.Equals(font.Source, CodeFont, StringComparison.OrdinalIgnoreCase);

        // One undo step: the font and the ground go on and come off together.
        Editor.BeginChange();
        try
        {
            ApplyToSelection(TextElement.FontFamilyProperty, new FontFamily(code ? NotesFontFamily : CodeFont));
            ApplyToSelection(TextElement.BackgroundProperty, code ? null! : Frozen(CodeGround));
        }
        finally
        {
            Editor.EndChange();
        }
        SyncFontPickers();   // the font picker shows the font the text now has
    }

    private void Tip_Click(object sender, RoutedEventArgs e)
    {
        Editor.Focus();
        var lines = LinesIn(Editor.Selection);
        if (lines.Count == 0)
            return;   // the caret is beside a picture or a table, not in a line

        // Off for all if the first is one, as the heading buttons do - the
        // button is its own undo.
        bool already = IsTip(lines[0]);
        Editor.BeginChange();
        try
        {
            foreach (var line in lines)
            {
                if (already)
                    Untip(line);
                else
                    DressTip(line);
            }
        }
        finally
        {
            Editor.EndChange();
        }

        MarkDirty();
        SyncFormatButtons();
    }

    /// <summary>
    /// A tip box is a line with a border down its left side and nowhere else -
    /// what the file keeps of one. Read off the line's own value, so a line
    /// in a bordered table cell doesn't count.
    /// </summary>
    private static bool IsTip(Paragraph line)
        => line.ReadLocalValue(Block.BorderThicknessProperty) is Thickness edge
           && edge.Left > 0 && edge.Top == 0 && edge.Right == 0 && edge.Bottom == 0;

    /// <summary>
    /// The accent bar and a ground of the accent mixed into the page, both
    /// opaque so the file keeps them as they look. No margin above or below:
    /// a tip of several lines is a line each (Enter carries the box on), and
    /// with a gap between them it fell apart into a stack of little boxes.
    /// </summary>
    private void DressTip(Paragraph line)
    {
        line.BorderBrush = Frozen(TipBar());
        line.BorderThickness = new Thickness(3, 0, 0, 0);
        line.Background = Frozen(TipGround());
        line.Padding = new Thickness(10, 3, 8, 3);
    }

    // The tip's two colours apart from the dressing, so DressBlocks can tell
    // a tip already in this theme's colours and leave it be.
    private Color TipBar()
    {
        var accent = _theme.AccentColor;
        return Color.FromRgb(accent.R, accent.G, accent.B);
    }

    private Color TipGround()
    {
        var page = Opaque(_theme.Shade(0x08)) is SolidColorBrush ground ? ground.Color : _theme.WindowColor;
        return Mix(page, _theme.AccentColor, _theme.IsLight ? 0.12 : 0.16);
    }

    private static void Untip(Paragraph line)
    {
        line.ClearValue(Block.BorderBrushProperty);
        line.ClearValue(Block.BorderThicknessProperty);
        line.ClearValue(Block.BackgroundProperty);
        line.ClearValue(Block.PaddingProperty);
    }

    /// <summary>
    /// Puts a divider in at the caret: on the caret's line if that is empty,
    /// else after the part of the notes the caret is in, with a new empty
    /// line after it to carry on writing in - so a click never splits a line
    /// of text in two. After the whole list or table the caret is in, not
    /// inside it: a line across the middle of a list item looked like a
    /// mistake.
    /// </summary>
    private void Divider_Click(object sender, RoutedEventArgs e)
    {
        Editor.Focus();
        if (Editor.CaretPosition.Paragraph is not { } line)
            return;

        // Up to the block that sits in the document itself.
        TextElement top = line;
        while (top.Parent is TextElement parent)
            top = parent;
        if (top is not Block block || top.Parent is not FlowDocument document)
            return;

        var divider = new Paragraph();
        DressDivider(divider);

        Editor.BeginChange();
        try
        {
            if (block is Paragraph empty && IsBlank(empty))
            {
                document.Blocks.InsertBefore(block, divider);
            }
            else
            {
                document.Blocks.InsertAfter(block, divider);
                var next = new Paragraph();
                document.Blocks.InsertAfter(divider, next);
                Editor.CaretPosition = next.ContentStart;
            }
        }
        finally
        {
            Editor.EndChange();
        }

        MarkDirty();
    }

    /// <summary>A line with nothing in it - not even a space or a picture.</summary>
    private static bool IsBlank(Paragraph line) => line.Inlines.All(inline => inline is Run { Text.Length: 0 });

    /// <summary>
    /// A divider is an empty line with a border along its bottom and nowhere
    /// else - what the file keeps of one. Empty, so a line of text someone
    /// underlined that way in another editor stays text.
    /// </summary>
    private static bool IsDivider(Paragraph line)
        => line.ReadLocalValue(Block.BorderThicknessProperty) is Thickness edge
           && edge.Bottom > 0 && edge.Left == 0 && edge.Top == 0 && edge.Right == 0
           && IsBlank(line);

    /// <summary>
    /// The list's fading accent rule across the page. The line is the bottom
    /// border of a line kept tiny - its text and line height a few pixels,
    /// so the rule doesn't sit in a whole empty line's room. The fade can't
    /// go in the file (a gradient is saved with no colour at all, and comes
    /// back black); on load it is put back here.
    /// </summary>
    private void DressDivider(Paragraph line)
    {
        line.BorderThickness = new Thickness(0, 0, 0, 1);
        line.BorderBrush = DividerBrush();
        line.FontSize = 4;
        line.LineHeight = 4;
        line.Margin = new Thickness(0, 8, 0, 10);
    }

    private Brush DividerBrush()
    {
        var accent = _theme.AccentColor;
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(0x14, accent.R, accent.G, accent.B), 0),
                new GradientStop(DividerMiddle(), 0.5),
                new GradientStop(Color.FromArgb(0x14, accent.R, accent.G, accent.B), 1),
            },
            new Point(0, 0), new Point(1, 0));
        brush.Freeze();
        return brush;
    }

    /// <summary>The fade's strongest colour - enough to tell a divider already in this accent.</summary>
    private Color DividerMiddle()
    {
        var accent = _theme.AccentColor;
        return Color.FromArgb(0x99, accent.R, accent.G, accent.B);
    }

    /// <summary>
    /// A divider that has had text typed into it - the caret can reach the
    /// empty line, and Backspace at the start of the next line merges that
    /// line into it - made an ordinary line again. Left dressed, the text was
    /// 4 px high over a rule, and after a reload, no longer blank, it wasn't
    /// recognised as a divider: the rule came back black. Told by the tiny
    /// line height as well as the bottom border, so a line someone underlined
    /// that way in another editor is left alone.
    /// </summary>
    private static void UndressTypedDivider(Paragraph line)
    {
        if (IsBlank(line)
            || line.ReadLocalValue(Block.BorderThicknessProperty) is not Thickness { Bottom: > 0, Left: 0, Top: 0, Right: 0 }
            || line.ReadLocalValue(Block.LineHeightProperty) is not double height || height > 4)
            return;

        line.ClearValue(Block.BorderThicknessProperty);
        line.ClearValue(Block.BorderBrushProperty);
        line.ClearValue(Block.LineHeightProperty);
        line.ClearValue(Block.MarginProperty);
        line.ClearValue(TextElement.FontSizeProperty);
        // Typed text may have taken the 4 px onto its own runs as well.
        foreach (var run in line.Inlines.OfType<Run>())
            if (run.ReadLocalValue(TextElement.FontSizeProperty) is double size && size <= 4)
                run.ClearValue(TextElement.FontSizeProperty);
    }

    /// <summary>
    /// Dresses tip boxes, dividers and code in the current theme: after a
    /// load, where they come back as the file's plain formatting, and after a
    /// theme change, which would otherwise leave them in the old accent - or
    /// code in a dark ground on a light theme. Code is told by its font and
    /// one of the two code grounds, so a highlight someone put on Consolas
    /// text keeps its own colour.
    /// </summary>
    private void DressBlocks(FlowDocument document)
    {
        var ground = CodeGround;
        for (var at = document.ContentStart; at is not null; at = at.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (at.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.ElementStart)
                continue;
            switch (at.GetAdjacentElement(LogicalDirection.Forward))
            {
                // Only when the colour is not already this theme's: a theme
                // change fires for colours the notes don't use too, and every
                // brush set is a change to the document - and an undo step.
                case Paragraph line when IsDivider(line):
                    if (!(line.BorderBrush is LinearGradientBrush { GradientStops.Count: 3 } fade
                          && fade.GradientStops[1].Color == DividerMiddle()))
                        DressDivider(line);
                    break;
                case Paragraph line when IsTip(line):
                    if (!(line.BorderBrush is SolidColorBrush bar && bar.Color == TipBar()
                          && line.Background is SolidColorBrush fill && fill.Color == TipGround()))
                        DressTip(line);
                    break;
                case Run run when run.Background is SolidColorBrush back
                                  && (back.Color == CodeGroundDark || back.Color == CodeGroundLight)
                                  && back.Color != ground
                                  && string.Equals(run.FontFamily.Source, CodeFont, StringComparison.OrdinalIgnoreCase):
                    run.Background = Frozen(ground);
                    break;
            }
        }
    }

    /// <summary><paramref name="over"/> laid over <paramref name="under"/> at this strength, as one opaque colour.</summary>
    private static Color Mix(Color under, Color over, double amount)
    {
        byte Channel(byte u, byte o) => (byte)Math.Round(u + (o - u) * amount);
        return Color.FromRgb(Channel(under.R, over.R), Channel(under.G, over.G), Channel(under.B, over.B));
    }

    // --- Spell check ------------------------------------------------------

    private void SpellCheck_Click(object sender, RoutedEventArgs e)
    {
        _settings.NotesSpellCheck = !_settings.NotesSpellCheck;
        _settings.Save();
        ApplySpellCheck();
        Editor.Focus();
    }

    /// <summary>The switch onto the editor, and the button lit to match.</summary>
    private void ApplySpellCheck()
    {
        SpellCheck.SetIsEnabled(Editor, _settings.NotesSpellCheck);
        Ui.Lit.SetIsOn(SpellCheckButton, _settings.NotesSpellCheck);
    }

    /// <summary>
    /// Suggestions for a misspelt word under the mouse, over Cut, Copy and
    /// Paste. The editor's own menu is DeskMon's dark one, which has no
    /// suggestions in it - WPF only adds them to its stock menu - so without
    /// this the red line could be seen but not fixed from the mouse. True if
    /// the menu was opened.
    /// </summary>
    private bool ShowSpellingMenu(Point point)
    {
        if (!_settings.NotesSpellCheck
            || Editor.GetPositionFromPoint(point, snapToText: true) is not { } at
            || Editor.GetSpellingError(at) is not { } error)
            return false;

        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenu"),
            PlacementTarget = Editor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };

        // Five at most: past that they are rarely the word meant.
        var suggestions = error.Suggestions.Take(5).ToList();
        foreach (string word in suggestions)
        {
            var item = new MenuItem { Header = word, FontWeight = FontWeights.SemiBold };
            item.Click += (_, _) =>
            {
                error.Correct(word);
                MarkDirty();
            };
            menu.Items.Add(item);
        }
        if (suggestions.Count == 0)
            menu.Items.Add(new MenuItem { Header = "No suggestions", IsEnabled = false });

        var ignore = new MenuItem { Header = "Ignore this word" };
        ignore.Click += (_, _) => error.IgnoreAll();
        menu.Items.Add(ignore);

        menu.Items.Add(new Separator());
        foreach (var command in new[] { ApplicationCommands.Cut, ApplicationCommands.Copy, ApplicationCommands.Paste })
            menu.Items.Add(new MenuItem { Command = command, CommandTarget = Editor });

        menu.IsOpen = true;
        return true;
    }

    // --- Headings ---------------------------------------------------------
    //
    // RTF as WPF writes it has no notion of a heading, only of how text looks,
    // so a heading is a size and bold on the whole line. Sizes from the size
    // list, so the picker names them and they survive the RTF's half points.

    private const double Heading1Points = 18;
    private const double Heading2Points = 14;

    private void Heading1_Click(object sender, RoutedEventArgs e) => ToggleHeading(Heading1Points);
    private void Heading2_Click(object sender, RoutedEventArgs e) => ToggleHeading(Heading2Points);

    /// <summary>
    /// Makes every line the selection touches a heading of this size, or plain
    /// text again if they already are one - so the button is its own undo, as
    /// bold's is.
    ///
    /// Whole lines rather than the selection, because a heading is a line:
    /// the caret alone in it is enough. Set on the paragraph as well as on its
    /// text, so a heading line that is still empty starts typing at its size.
    /// </summary>
    private void ToggleHeading(double points)
    {
        Editor.Focus();

        var first = Editor.Selection.Start.Paragraph;
        var last = Editor.Selection.End.Paragraph;
        if (first is null || last is null)
            return;   // the caret is beside a picture or a table, not in a line

        var lines = new TextRange(first.ContentStart, last.ContentEnd);
        double size = points * DipsPerPoint;

        bool already = lines.GetPropertyValue(TextElement.FontSizeProperty) is double current
                       && Math.Abs(current - size) < 0.01
                       && lines.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight weight
                       && weight == FontWeights.Bold;

        double newSize = already ? DefaultTextSize : size;
        FontWeight newWeight = already ? FontWeights.Normal : FontWeights.Bold;

        // One undo step for the lot, not one per property per line.
        Editor.BeginChange();
        try
        {
            lines.ApplyPropertyValue(TextElement.FontSizeProperty, newSize);
            lines.ApplyPropertyValue(TextElement.FontWeightProperty, newWeight);

            // Stepped through by position, not by NextBlock: the lines can be
            // in different lists, and NextBlock from a line outside a list
            // walks on past it to the end of the document.
            for (Paragraph? line = first;
                 line is not null && line.ContentStart.CompareTo(last.ContentStart) <= 0;
                 line = line.ContentEnd.GetNextInsertionPosition(LogicalDirection.Forward)?.Paragraph)
            {
                line.FontSize = newSize;
                line.FontWeight = newWeight;
            }
        }
        finally
        {
            Editor.EndChange();
        }

        MarkDirty();
        SyncFontPickers();
        SyncFormatButtons();
    }

    /// <summary>
    /// Marks the notes unsaved when a command has changed their formatting.
    ///
    /// Without this, bold and italic were applied on screen and never written:
    /// nothing told the window anything had happened, so the autosave never
    /// started and <see cref="SaveNow"/> had nothing to do. It showed up as
    /// formatting that could be added but not removed - adding it was usually
    /// followed by typing, which did mark the document unsaved and carried the
    /// formatting to disk with it, while removing it on its own was lost.
    ///
    /// It fires before the command runs, so the odd no-op - Ctrl+I with nothing
    /// selected - also marks the notes unsaved. That costs one comparison in
    /// SaveNow and no write at all.
    /// </summary>
    private void OnEditorCommand(object sender, ExecutedRoutedEventArgs e)
    {
        if (!_loading && FormattingCommands.Contains(e.Command))
        {
            MarkDirty();

            // Ctrl+] and Ctrl+[ change the size without moving the caret, so no
            // SelectionChanged follows to update the pickers. Deferred because
            // this runs before the command does - and shared with the other
            // syncs asked for, so the selection is read once (see SyncSoon).
            SyncSoon();
        }
    }

    /// <summary>
    /// The notes differ from the file: say so and start the clock that writes
    /// them once you stop.
    /// </summary>
    private void MarkDirty()
    {
        _dirty = true;
        ShowStatus("Unsaved changes…");

        _autoSave.Stop();
        _autoSave.Start();
    }

    // --- Text colour ------------------------------------------------------
    //
    // Unlike the buttons above, there is no built-in command for colour, so the
    // selection's Foreground is set directly.

    /// <summary>
    /// Dresses the picker in this window's colours and wires Apply.
    ///
    /// The picker is a plain control with no theme of its own, so that it can
    /// be dropped into any of these windows; the window it lands in tells it
    /// what to look like.
    /// </summary>
    private void SetUpPicker()
    {
        ColorPopupPanel.Background = _theme.NotesBackground;
        ColorPopupPanel.BorderBrush = _theme.Border;

        Picker.ApplyTheme(_theme.NotesText, _theme.Border,
                          (Style)FindResource("DarkTextBox"),
                          (Style)FindResource("PanelButton"));

        // Applying the window's own text colour is how a colour is cleared:
        // that colour is stripped out again when the notes are saved, so text
        // in it is text with no colour of its own. See Notes/NotesRtf.cs.
        Picker.SetNormal(_theme.NotesTextColor, "Normal colour\nTakes the text back to the normal text colour.");

        Picker.Picked += colour =>
        {
            var brush = new SolidColorBrush(colour);
            brush.Freeze();
            ApplyColor(brush);

            // Closed on Apply: the colour is on the text, and leaving the
            // square hanging over the notes would just be in the way.
            ColorPopup.IsOpen = false;
        };
    }

    /// <summary>
    /// Opens the full picker, starting from the colour of the text the caret is
    /// in - so it continues from what is there instead of from an arbitrary
    /// default, and reopening it after a pick shows that pick.
    ///
    /// The selection is read before the popup opens. It survives either way,
    /// since a Popup takes no focus from the editor, but reading it first means
    /// the picker never depends on that staying true.
    /// </summary>
    private void MoreColors_Click(object sender, RoutedEventArgs e)
    {
        Picker.SetColor(SelectionColour());
        ColorPopup.IsOpen = true;
    }

    /// <summary>
    /// The colour of the selected text, or of the caret's position. Falls back
    /// to the window's normal text colour, which is also what a mixed selection
    /// reports - GetPropertyValue returns UnsetValue when the range has more
    /// than one colour in it.
    /// </summary>
    private Color SelectionColour()
    {
        try
        {
            object value = Editor.Selection.GetPropertyValue(TextElement.ForegroundProperty);
            if (value is SolidColorBrush brush)
                return brush.Color;
        }
        catch
        {
            // An empty or detached selection; the fallback is right anyway.
        }

        return _theme.NotesTextColor;
    }

    /// <summary>
    /// Colours the selection - or, with nothing selected, whatever you type
    /// next, which is how the bold and italic buttons behave as well.
    ///
    /// Marked unsaved here rather than left to TextChanged, for the same reason
    /// the formatting commands are: see <see cref="OnEditorCommand"/>. This is
    /// not a command, so the handler there never sees it.
    /// </summary>
    private void ApplyColor(Brush brush)
        => ApplyToSelection(TextElement.ForegroundProperty, brush);

    // --- Highlighter ------------------------------------------------------
    //
    // A background colour on the selection, like a marker pen. Opaque colours,
    // as RTF keeps no transparency: a see-through yellow would come back from
    // the file solid. Two sets, so the text stays readable on them - deep
    // tones under the light text of a dark theme, pale ones under the dark
    // text of a light theme. Highlights keep the colour they were made with
    // if the theme changes later; the file can only hold one.

    private static readonly (string Name, Color Dark, Color Light)[] HighlightColours =
    {
        ("Yellow", Color.FromRgb(0x6B, 0x5A, 0x10), Color.FromRgb(0xFF, 0xF3, 0xA3)),
        ("Green",  Color.FromRgb(0x1E, 0x56, 0x31), Color.FromRgb(0xC8, 0xF0, 0xC8)),
        ("Blue",   Color.FromRgb(0x1E, 0x41, 0x70), Color.FromRgb(0xCD, 0xE3, 0xFF)),
        ("Pink",   Color.FromRgb(0x6A, 0x20, 0x50), Color.FromRgb(0xFA, 0xD1, 0xEA)),
        ("Orange", Color.FromRgb(0x6E, 0x3A, 0x10), Color.FromRgb(0xFF, 0xDD, 0xB8)),
    };

    /// <summary>Which of <see cref="HighlightColours"/> Ctrl+Shift+H lays down: the last one picked, yellow to start.</summary>
    private int _highlight;

    private Color HighlightColour(int index)
        => _theme.IsLight ? HighlightColours[index].Light : HighlightColours[index].Dark;

    /// <summary>
    /// Makes the popup's swatches and paints the button's bar, in the set for
    /// the current theme. From ApplyTheme, so a switch to or from a light
    /// theme brings the other set.
    /// </summary>
    private void SetUpHighlighter()
    {
        HighlightPopupPanel.Background = _theme.NotesBackground;
        HighlightPopupPanel.BorderBrush = _theme.Border;
        HighlightBar.Background = Frozen(HighlightColour(_highlight));

        HighlightSwatches.Children.Clear();
        for (int i = 0; i < HighlightColours.Length; i++)
        {
            int index = i;   // the loop's own variable would be the last one by the time of a click
            var swatch = new Button
            {
                Style = (Style)FindResource("PanelButton"),
                ToolTip = HighlightColours[i].Name,
                Content = new Border
                {
                    Width = 16, Height = 16, CornerRadius = new CornerRadius(4),
                    Background = Frozen(HighlightColour(i)),
                    BorderBrush = _theme.Border, BorderThickness = new Thickness(1),
                },
            };
            swatch.Click += (_, _) =>
            {
                _highlight = index;
                HighlightBar.Background = Frozen(HighlightColour(index));
                ApplyHighlight(HighlightColour(index));
                HighlightPopup.IsOpen = false;
            };
            HighlightSwatches.Children.Add(swatch);
        }

        // None: a crossed-out square, the usual "no colour" sign.
        var none = new Button
        {
            Style = (Style)FindResource("PanelButton"),
            ToolTip = "None\nTakes the highlight off the selected text.",
            Margin = new Thickness(4, 0, 0, 0),
            Content = new Grid
            {
                Width = 16, Height = 16,
                Children =
                {
                    new Border { CornerRadius = new CornerRadius(4), BorderBrush = _theme.Border, BorderThickness = new Thickness(1) },
                    new System.Windows.Shapes.Line { X1 = 3, Y1 = 13, X2 = 13, Y2 = 3, Stroke = _theme.Warn, StrokeThickness = 1.4 },
                },
            },
        };
        none.Click += (_, _) =>
        {
            ApplyHighlight(null);
            HighlightPopup.IsOpen = false;
        };
        HighlightSwatches.Children.Add(none);
    }

    private static SolidColorBrush Frozen(Color colour)
    {
        var brush = new SolidColorBrush(colour);
        brush.Freeze();
        return brush;
    }

    private void Highlight_Click(object sender, RoutedEventArgs e) => HighlightPopup.IsOpen = true;

    /// <summary>
    /// Ctrl+Shift+H: the last colour on the selection - or off again, if the
    /// selection already has it, so the same key undoes a highlight the way
    /// Ctrl+B undoes bold.
    /// </summary>
    private void ToggleHighlight()
    {
        Color colour = HighlightColour(_highlight);
        bool has = Editor.Selection.GetPropertyValue(TextElement.BackgroundProperty) is SolidColorBrush brush
                   && brush.Color == colour;
        ApplyHighlight(has ? null : colour);
    }

    /// <summary>The colour behind the selection, or none - null clears it rather than painting it transparent.</summary>
    private void ApplyHighlight(Color? colour)
        => ApplyToSelection(TextElement.BackgroundProperty, colour is Color c ? Frozen(c) : null!);

    /// <summary>
    /// Formats the selection, or the text typed next if nothing is selected.
    /// Shared by colour, font and size, none of which is a command - so the
    /// notes are marked unsaved here rather than in <see cref="OnEditorCommand"/>.
    /// </summary>
    private void ApplyToSelection(DependencyProperty property, object value)
    {
        Editor.Focus();
        Editor.Selection.ApplyPropertyValue(property, value);

        MarkDirty();
        SyncFormatButtons();   // strikethrough and colour aren't commands, so the command hook doesn't see them
    }

    // --- Font and size ---------------------------------------------------
    //
    // Formatting on the text itself, saved in the RTF like bold or colour.
    // These replace the NotesFontFamily and NotesFontSize settings, which set
    // one font for every note and could not be varied within one.

    /// <summary>
    /// Fills the font list with what is installed here, so nothing offered can
    /// fail to render. A note written elsewhere in a font missing here still
    /// loads - WPF substitutes - and the picker shows blank for it.
    /// </summary>
    private void SetUpFontPickers()
    {
        FontPicker.ItemsSource = InstalledFonts.Names;
        SizePicker.ItemsSource = PointSizes;
    }

    private void FontPicker_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingFont || FontPicker.SelectedItem is not string name)
            return;

        ApplyToSelection(TextElement.FontFamilyProperty, new FontFamily(name));
    }

    private void SizePicker_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingFont || SizePicker.SelectedItem is not double points)
            return;

        ApplyToSelection(TextElement.FontSizeProperty, points * DipsPerPoint);
    }

    private void Editor_SelectionChanged(object sender, RoutedEventArgs e) => SyncSoon();

    /// <summary>A sync is queued and not yet run - see SyncSoon.</summary>
    private bool _syncQueued;

    /// <summary>
    /// The pickers and lit buttons brought up to date once, after the input
    /// at hand. Each sync reads the whole selection about nine times, and an
    /// arrow key asked twice - SelectionChanged and the command hook - so
    /// Shift+arrow over a long selection stuttered. However many ask in one
    /// go, one sync runs.
    /// </summary>
    private void SyncSoon()
    {
        if (_syncQueued)
            return;
        _syncQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _syncQueued = false;
            SyncFontPickers();
            SyncFormatButtons();
        }, DispatcherPriority.Input);
    }

    /// <summary>
    /// Lights every formatting button whose formatting is on where the cursor
    /// is - or across all of the selection - as a word processor does: there
    /// was no telling from the toolbar whether a click would turn something
    /// on or off. With nothing selected, it is what typing would give,
    /// including bold just switched on with Ctrl+B. A selection that is only
    /// partly bold reads as not bold, as clicking makes it all bold.
    ///
    /// The to-do button stays dark: it writes a new list rather than turning
    /// something on, and a ticked or unticked box in the notes is its own sign.
    /// </summary>
    private void SyncFormatButtons()
    {
        try
        {
            var selection = Editor.Selection;
            var decorations = selection.GetPropertyValue(Inline.TextDecorationsProperty) as TextDecorationCollection;
            bool bold = selection.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight weight
                        && weight.ToOpenTypeWeight() >= FontWeights.SemiBold.ToOpenTypeWeight();

            Ui.Lit.SetIsOn(BoldButton, bold);
            Ui.Lit.SetIsOn(ItalicButton, selection.GetPropertyValue(TextElement.FontStyleProperty) is FontStyle style
                                         && style != FontStyles.Normal);
            Ui.Lit.SetIsOn(UnderlineButton, decorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true);
            Ui.Lit.SetIsOn(StrikeButton, decorations?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true);

            // Headings by the same test ToggleHeading uses to take one off
            // again: the heading's size, and bold.
            double? size = selection.GetPropertyValue(TextElement.FontSizeProperty) is double dips ? dips : null;
            Ui.Lit.SetIsOn(Heading1Button, bold && size is double h1 && Math.Abs(h1 - Heading1Points * DipsPerPoint) < 0.01);
            Ui.Lit.SetIsOn(Heading2Button, bold && size is double h2 && Math.Abs(h2 - Heading2Points * DipsPerPoint) < 0.01);

            // One alignment lit for the paragraph; none when the selection
            // spans paragraphs aligned differently.
            var alignment = selection.GetPropertyValue(Paragraph.TextAlignmentProperty) as TextAlignment?;
            Ui.Lit.SetIsOn(AlignLeftButton, alignment is TextAlignment.Left or TextAlignment.Justify);
            Ui.Lit.SetIsOn(AlignCenterButton, alignment == TextAlignment.Center);
            Ui.Lit.SetIsOn(AlignRightButton, alignment == TextAlignment.Right);

            // The list the cursor's paragraph is in, by its marker: numbers,
            // or any of the bullet shapes.
            var marker = (selection.Start.Paragraph?.Parent as ListItem)?.Parent is List list ? list.MarkerStyle : (TextMarkerStyle?)null;
            Ui.Lit.SetIsOn(NumberingButton, marker is TextMarkerStyle.Decimal or TextMarkerStyle.LowerLatin or TextMarkerStyle.UpperLatin
                                                     or TextMarkerStyle.LowerRoman or TextMarkerStyle.UpperRoman);
            Ui.Lit.SetIsOn(BulletsButton, marker is TextMarkerStyle.Disc or TextMarkerStyle.Circle
                                                   or TextMarkerStyle.Square or TextMarkerStyle.Box);

            // Inside a link - at the cursor, or where the selection starts.
            Ui.Lit.SetIsOn(LinkButton, InLink(selection.Start));

            // Code by its font, a tip box by the line the cursor is in - the
            // same tests their buttons use to take them off again.
            Ui.Lit.SetIsOn(CodeButton, selection.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily family
                                       && string.Equals(family.Source, CodeFont, StringComparison.OrdinalIgnoreCase));
            Ui.Lit.SetIsOn(TipButton, selection.Start.Paragraph is { } line && IsTip(line));

            // Coloured: a text colour other than the notes' own. Its picture
            // is already a rainbow, so lit is the one sign that colour is on.
            Ui.Lit.SetIsOn(MoreColorsButton,
                selection.GetPropertyValue(TextElement.ForegroundProperty) is SolidColorBrush colour
                && Editor.Foreground is SolidColorBrush plain
                && colour.Color != plain.Color
                && !InLink(selection.Start));   // a link's own blue isn't a colour you chose
        }
        catch
        {
            // A selection caught mid document swap, as in SyncFontPickers; the next move corrects it.
        }
    }

    /// <summary>Whether <paramref name="at"/> is inside a link - walked up from the run it is in.</summary>
    private static bool InLink(TextPointer at)
    {
        for (var element = at.Parent as TextElement; element is not null; element = element.Parent as TextElement)
            if (element is Hyperlink)
                return true;
        return false;
    }

    /// <summary>
    /// Shows the font and size of the text at the caret, the way a word
    /// processor does - otherwise the pickers show whatever was picked last,
    /// which says nothing about the text you are in. Blank for a selection
    /// mixing several, since GetPropertyValue returns UnsetValue for those.
    ///
    /// Guarded so that following the caret is never taken for a pick: a pick
    /// would apply the font to the selection.
    /// </summary>
    private void SyncFontPickers()
    {
        _syncingFont = true;
        try
        {
            object family = Editor.Selection.GetPropertyValue(TextElement.FontFamilyProperty);
            FontPicker.SelectedItem = family is FontFamily font
                ? InstalledFonts.Find(font.Source)
                : null;

            object size = Editor.Selection.GetPropertyValue(TextElement.FontSizeProperty);
            SizePicker.SelectedIndex = size is double dips
                ? Array.FindIndex(PointSizes, p => Math.Abs(p * DipsPerPoint - dips) < 0.01)
                : -1;
        }
        catch
        {
            // A selection caught mid document swap; the next move corrects it.
        }
        finally
        {
            _syncingFont = false;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => HandleHeaderMouseDown(e);


    /// <summary>Hides rather than closes - see <see cref="OnClosing"/>.</summary>
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>The game whose notes are on screen.</summary>
    public string CurrentGame => _currentGame;

    // --- Pictures ---------------------------------------------------------
    //
    // What the pictures window needs from here. It shows the screenshots of
    // whichever game these notes are for, so it follows this window rather
    // than having a game picker of its own.

    /// <summary>The pictures button: the widget owns that window, so it is asked to open or close it.</summary>
    public event Action? PicturesRequested;

    /// <summary>
    /// Lights the pictures button while that window is on screen. Told by the
    /// widget, which owns the window - the button's own click only asks, so a
    /// window put away by its own ✕, or hidden with the notes, still unlights it.
    /// </summary>
    public void SetPicturesOpen(bool open) => PicturesButton.IsChecked = open;

    /// <summary>Other notes were loaded - the pictures window follows to that game's folder.</summary>
    public event Action? CurrentGameChanged;

    /// <summary>A screenshot was put in, so a pictures window that is open has one more to show.</summary>
    public event Action? PicturesChanged;

    private void Pictures_Click(object sender, RoutedEventArgs e) => PicturesRequested?.Invoke();

    // --- History ----------------------------------------------------------
    //
    // The copies NotesStore.Backup has always made, one before the first save
    // after each load, offered back. They were only reachable through
    // Explorer before, which nobody does mid-panic over lost notes.

    private void History_Click(object sender, RoutedEventArgs e) => HistoryPopup.IsOpen = true;

    /// <summary>Lists this note's copies, newest first, each with when it was taken and its size.</summary>
    private void HistoryPopup_Opened(object? sender, EventArgs e)
    {
        HistoryList.Children.Clear();
        var copies = _store.BackupsOf(_currentGame);

        HistoryHint.Text = copies.Count == 0
            ? "No copies yet. One is kept each time these notes are opened and then changed - the last 20."
            : "Click one to put it back. The notes as they are now are kept as a copy first, so this can be undone the same way.";

        // Unarmed on every opening, so a first click left from last time
        // can't turn the next one into a delete. Hidden with nothing to clear.
        _clearArmed = false;
        ClearHistoryButton.Content = "Clear history";
        ClearHistoryButton.ClearValue(ForegroundProperty);
        ClearHistoryButton.Visibility = copies.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        double small = Math.Max(9, UiTheme.PanelFontSize - 3);

        foreach (var copy in copies)
        {
            var line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            line.Children.Add(new TextBlock
            {
                Text = copy.Taken.ToString("ddd d MMM yyyy, HH:mm", CultureInfo.InvariantCulture),
                Foreground = _theme.NotesText,
                FontSize = small + 1,
            });

            // The size, because it is the one clue to what is in a copy
            // without opening it: a copy far smaller than its neighbours is
            // the one taken just after something was lost.
            var size = new TextBlock
            {
                // Invariant, so a Swedish Windows shows "1.5 MB" like every other number here.
                Text = copy.Bytes < 1024 * 1024
                    ? $"{Math.Max(1, copy.Bytes / 1024)} KB"
                    : (copy.Bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
                Foreground = _theme.Label,
                FontSize = small,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
            };
            Grid.SetColumn(size, 1);
            line.Children.Add(size);

            // Rows like the search results', so the popups behave alike.
            var row = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 4, 6, 4),
                Cursor = Cursors.Hand,
                Child = line,
            };
            row.MouseEnter += (_, _) => row.Background = _theme.Separator;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;

            var captured = copy;
            row.MouseLeftButtonUp += (_, _) => RestoreCopy(captured);

            HistoryList.Children.Add(row);
        }
    }

    /// <summary>Whether Clear history has had its first click - see ClearHistory_Click.</summary>
    private bool _clearArmed;

    /// <summary>
    /// Deletes every copy of this note in one go. Asks twice, the second
    /// time naming the count, like the sessions window's Delete all: the
    /// copies are what is left when notes go missing, and they don't come back.
    /// The popup closing disarms it - see HistoryPopup_Opened.
    /// </summary>
    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (!_clearArmed)
        {
            _clearArmed = true;
            int count = HistoryList.Children.Count;
            ClearHistoryButton.Content = $"Click again to delete {count} {(count == 1 ? "copy" : "copies")}";
            ClearHistoryButton.Foreground = _theme.Warn;
            return;
        }

        HistoryPopup.IsOpen = false;
        if (_store.DeleteBackups(_currentGame) is { } error)
        {
            ShowStatus("History not cleared: " + error, problem: true);
            return;
        }

        // A fresh copy before the next save, so the notes on screen are
        // still covered - clearing took the one made after this load.
        _backupBeforeWrite = true;
        ShowStatus("History cleared");
    }

    /// <summary>
    /// Puts a copy back as these notes and opens it.
    ///
    /// What is on screen is saved first, so the copy Restore takes of the file
    /// holds it - otherwise the last second of typing would be the one thing
    /// a restore could not be undone back to. If that save fails, nothing is
    /// restored.
    ///
    /// async void as the click handler it is: the Recycle Bin look runs on a
    /// worker, and everything that can throw is caught inside.
    /// </summary>
    private async void RestoreCopy(NotesStore.BackupCopy copy)
    {
        HistoryPopup.IsOpen = false;

        SaveNow();
        if (_dirty)
        {
            ShowStatus("Not restored - the notes on screen could not be saved first", problem: true);
            return;
        }

        string game = _currentGame;
        if (_store.Restore(game, copy.Path) is { } error)
        {
            ShowStatus("Restore failed: " + error, problem: true);
            return;
        }

        LoadGame(game);

        // The copy can show pictures deleted since; their files are put back
        // from the Recycle Bin, so the pictures window lists them again at full
        // size. Each from the folder its link names - usually this game's, but
        // one copied in from another game's notes lives in that one's. On a
        // worker: every entry in the bin is read, and a full bin is thousands.
        var shown = NotesPictures.FilePathsIn(Editor.Document);
        var byFolder = shown.Where(path => !File.Exists(path))
                            .GroupBy(path => Path.GetDirectoryName(path) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                            .Where(group => group.Key.Length > 0)
                            .Select(group => (Folder: group.Key, Names: group.Select(p => Path.GetFileName(p)).ToList()))
                            .ToList();
        var back = byFolder.Count == 0
            ? new List<string>()
            : await Task.Run(() => byFolder.SelectMany(group => RecycleBin.Restore(group.Folder, group.Names)).ToList());
        if (back.Count > 0)
            PicturesChanged?.Invoke();

        string pictures = back.Count switch
        {
            0 => "",
            1 => "  ·  1 picture back from the Recycle Bin",
            _ => $"  ·  {back.Count} pictures back from the Recycle Bin",
        };

        // Said rather than left to be noticed: a picture whose file is gone
        // from the Recycle Bin too shows in the notes, from their preview,
        // yet never in the pictures window - which read as the restore failing.
        int gone = shown.Count(path => !File.Exists(path));
        if (gone > 0)
        {
            string which = gone == 1 ? "1 picture's file is" : $"{gone} pictures' files are";
            ShowStatus($"Restored the copy from {When(copy.Taken)}{pictures}  ·  {which} gone for good - only the preview in the notes is left", problem: true);
            return;
        }
        ShowStatus($"Restored the copy from {When(copy.Taken)}{pictures}  ·  the notes before it are in HISTORY");
    }

    /// <summary>Where the open game's screenshots are kept.</summary>
    public string PictureFolder => _store.ScreenshotFolderFor(_currentGame);

    /// <summary>
    /// Every screenshot file name some notes still show: these notes as they
    /// are on screen - unsaved edits included - and every other game's as
    /// saved. A picture not in here is unused.
    ///
    /// Null when that can't be told. A blank editor standing in for notes that
    /// wouldn't read, or another game's notes that can't be opened, used to
    /// mean "shows no pictures" - and DELETE UNUSED then offered to bin every
    /// picture they do show.
    /// </summary>
    public HashSet<string>? PicturesInUse()
    {
        if (_unreadable || _loadFailed)
            return null;

        if (_store.ScreenshotNamesInNotes(exceptGame: _currentGame) is not { } others)
            return null;

        var names = NotesPictures.FileNamesIn(Editor.Document);
        names.UnionWith(others);
        return names;
    }

    /// <summary>
    /// Reads what <see cref="PicturesInUse"/> needs from the other notes, off
    /// the UI thread. The store keeps it until a file changes, so that call
    /// then finds it ready: done there, the first read of every note's RTF
    /// stalled the pictures window on the way in.
    /// </summary>
    public Task ReadPictureUseAsync()
    {
        string game = _currentGame;
        var store = _store;
        return GameArt.OwnThread(() => store.ScreenshotNamesInNotes(exceptGame: game));
    }

    /// <summary>
    /// How many screenshots these notes show - each one's preview is stored
    /// in the notes file, so this is what makes saving them slow. As on screen,
    /// unsaved edits included.
    /// </summary>
    public int PictureCountInNotes() => NotesPictures.FileNamesIn(Editor.Document).Count;

    /// <summary>Where the screenshots these notes show have their files, as on screen - for telling which have none left.</summary>
    public HashSet<string> PicturePathsInNotes() => NotesPictures.FilePathsIn(Editor.Document);

    /// <summary>
    /// Deletes a picture: its file to the Recycle Bin, then out of these notes
    /// if they show it - in that order, as the pictures window deletes, so a
    /// file Windows refuses leaves the notes as they were. The pictures window
    /// lists the change. Null when it went, else why not.
    /// </summary>
    public string? DeletePicture(string fullPath)
    {
        if (RecycleBin.Send(fullPath) is { } error)
            return error;

        RemovePicture(Path.GetFileName(fullPath));
        PicturesChanged?.Invoke();
        ShowStatus($"{Path.GetFileName(fullPath)} deleted - it is in the Recycle Bin");
        return null;
    }

    /// <summary>
    /// Takes a picture out of these notes - its file is being deleted - and
    /// saves straight away, rather than leaving the notes pointing at a file
    /// that is gone until the next autosave. One undo step, so Ctrl+Z brings
    /// the picture back (though not its full-size file, which is in the
    /// Recycle Bin).
    /// </summary>
    public bool RemovePicture(string fileName)
    {
        bool removed;
        Editor.BeginChange();
        try
        {
            removed = NotesPictures.Remove(Editor.Document, fileName);
        }
        finally
        {
            Editor.EndChange();
        }

        if (removed)
        {
            MarkDirty();

            // Queued: nothing here acts on the result, and DELETE UNUSED comes
            // through once per picture, each waiting on the disk in turn.
            SaveCore(background: true);
        }

        return removed;
    }

    /// <summary>
    /// Switches which game's notes are loaded, without showing the window.
    /// Used when a game exits: the notes go back to General, but a window that
    /// was closed must stay closed. Null or empty means the General notes.
    /// </summary>
    /// <param name="running">
    /// Whether <paramref name="gameName"/> is the game running - or, for none,
    /// that none is. False for a caller that only wants a game's notes on
    /// screen: a screenshot taken from the camera button with no game
    /// running goes into whichever notes are open, and passing that game
    /// along here put it under PLAYING NOW.
    /// </param>
    public void SwitchTo(string? gameName, bool running = true)
    {
        string game = string.IsNullOrWhiteSpace(gameName) ? NotesStore.GeneralNotes : gameName!;

        // The list's PLAYING NOW, from the callers that know what is running;
        // set before the load, whose list refresh shows it.
        string? wasPlaying = _playing;
        if (running)
            _playing = IsGeneral(game) ? null : game;

        // The same note again, on screen, playing the same game: nothing the
        // list shows has moved. Rebuilt anyway, each time cost a listing of
        // the folder on the UI thread and a read of every session log.
        if (!string.Equals(game, _currentGame, StringComparison.OrdinalIgnoreCase))
            LoadGame(game);   // saves what is on screen first
        else if (!IsOpen || !string.Equals(wasPlaying, _playing, StringComparison.OrdinalIgnoreCase))
            RefreshList();
    }

    /// <summary>
    /// Switches to a game's notes and makes sure the window is visible. Does not
    /// steal focus: during a game that would tab the player out of it.
    /// </summary>
    /// <param name="running">See SwitchTo: false when the game is only the notes wanted, not the one running.</param>
    public void ShowFor(string? gameName, bool running = true)
    {
        SwitchTo(gameName, running);

        Topmost = _settings.NotesAlwaysOnTop;

        if (!IsOpen)
            Show();
    }

    /// <summary>Brings the window forward, for when the user asked for it explicitly.</summary>
    public void ShowAndFocus(string? gameName)
    {
        ShowFor(gameName);

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Activate();
        Editor.Focus();
    }

    /// <summary>
    /// Each step of a load is logged past this. Well under Activity's usual
    /// 2 s: the stalls at a game's start and end were 2-3 s in all, and with
    /// the steps named this short, the next one in the log says which it was.
    /// </summary>
    private static readonly TimeSpan SlowLoadStep = TimeSpan.FromMilliseconds(300);

    /// <param name="mayRefuse">
    /// For a switch asked for here - the picker, a search result, NEW: when
    /// the notes on screen can be neither saved nor kept as a copy, they stay
    /// on screen and this returns false. A switch from a game starting or
    /// ending can't wait for that, so it goes ahead with the copy kept if
    /// it could be.
    /// </param>
    private bool LoadGame(string game, bool mayRefuse = false)
    {
        using (Activity.Begin("saving the notes before a switch", SlowLoadStep))
            SaveNow();   // never lose what is on screen

        // The save failed - the file held by another program, the disk full -
        // and the notes on screen are about to be replaced. They used to be
        // lost with it; kept as a copy, HISTORY can put them back.
        string? keptFor = null;
        if (_dirty && _saved is not null)
        {
            if (KeepUnsavedCopy())
            {
                keptFor = _currentGame;
            }
            else if (mayRefuse)
            {
                ShowStatus("Not switched - these notes couldn't be saved, or kept as a copy. Copy what you typed somewhere safe.",
                           problem: true);
                return false;
            }
        }

        // An armed delete was aimed at the note it named; a second click
        // after switching must not delete this one instead.
        DisarmDelete();

        // From here until the new notes are fully loaded, the editor does not
        // hold what is in _currentGame's file - so nothing may be written. A
        // null baseline is what SaveNow refuses on; it is set again below only
        // once the load has completed. Without this, a load that failed part
        // way would leave the previous game's baseline paired with this game.
        _saved = null;

        _loading = true;
        try
        {
            _currentGame = game;
            (string State, bool Problem) loaded;
            using (Activity.Begin("loading notes into the editor", SlowLoadStep))
                loaded = LoadInto(game);
            var (state, problem) = loaded;

            // To-do items written before they had their own layout get it now.
            // Before the baseline below, so this alone never rewrites the file:
            // it is saved the new way along with the next real edit.
            Checklist.TidyAll(Editor.Document);
            // After the load, not only from TextChanged: an empty note raises
            // none, and a note that couldn't be read is made read-only after
            // its blank document went in.
            ShowPlaceholder();
            // The new document's inset is read for the placeholder's place.
            FitTextColumn();

            // The baseline the next save compares against. Taken from the
            // document just loaded rather than from the file's own bytes,
            // because WPF's writer normalises what it reads - the file and a
            // round trip of it are the same notes but not the same bytes, and
            // comparing them would make every save rewrite the file.
            using (Activity.Begin("writing out the loaded notes to compare", SlowLoadStep))
                _saved = _unreadable ? null : Serialise();

            // Title is the taskbar entry, and names the game since nothing else
            // there does. The header names it too, large: with the drop-down
            // gone, it is what says whose notes these are.
            Title = $"Notes - {game}";
            TitleText.Text = game;
            FitTitle();   // a longer name may not fit where the last one did
            // General is only ever emptied, never removed, so the button says
            // what it will really do there rather than promising a delete.
            DeleteNoteButton.ToolTip = IsGeneral(game)
                ? "Clear General\nGeneral can't be deleted, only cleared. The old notes go to the Recycle Bin."
                : "Delete this note\nIt goes to the Recycle Bin.";
            using (Activity.Begin("listing the notes", SlowLoadStep))
                RefreshList();
            ShowLastSession();
            _dirty = false;
            ShowStatus(state, problem);

            // Said over the load's own message: it is the one thing to act on.
            if (keptFor is not null)
                ShowStatus($"{keptFor} couldn't be saved - what was on screen is kept in its HISTORY", problem: true);

            if (IsGeneral(game))
                _banner.Show(GameArt.Motif.Notepad);
            else
                _banner.ShowGame(game, _settings, _store.ScreenshotFolderFor(game), GameArt.Motif.Gamepad);
            CurrentGameChanged?.Invoke();
        }
        finally
        {
            // Swapping the document raises TextChanged again *after* this
            // method returns, which would mark freshly loaded notes as unsaved
            // and write the file straight back. Every such round trip re-runs
            // WPF's RTF serializer over the content, so hold the guard until
            // the queue has drained rather than clearing it here.
            _inputWhileLoading = false;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _loading = false;

                // Keys pressed before this ran are real edits, which input
                // priority let in ahead of it; clearing the flag for them
                // left that typing to wait for the next edit or a close.
                if (_inputWhileLoading)
                {
                    _inputWhileLoading = false;
                    MarkDirty();
                    return;
                }

                _dirty = false;
                _autoSave.Stop();
            }));
        }

        return true;
    }

    /// <summary>
    /// <see cref="ShowFor"/> with the game's notes file read on a worker
    /// first - for a game starting, where reading megabytes of notes with
    /// screenshots on the UI thread held up every window at the launch.
    /// The document itself is still built on the UI thread, as WPF needs.
    /// </summary>
    public async Task ShowForAsync(string? gameName)
    {
        string game = string.IsNullOrWhiteSpace(gameName) ? NotesStore.GeneralNotes : gameName!;
        if (!string.Equals(game, _currentGame, StringComparison.OrdinalIgnoreCase))
            await PreloadAsync(game);

        try
        {
            ShowFor(game);
        }
        finally
        {
            _preloaded = null;   // only ever for the one load it was read for
        }
    }

    /// <summary>
    /// <see cref="SwitchTo"/> with the file read on a worker first - for a game
    /// quitting, where General's screenshots read on the UI thread stalled the
    /// widget's tick. <paramref name="stillWanted"/> is asked after the read:
    /// another game can have started meanwhile, and its notes must not be
    /// switched away from. A closed window stays closed, as with SwitchTo.
    /// </summary>
    public async Task SwitchToAsync(string? gameName, Func<bool> stillWanted)
    {
        string game = string.IsNullOrWhiteSpace(gameName) ? NotesStore.GeneralNotes : gameName!;
        if (!string.Equals(game, _currentGame, StringComparison.OrdinalIgnoreCase))
            await PreloadAsync(game);

        try
        {
            if (stillWanted())
                SwitchTo(game);
        }
        finally
        {
            _preloaded = null;
        }
    }

    /// <summary>
    /// Reads a file ahead for LoadInto. One that can't be read is left for
    /// LoadInto to find out again: that is where it is handled and said.
    /// </summary>
    private async Task PreloadAsync(string game)
    {
        try
        {
            byte[]? rtf = await Task.Run(() => _store.LoadRtf(game));
            _preloaded = (game, rtf);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _preloaded = null;
        }
    }

    /// <summary>
    /// The notes on screen as a copy in the backups, for when they couldn't
    /// be saved over their file. False if that failed too.
    /// </summary>
    private bool KeepUnsavedCopy()
    {
        try
        {
            return _store.KeepCopy(_currentGame, Serialise()) is null;
        }
        catch
        {
            return false;   // the document itself can't be written out
        }
    }

    /// <summary>
    /// Puts a game's notes in the editor. Prefers the .rtf; falls back to a
    /// plain .txt from before formatting existed, which is imported as text and
    /// written back as .rtf on the next save. The .txt is left alone.
    /// Returns what the status line should say, and whether that is a problem.
    /// </summary>
    private (string Status, bool Problem) LoadInto(string game)
    {
        var document = new FlowDocument();
        Editor.Document = document;
        ApplyDocumentDefaults(document);
        // A new document raises no TextChanged, and an empty note loads none.
        QueueWordCount();

        // Nothing to protect until shown otherwise: a new game has no file, and
        // a .txt import is never written over (its .rtf is a new file).
        _backupBeforeWrite = false;
        _unreadable = false;
        _loadFailed = false;
        Editor.IsReadOnly = false;

        // Read ahead on a worker when this load came from ShowForAsync.
        byte[]? rtf;
        try
        {
            rtf = _preloaded is { } ahead && string.Equals(ahead.Game, game, StringComparison.OrdinalIgnoreCase)
                ? ahead.Rtf
                : _store.LoadRtf(game);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not "new notes": the file is there, and the blank document on
            // screen must never be taken for it - see _unreadable.
            _unreadable = true;
            Editor.IsReadOnly = true;
            _onDisk = null;
            return ("Could not read these notes - another program may be holding the file. Close it and click back here; nothing is saved until then", true);
        }

        _onDisk = rtf is { Length: > 0 } ? rtf : null;
        if (rtf is { Length: > 0 })
        {
            try
            {
                using var stream = new MemoryStream(rtf);
                Contents.Load(stream, DataFormats.Rtf);
                // Highlights onto the text, where the editor can take them
                // off again - see NotesRtf.HighlightsOntoText.
                NotesRtf.HighlightsOntoText(document);
                FromOldDefaultSize(document);
                FromOldDefaultFont(document);
                DecorationsOntoText(document);
                // Tip boxes and dividers come back as plain borders, the
                // divider's black - dressed again. Before the baseline is
                // taken, so this alone never rewrites the file.
                DressBlocks(document);
                MoveCaretToEnd();
                _pictures.FitSoon();

                // An empty file is not worth a copy - and copying it would
                // fill the backups with blanks that push the good ones out.
                // Pictures count: notes that are only screenshots are worth a copy too.
                _backupBeforeWrite = !string.IsNullOrWhiteSpace(Contents.Text) || NotesPictures.HasAny(document);
                return (LoadedText(game), false);
            }
            catch
            {
                // Corrupt or truncated file: fall through rather than wiping
                // it - and back it up before anything is written over it,
                // since a file that cannot be read here might still be
                // recoverable elsewhere.
                _backupBeforeWrite = true;
                _loadFailed = true;
                return ("Could not read the notes file - a copy is kept before anything is saved over it", true);
            }
        }

        string? legacy = _store.LoadLegacyText(game);
        if (!string.IsNullOrEmpty(legacy))
        {
            Contents.Text = legacy;
            MoveCaretToEnd();
            return ("Imported successfully from the old .txt  ·  saved as .rtf with your next change", false);
        }

        return ("New notes  ·  nothing saved yet", false);
    }

    /// <summary>The whole document as one range, for loading and saving.</summary>
    private TextRange Contents
        => new(Editor.Document.ContentStart, Editor.Document.ContentEnd);

    private void MoveCaretToEnd() => Editor.CaretPosition = Editor.Document.ContentEnd;

    private void ApplyDocumentDefaults(FlowDocument document)
    {
        document.Background = Brushes.Transparent;
        document.Foreground = _theme.NotesText;
        // Only what text with no font of its own starts as - anything picked
        // on the toolbar is saved on the text and wins over this.
        document.FontFamily = new FontFamily(NotesFontFamily);
        document.FontSize = DefaultTextSize;
        document.PagePadding = new Thickness(0, 2, 0, 2);
        // On the document, so every paragraph and list takes it without
        // carrying it: the RTF writer puts it in the file as "at least
        // 15 pt" (other editors show the same spacing), but reading it back
        // leaves no value on the paragraphs, so a change here still reaches
        // every old note.
        document.LineHeight = TextLineHeight;
    }

    /// <summary>
    /// Keeps the text column no wider than the Text width setting, in the
    /// middle of the page. Past that, on a wide window, lines ran edge to
    /// edge and the eye lost its place going back to the start of the next
    /// one. Screenshots follow the column, so they top out at it too. Public
    /// for MainWindow, which calls it as the setting is dragged. Through the editor's padding, not the
    /// document's PagePadding: RichTextBox forces that back to 5,0,5,0
    /// whatever is set (which is also why the one set above never shows).
    /// The padding sits inside the scroll area, so the scrollbar stays at
    /// the page's edge and the pictures, sized to the viewport, fit the
    /// column by themselves.
    ///
    /// From the editor's whole width, scrollbar included, so the scrollbar
    /// coming or going can't change the column, rewrap the notes and bring
    /// it back the other way.
    /// </summary>
    public void FitTextColumn()
    {
        // 0 is no limit: the column as wide as the page, as before 1.82.
        double limit = _settings.NotesTextWidth;
        double side = limit <= 0 ? 0
            : Math.Max(0, Math.Floor((Editor.ActualWidth - Math.Max(MinTextColumn, limit)) / 2));
        var padding = new Thickness(side, 2, side, 2);
        if (Editor.Padding != padding)
            Editor.Padding = padding;

        // Where the first character is drawn: the padding plus the inset the
        // editor keeps the document at, read rather than assumed.
        var inset = Editor.Document.PagePadding;
        EditorPlaceholder.Margin = new Thickness(side + inset.Left, padding.Top + inset.Top, 0, 0);
    }

    private void Editor_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            FitTextColumn();
    }

    /// <summary>
    /// "Write your notes here…" while a note is empty and can be written in.
    /// Not on one that couldn't be read: that page is blank because the file
    /// is held, and an invitation to write would be wrong there.
    /// </summary>
    private void ShowPlaceholder()
    {
        EditorPlaceholder.Visibility = !Editor.IsReadOnly && IsBlank(Editor.Document)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Nothing at all in the note: a single paragraph without text. Checked
    /// on the blocks rather than by counting words, which waits for a pause
    /// in typing - the hint has to go with the first key. Anything else, a
    /// space, an empty bullet or a to-do box, is something written and hides it.
    /// </summary>
    private static bool IsBlank(FlowDocument document)
        => document.Blocks.Count == 0
        || document.Blocks.Count == 1
           && document.Blocks.FirstBlock is Paragraph paragraph
           && paragraph.Inlines.All(inline => inline is Run { Text.Length: 0 });

    /// <summary>
    /// The page's rim in the accent while the notes have the cursor, clear
    /// otherwise, faded over a short moment. Without it, nothing showed
    /// whether a key would land in the notes or somewhere else, and in a
    /// window over a game that is easy to lose. Faded to the accent at no
    /// strength rather than to plain transparent, which is black at no
    /// strength and would pass through grey on the way.
    /// </summary>
    private void FitPageRim(bool animate)
    {
        if (_pageRim is null)
            return;
        var lit = _theme.AccentColor;
        var target = Editor.IsKeyboardFocusWithin
            ? Color.FromArgb(0x70, lit.R, lit.G, lit.B)
            : Color.FromArgb(0, lit.R, lit.G, lit.B);
        if (animate)
        {
            _pageRim.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(target, TimeSpan.FromMilliseconds(150)));
        }
        else
        {
            _pageRim.BeginAnimation(SolidColorBrush.ColorProperty, null);
            _pageRim.Color = target;
        }
    }

    /// <summary>The page's rim - see FitPageRim. Made with the theme, and not frozen, so it can fade.</summary>
    private SolidColorBrush? _pageRim;

    private void Editor_FocusWithinChanged(object sender, DependencyPropertyChangedEventArgs e)
        => FitPageRim(animate: true);

    /// <summary>
    /// The notes' own font, not the windows' Calibri (UiTheme.PanelFontFamily):
    /// Calibri's bold is barely heavier than its regular at the notes' size,
    /// so bold text hardly stood out, and WPF can't draw it any thicker.
    /// Segoe UI's bold is clearly heavier.
    /// </summary>
    private const string NotesFontFamily = "Segoe UI";

    /// <summary>The notes' default before <see cref="NotesFontFamily"/> - see FromOldDefaultFont.</summary>
    private const string OldNotesFontFamily = "Calibri";

    /// <summary>
    /// Brings text in Calibri, the notes' old default font, over to the new
    /// one - the size's story again (FromOldDefaultSize): the RTF writer
    /// records the font of every run, so all text written before carries
    /// Calibri in the file and would keep its weak bold. Calibri picked on
    /// purpose can't be told from the default and goes over too; any other
    /// font picked stays. Done as the notes load, before the baseline, so
    /// opening them writes nothing; the file follows with the next edit.
    /// </summary>
    private static void FromOldDefaultFont(DependencyObject node)
    {
        if (node is TextElement element
            && element.ReadLocalValue(TextElement.FontFamilyProperty) is FontFamily font
            && string.Equals(font.Source, OldNotesFontFamily, StringComparison.OrdinalIgnoreCase))
        {
            element.FontFamily = new FontFamily(NotesFontFamily);
        }

        foreach (object child in LogicalTreeHelper.GetChildren(node))
            if (child is TextElement or FlowDocument)
                FromOldDefaultFont((DependencyObject)child);
    }

    /// <summary>
    /// Brings text at the old default size, 10.5 pt, down to the new one.
    ///
    /// The RTF writer records the size of every run, the default included, so
    /// text written before the default changed carries 10.5 in the file - and
    /// would go on showing it, with a blank in the size list now that 10.5 is
    /// not in it. Only that exact size is changed: anything picked on purpose
    /// stays as it was.
    ///
    /// Done as the notes load, before the baseline SaveNow compares against
    /// is taken, so opening notes still writes nothing: the file takes the
    /// new size the next time the notes are actually changed.
    /// </summary>
    private static void FromOldDefaultSize(DependencyObject node)
    {
        if (node is TextElement element
            && element.ReadLocalValue(TextElement.FontSizeProperty) is double size
            && Math.Abs(size - OldDefaultTextSize) < 0.01)
        {
            element.FontSize = DefaultTextSize;
        }

        foreach (object child in LogicalTreeHelper.GetChildren(node))
            if (child is TextElement or FlowDocument)
                FromOldDefaultSize((DependencyObject)child);
    }

    /// <summary>
    /// Moves underline and strikethrough set on a paragraph or a span down
    /// onto the runs of text inside it.
    ///
    /// WPF's RTF reader often puts them on a span around the text, and unlike
    /// bold they are not passed down: the text is drawn underlined, but the
    /// selection - which reads the run itself - says it isn't. So U stayed
    /// dark on underlined text, and its first click "added" an underline that
    /// was already there and changed nothing; only the second took it off.
    /// On the runs, the toolbar and the buttons see what is on screen.
    ///
    /// Links are left alone: their underline is the link's own look, and
    /// InLink tells them apart. Done as the notes load, like
    /// FromOldDefaultSize, so opening notes still writes nothing - the text
    /// looks the same, and the RTF writes it out the same.
    /// </summary>
    private static void DecorationsOntoText(DependencyObject node, TextDecorationCollection? above = null)
    {
        if (node is Hyperlink)
            return;

        if (node is Run run)
        {
            if (above is { Count: > 0 })
                run.TextDecorations = Merged(run.ReadLocalValue(Inline.TextDecorationsProperty) as TextDecorationCollection, above);
            return;
        }

        // Paragraph and Inline share the one property, so one read covers both.
        if (node is Paragraph or Span
            && node.ReadLocalValue(Inline.TextDecorationsProperty) is TextDecorationCollection own && own.Count > 0)
        {
            above = Merged(above, own);
            node.ClearValue(Inline.TextDecorationsProperty);
        }

        foreach (object child in LogicalTreeHelper.GetChildren(node))
            if (child is TextElement or FlowDocument)
                DecorationsOntoText((DependencyObject)child, above);
    }

    /// <summary>Both sets, each kind of line once - underline twice would be drawn twice.</summary>
    private static TextDecorationCollection Merged(TextDecorationCollection? first, TextDecorationCollection second)
    {
        var merged = new TextDecorationCollection(first ?? []);
        foreach (var decoration in second)
            if (!merged.Any(d => d.Location == decoration.Location))
                merged.Add(decoration);
        merged.Freeze();
        return merged;
    }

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
        NoteDetail.Foreground = playing ? _theme.Normal : _theme.Header;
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

    // --- What the status line says ------------------------------------------
    //
    // Every message says plainly whether what was just done worked - "Loaded
    // successfully", "Saved successfully" - and what the notes are like now.
    // The time of the last save comes after it, because notes outlive the
    // session they were written in: opening month-old notes says how old they
    // are, which is the first thing worth knowing about them.

    /// <summary>Opened from their file: "Loaded successfully · Last saved: 19 Oct 2026 at 02:52:03".</summary>
    private string LoadedText(string game)
        => _store.LastSaved(game) is DateTime when
            ? $"Loaded successfully  ·  Last saved: {When(when)}"
            : "Loaded successfully";

    /// <summary>Just written: "Saved successfully · 20 Oct 2026 at 01:14:07".</summary>
    private static string SavedNowText() => $"Saved successfully  ·  {When(DateTime.Now)}";

    /// <summary>
    /// How the open notes stand when nothing in particular just happened:
    /// typing not yet saved, everything saved and when, or never saved at all.
    /// For putting the line back after a message that has stopped being true.
    /// </summary>
    private string RestingText()
    {
        if (_dirty)
            return "Unsaved changes…";

        return _store.LastSaved(_currentGame) is DateTime when
            ? $"All changes saved  ·  Last saved: {When(when)}"
            : "New notes  ·  nothing saved yet";
    }

    /// <summary>
    /// "19 Oct 2026 at 02:52:03". Always with the day, since a window left
    /// open overnight would otherwise show yesterday's save as today's. Always
    /// with the year too: without it a note saved last December read as if
    /// it were this year's, and "at" rather than a comma so the date and the
    /// time don't run together.
    /// </summary>
    private static string When(DateTime when)
        => when.ToString("d MMM yyyy 'at' HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>The message is about something that went wrong - drawn in the warning colour.</summary>
    private bool _statusProblem;

    /// <summary>
    /// What happened, then the file it happened to, with its whole path - so
    /// the line says where the notes were saved, not just what they are called.
    /// A <paramref name="problem"/> - a failed save, a file that couldn't be
    /// read, a delete waiting for its second click - is drawn in the warning
    /// colour, so it can't be read past as one more "saved" message.
    /// </summary>
    private void ShowStatus(string state, bool problem = false)
    {
        // Typing calls this on every keystroke with the same "Unsaved changes…",
        // and refitting the line measures the path over and over. Only for the
        // same notes, though: two notes can share a message and not a path.
        if (state == _statusState && problem == _statusProblem && _currentGame == _statusGame)
            return;

        _statusState = state;
        _statusProblem = problem;
        _statusGame = _currentGame;
        FitStatus();
    }

    /// <summary>The notes the status line was last written for - see <see cref="ShowStatus"/>.</summary>
    private string? _statusGame;

    /// <summary>The label before every message.</summary>
    private const string StatusLabel = "Status:  ";

    /// <summary>The status cards' accent rim, kept so a cleared problem can put it back - see ApplyTheme.</summary>
    private Brush? _pillRim;

    /// <summary>
    /// The word count in full ("412 words · 2 min read") and short ("412
    /// words"), with the card's fixed width for each - see ShowWordCount and
    /// ApplyTheme. FitStatus picks the short one on a narrow window.
    /// </summary>
    private string _wordsFull = "", _wordsShort = "";
    private double _wordsFullWidth, _wordsShortWidth;

    /// <summary>
    /// Writes the status line at the width it has: the state, then the path
    /// on its button in whatever room is left. The full path used to be cut
    /// off at the end, which loses the file name - the one part worth reading
    /// - so folders are dropped from the middle instead, after the drive:
    /// <c>E:\…\app\notes\The Witcher 3.rtf</c>. The whole path is on hover
    /// either way.
    /// </summary>
    private void FitStatus()
    {
        string path = _store.PathFor(_currentGame);
        PathButton.ToolTip = path + "\nShow it in Explorer.";

        // "Status:" in the label grey, the message in the notes' own text
        // colour - or the warning colour when something went wrong. A step
        // brighter each than they were: in the header grey and label grey the
        // line was hard to read at a glance.
        // Written by a helper: a narrow line writes it again without the label.
        void WriteState(bool label)
        {
            StatusText.Inlines.Clear();
            // Spelt out: this window has a Run method of its own, for the toolbar.
            if (label)
                StatusText.Inlines.Add(new System.Windows.Documents.Run(StatusLabel) { Foreground = _theme.Label });
            StatusText.Inlines.Add(new System.Windows.Documents.Run(_statusState)
            {
                Foreground = _statusProblem ? _theme.Warn : _theme.NotesText,
            });
        }
        WriteState(label: true);
        // The whole message on hover, since a narrow line trims it.
        StatusPill.ToolTip = string.IsNullOrEmpty(_statusState) ? null : _statusState;
        // The dot says the same as the text's colour, readable without reading.
        StatusDot.Fill = _statusProblem ? _theme.Warn : _theme.Normal;
        // A problem rims the card in the warning colour too, so it stands out
        // from the calm accent rims beside it. Null before the first theme.
        StatusPill.BorderBrush = _statusProblem ? _theme.Warn : _pillRim;

        // The word count in full to start with; shortened below if need be.
        bool hasWords = _wordsFull.Length > 0;
        WordCountText.Text = _wordsFull;
        WordCountPill.MinWidth = _wordsFullWidth;
        WordCountPill.ToolTip = null;

        // The cards measured whole - margins, padding, rim and all - rather
        // than worked out from their strings, which came out a few pixels
        // short and cut the last letters off ("1 min reac"). Measured, not
        // read from ActualWidth: the text was only just set, and the layout
        // hasn't caught up with it yet.
        static double Measured(FrameworkElement e)
        {
            e.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return e.DesiredSize.Width;
        }

        // The path card's width with the folder alone - what it shrinks to
        // last - so the path itself gets what is left after that.
        PathText.Visibility = Visibility.Collapsed;
        double pathIcon = Measured(PathPill);
        double status = Measured(StatusPill);
        double words = hasWords ? Measured(WordCountPill) : 0;
        double avail = StatusBar.ActualWidth;
        double room = avail - status - words - pathIcon;

        string root = Path.GetPathRoot(path) ?? "";
        string[] folders = (Path.GetDirectoryName(path) ?? "")[root.Length..]
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        string file = Path.GetFileName(path);

        // Not laid out yet: the full path, and SizeChanged fits it once it is.
        string text = path;
        bool laidOut = StatusBar.ActualWidth > 0;
        for (int drop = 1; laidOut && drop <= folders.Length && Width(text, PathText) > room; drop++)
            text = root + "…" + Path.DirectorySeparatorChar
                 + string.Concat(folders.Skip(drop).Select(f => f + Path.DirectorySeparatorChar)) + file;

        PathText.Text = text;

        // Narrowed step by step, the least useful part first, so every card
        // stays on the line: the path when not even its file name fits (the
        // folder still opens it, the path is on hover), then the "Status:"
        // label the dot already stands for, then the reading time. What is
        // still too wide after that is the state's own text, which its star
        // column trims to "…" - see the XAML.
        bool pathFits = !laidOut || Width(text, PathText) <= room;
        PathText.Visibility = pathFits ? Visibility.Visible : Visibility.Collapsed;
        if (laidOut && !pathFits)
        {
            if (status + words + pathIcon > avail)
            {
                WriteState(label: false);
                status = Measured(StatusPill);
            }
            if (hasWords && status + words + pathIcon > avail)
            {
                WordCountText.Text = _wordsShort;
                WordCountPill.MinWidth = _wordsShortWidth;
                WordCountPill.ToolTip = _wordsFull;   // the reading time on hover
            }
        }

        static double Width(string s, TextBlock font) => new FormattedText(
            s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(font.FontFamily, font.FontStyle, font.FontWeight, font.FontStretch),
            font.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(font).PixelsPerDip).Width;
    }

    private void PathButton_Click(object sender, RoutedEventArgs e) => RevealNotesFile();

    /// <summary>
    /// Opens the notes folder with the open note's file selected - or just the
    /// folder, for notes that have not been written to disk yet.
    /// </summary>
    private void RevealNotesFile()
    {
        string path = _store.PathFor(_currentGame);
        string args = File.Exists(path)
            ? $"/select,\"{path}\""
            : $"\"{Path.GetDirectoryName(path)}\"";
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch { /* nothing useful to do */ }
    }

    // --- Checkboxes and links in the editor --------------------------------

    /// <summary>
    /// A click on an item's box ticks it rather than moving the caret; a
    /// Ctrl+click on a link opens it. Everything else is an ordinary click.
    /// </summary>
    private void Editor_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var point = e.GetPosition(Editor);

        if (Checklist.BoxAt(Editor, point) is { } item)
        {
            Checklist.Toggle(Editor, item);
            MarkDirty();
            e.Handled = true;
            return;
        }

        // A picture opens on a plain click: there is no text inside it to put
        // a caret in, so the click has nothing else to mean - except on its
        // bin, which asks DELETE? on the first click and deletes on the second.
        if (PictureLinkAt(point) is { } picture)
        {
            e.Handled = true;

            if (ImageIn(picture) is { } image && _pictures.IsOnBin(image, point)
                && picture.NavigateUri is { } uri && NotesPictures.LocalPictureFile(uri) is { } file)
            {
                if (!_pictures.IsArmed(image))
                {
                    _pictures.Arm(image);
                    return;
                }

                _pictures.Disarm();
                if (DeletePicture(file) is { } error)
                    ShowStatus($"Couldn't delete the picture: {error}", problem: true);
                return;
            }

            _pictures.Disarm();   // a click on the picture itself lets an armed bin go
            OpenLink(picture);
            return;
        }

        // Ctrl, as in Word: a plain click has to stay free to put the caret
        // inside the link, or its text could never be edited.
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && LinkAt(point) is { } link)
        {
            OpenLink(link);
            e.Handled = true;
        }
    }

    private bool _handCursor;

    /// <summary>
    /// A hand over anything clickable, so the boxes and links say they are -
    /// and over a picture, its outline lit as in the pictures window.
    /// </summary>
    private void Editor_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        var point = e.GetPosition(Editor);
        var picture = PictureLinkAt(point);
        var image = picture is null ? null : ImageIn(picture);
        _pictures.Hover(image);
        _pictures.IsOnBin(image, point, hover: true);   // the bin's plate lit while pointed at

        bool hand = Checklist.BoxAt(Editor, point) is not null
                    || picture is not null
                    || (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && LinkAt(point) is not null);

        if (hand == _handCursor)
            return;   // set only on a change: this runs for every pixel the mouse moves

        _handCursor = hand;
        if (hand)
            Editor.Cursor = Cursors.Hand;
        else
            Editor.ClearValue(CursorProperty);   // back to the editor's own I-beam
    }

    /// <summary>
    /// Enter continues a checklist; Ctrl+Enter ticks the item the caret is in,
    /// for ticking things off without reaching for the mouse.
    /// </summary>
    private void Editor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Ctrl+K, as in Word and most editors, so a link doesn't need the mouse.
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            LinkPopup.IsOpen = true;
            e.Handled = true;
            return;
        }

        // Ctrl+Shift like the two list shortcuts, since the to-do list sits next
        // to them; T and C because plain Ctrl+T/C are taken or expected elsewhere.
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (e.Key == Key.T)
            {
                TodoPopup.IsOpen = true;
                e.Handled = true;
                return;
            }
            if (e.Key == Key.C)
            {
                // Through the click handler so the picker starts on the selection's colour.
                MoreColors_Click(MoreColorsButton, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            // H for highlight, beside C for colour.
            if (e.Key == Key.H)
            {
                ToggleHighlight();
                e.Handled = true;
                return;
            }
        }

        // Ctrl+Space, as in Word. Ahead of the editor, whose own Ctrl+Space
        // reset would take links - and so screenshots - out with it.
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ClearFormatting();
            e.Handled = true;
            return;
        }

        // Tab indents where a tab character would be no use: a list item
        // (down a level), or several lines selected (which Tab would replace
        // with a tab). Shift+Tab undoes either, and outdents an indented
        // line. A plain Tab in a line of text is still a tab. To-do items are
        // left out: their indent is their layout, and Checklist puts it back.
        if (e.Key == Key.Tab && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift
            && Editor.Selection.Start.Paragraph is { } tabbed
            && !Checklist.IsItem(tabbed, out _, out _, out _))
        {
            bool shift = Keyboard.Modifiers == ModifierKeys.Shift;
            bool inList = tabbed.Parent is ListItem;

            // A whole-line selection - a triple-click, or Shift+Down from the
            // start of a line - ends at the start of the next line, which made
            // that line count as selected too: Tab indented two lines. The
            // selection is drawn back to the end of the last line really in
            // it, and still counts as lines rather than text, so Tab indents
            // the one line instead of replacing it with a tab.
            bool wholeLines = false;
            var selection = Editor.Selection;
            if (!selection.IsEmpty
                && selection.End.Paragraph is { } after && after != tabbed
                && selection.End.CompareTo(after.ContentStart) <= 0
                && selection.End.GetNextInsertionPosition(LogicalDirection.Backward) is { } lineEnd)
            {
                selection.Select(selection.Start, lineEnd);
                wholeLines = true;
            }

            bool severalLines = wholeLines || selection.End.Paragraph is { } end && end != tabbed;
            if (inList || severalLines || shift && tabbed.Margin.Left > 0)
            {
                Run(shift ? EditingCommands.DecreaseIndentation : EditingCommands.IncreaseIndentation);
                e.Handled = true;
                return;
            }
        }

        if (e.Key != Key.Enter)
            return;

        if (Keyboard.Modifiers == ModifierKeys.None && Checklist.HandleEnter(Editor))
        {
            MarkDirty();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control
                 && Editor.CaretPosition.Paragraph is { } paragraph
                 && Checklist.IsItem(paragraph, out _, out _, out _))
        {
            Checklist.Toggle(Editor, paragraph);
            MarkDirty();
            e.Handled = true;
        }
    }

    private Hyperlink? LinkAt(Point point) => LinkAt(point, pictureOnly: false);

    /// <summary>
    /// A link whose content at this point is a picture - a screenshot's
    /// preview. Found through the text position, not by hit-testing the
    /// Image: pictures inside an editable RichTextBox take no mouse input of
    /// their own. Tested: the position over any part of the picture leads
    /// up through its InlineUIContainer to the Hyperlink, and a point in the
    /// empty space beside it finds nothing.
    /// </summary>
    private Hyperlink? PictureLinkAt(Point point) => LinkAt(point, pictureOnly: true);

    /// <summary>The picture a picture's link is wrapped round.</summary>
    private static Image? ImageIn(Hyperlink link) => (link.Inlines.FirstInline as InlineUIContainer)?.Child as Image;

    private Hyperlink? LinkAt(Point point, bool pictureOnly)
    {
        DependencyObject? node = Editor.GetPositionFromPoint(point, snapToText: false)?.Parent;
        bool overPicture = false;

        while (node is TextElement element)
        {
            if (element is InlineUIContainer container)
            {
                // The text position covers the picture's whole box, and that
                // box includes the space NotesPictures puts round it - above,
                // below, and the strip to its left that centres it. Without
                // this, a click in that empty space opened the picture too.
                if (container.Child is not FrameworkElement picture || !IsOver(picture, point))
                    return null;

                overPicture = true;
            }

            if (element is Hyperlink link)
                return !pictureOnly || overPicture ? link : null;

            node = element.Parent;
        }

        return null;
    }

    /// <summary>Whether the point, in the editor's coordinates, is on the picture itself - not its margin.</summary>
    private bool IsOver(FrameworkElement picture, Point point)
    {
        try
        {
            var bounds = picture.TransformToAncestor(Editor)
                                .TransformBounds(new Rect(picture.RenderSize));
            return bounds.Contains(point);
        }
        catch (InvalidOperationException)
        {
            return false;   // not in the editor's visual tree - nothing on screen to click
        }
    }

    /// <summary>
    /// Opens a link: a screenshot's full-size file, or a web page. Nothing
    /// else - a link pasted in from elsewhere could point at a program, and a
    /// click in a notepad should never run one.
    /// </summary>
    private void OpenLink(Hyperlink link)
    {
        if (link.NavigateUri is not { IsAbsoluteUri: true } uri)
            return;

        try
        {
            if (uri.IsFile)
            {
                // A picture on this PC only - see LocalPictureFile for why a
                // network one is never opened.
                if (NotesPictures.LocalPictureFile(uri) is not { } path)
                {
                    ShowStatus("Not opened - only .png and .jpg pictures on this PC open from the notes, not files on a network share", problem: true);
                    return;
                }

                // In DeskMon's own viewer - which says so itself if the file
                // has been moved or deleted. "Open in Photos app" on the
                // right-click menu still goes to Windows'.
                ViewPicture(path, markUp: false);
            }
            else if (uri.Scheme is "http" or "https")
            {
                WebLink.Open(uri.AbsoluteUri);
            }
        }
        catch (Exception ex)
        {
            ShowStatus("Could not open the link: " + ex.Message, problem: true);
        }
    }

    // --- New and delete ------------------------------------------------------
    //
    // Notes of your own beside the per-game ones - a name in the picker like
    // any game's - and a way to be rid of any of them. General can't go: it is
    // where the notes fall back to with no game running, so deleting it clears
    // it instead.

    private static bool IsGeneral(string game)
        => string.Equals(game, NotesStore.GeneralNotes, StringComparison.OrdinalIgnoreCase);

    private void NewNote_Click(object sender, RoutedEventArgs e) => NewNotePopup.IsOpen = true;

    /// <summary>
    /// Empty each time, rather than the last name: that note exists now, and
    /// opening it again is what the picker is for. Focus deferred, as for the
    /// link popup - nothing in it can take focus while it is opening.
    /// </summary>
    private void NewNotePopup_Opened(object? sender, EventArgs e)
    {
        NewNoteName.Text = string.Empty;
        NewNoteHint.Text = "Shows in the list beside the games' notes.";
        NewNoteHint.Foreground = _theme.Label;

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => Keyboard.Focus(NewNoteName)));
    }

    private void NewNoteName_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CreateNewNote();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            NewNotePopup.IsOpen = false;
            Editor.Focus();
            e.Handled = true;
        }
    }

    private void NewNoteCreate_Click(object sender, RoutedEventArgs e) => CreateNewNote();

    /// <summary>
    /// Opens a new, empty note under the name typed - or the note already
    /// called that, rather than a second one the file system would refuse.
    ///
    /// Named by its file name, not as typed: "Ideas: boss" is stored as
    /// "Ideas- boss", and the picker lists file names, so keeping the typed
    /// form would show the one note twice.
    ///
    /// Written at once, empty as it is. A save normally skips an empty note
    /// with no file - so launching a game never litters the folder - but a
    /// note made on purpose would then vanish from the list as soon as you
    /// switched away from it before typing.
    /// </summary>
    private void CreateNewNote()
    {
        if (string.IsNullOrWhiteSpace(NewNoteName.Text))
        {
            // Kept open, as the link popup is, rather than closing on a slip.
            NewNoteHint.Text = "Give it a name first.";
            NewNoteHint.Foreground = _theme.Warn;
            return;
        }

        string name = NotesStore.SafeFileName(NewNoteName.Text);
        NewNotePopup.IsOpen = false;

        string? existing = IsGeneral(name)
            ? NotesStore.GeneralNotes
            : _store.ListGames().FirstOrDefault(g => string.Equals(g, name, StringComparison.OrdinalIgnoreCase));

        // Refused: the notes on screen couldn't be saved, and the status line
        // says so. Opened with a copy kept, that message stays up rather than
        // being written over with the news of the new note.
        if (existing is not null)
        {
            if (!LoadGame(existing, mayRefuse: true))
                return;
            if (!_statusProblem)
                ShowStatus($"There already is a note called {existing} - opened it");
        }
        else
        {
            if (!LoadGame(name, mayRefuse: true))
                return;
            if (_saved is not null)
            {
                // The error first: with a copy of the last notes kept, the
                // status is already a problem, and a note created all the same
                // used to be reported as "Could not create the file: " - blank.
                string? error = _store.SaveRtf(name, _saved, hasContent: true);
                if (error is not null)
                    ShowStatus("Could not create the file: " + error, problem: true);
                else if (!_statusProblem)
                    ShowStatus("New note created successfully");
            }
        }

        Editor.Focus();
    }

    /// <summary>
    /// A delete asks twice, like the pictures window's: the first click arms
    /// the bin and says what it is about to delete, a second within this time
    /// does it. In the window, rather than a white Windows dialog on the dark
    /// panel.
    /// </summary>
    private readonly DispatcherTimer _disarmDelete = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool _deleteArmed;

    private void DeleteNote_Click(object sender, RoutedEventArgs e)
    {
        if (!_deleteArmed)
        {
            ArmDelete();
            return;
        }

        DisarmDelete();
        DeleteCurrentNote();
    }

    private void ArmDelete()
    {
        _deleteArmed = true;

        // Set on the button, so the bin and the label both turn: the icon
        // strokes in the button's Foreground. A local value outranks the
        // template's hover colour, so it stays orange under the mouse too.
        DeleteNoteButton.Foreground = _theme.Warn;

        // What exactly is about to go, in the status line: the button has
        // room for one word.
        // In the warning colour, like the button: it is a question, waiting.
        ShowStatus(IsGeneral(_currentGame)
            ? "Click CLEAR again to clear General"
            : $"Click DELETE again to delete {_currentGame}",
            problem: true);

        _disarmDelete.Stop();
        _disarmDelete.Start();
    }

    private void DisarmDelete()
    {
        _disarmDelete.Stop();
        if (!_deleteArmed)
            return;

        _deleteArmed = false;
        DeleteNoteButton.ClearValue(ForegroundProperty);

        // The warning would otherwise stay up after it had stopped being true.
        ShowStatus(RestingText());
    }

    /// <summary>
    /// Sends the open note to the Recycle Bin and goes to General - which, when
    /// General was the one deleted, is a fresh empty page.
    /// </summary>
    private void DeleteCurrentNote()
    {
        string note = _currentGame;
        bool general = IsGeneral(note);

        // Saved first, so what lands in the Recycle Bin is the note as it was
        // on screen - not as of the last autosave, up to 1.5 s of typing behind.
        SaveNow();

        if (_store.Delete(note) is { } error)
        {
            // The file is still there and saved, so carrying on as before is right.
            ShowStatus("Could not delete: " + error, problem: true);
            return;
        }

        // The editor still holds the deleted note, and LoadGame saves what is
        // on screen first. That save would find nothing changed and skip - but
        // a null baseline makes it certain the note isn't written straight back.
        _saved = null;
        LoadGame(NotesStore.GeneralNotes);

        ShowStatus(general
            ? "General cleared successfully - the old notes are in the Recycle Bin"
            : $"Deleted {note} successfully - it is in the Recycle Bin");
    }

    // --- Search ------------------------------------------------------------
    //
    // A box always on show at the right of the action row, searched as you
    // type: the matches drop down under it with every keystroke, with nothing
    // to open first and no Enter to press.

    /// <summary>
    /// How many re-reads for searching are under way - see
    /// <see cref="SearchBox_GotKeyboardFocus"/>. A count, not a flag: leaving
    /// the box and coming back starts a second before the first is done, and
    /// the first finishing must not say "No notes contain that" while the
    /// second is still reading.
    /// </summary>
    private int _readingNotes;

    /// <summary>Ctrl+F anywhere in the window, as in every other program: into the box, ready to type over.</summary>
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FocusSearch();
            e.Handled = true;
        }
    }

    /// <summary>
    /// Saves first, so the notes on screen are searched as they are now, then
    /// re-reads whichever notes changed since the last search. Once each time
    /// the box is entered rather than on every keystroke: a re-read loads
    /// files, while the search itself is an in-memory scan. A query left in
    /// the box from last time drops its matches down again straight away.
    /// </summary>
    private async void SearchBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_dirty)
            SaveNow();

        _readingNotes++;
        ShowSearchResults();

        try
        {
            await _search.RefreshAsync();
        }
        catch (Exception ex)
        {
            SearchResults.Children.Clear();
            SearchHint.Text = "Could not read the notes: " + ex.Message;
            return;
        }
        finally
        {
            _readingNotes--;
        }

        // Only if still searching: the box may have been left while the
        // notes were being read, and the list closed with it.
        if (SearchBox.IsKeyboardFocused)
            ShowSearchResults();
    }

    /// <summary>
    /// Leaving the box puts the list away - unless it is the list being
    /// clicked, which is how a match is picked.
    /// </summary>
    private void SearchBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!SearchPanel.IsMouseOver)
            SearchPopup.IsOpen = false;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSearchResults();
    }

    private void SearchIcon_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Keyboard.Focus(SearchBox);

        // The click closed the list on its way here (the window's
        // PreviewMouseDown), and with the box already focused, focusing it
        // again doesn't open it - so it is opened here.
        ShowSearchResults();
        e.Handled = true;
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            // Clears first, which also closes the list; a second Esc goes
            // back to the notes.
            if (SearchBox.Text.Length > 0)
                SearchBox.Clear();
            else
                Editor.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter
                 && SearchBox.Text.Trim() is { Length: >= 2 } query   // as the list: one letter isn't a search
                 && _search.Find(query, max: 1) is { Count: > 0 } first)
        {
            OpenHit(first[0], query);
            e.Handled = true;
        }
    }

    /// <summary>
    /// Drops the list down from the box's left edge, out over the page. The
    /// box used to be at the window's right, where the list had to be lined
    /// up on its right edge instead; in the notes list it is at the left, and
    /// the list's own placement is the right one.
    /// </summary>
    private void AlignSearchPopup() => SearchPopup.HorizontalOffset = 0;

    /// <summary>Counts searches, so an older one finishing late can't replace a newer list.</summary>
    private int _searchTicket;

    /// <summary>
    /// The matches, each with its game and the line it is on, the matched
    /// part in the brighter text colour so the eye finds it. An empty box
    /// closes the list.
    /// </summary>
    private async void ShowSearchResults()
    {
        int ticket = ++_searchTicket;
        string query = SearchBox.Text.Trim();

        if (query.Length == 0)
        {
            SearchResults.Children.Clear();
            SearchPopup.IsOpen = false;
            return;
        }

        AlignSearchPopup();
        SearchPopup.IsOpen = true;

        // One letter matches nearly every note, and a list of all of them
        // answers nothing.
        if (query.Length < 2)
        {
            SearchResults.Children.Clear();
            SearchHint.Text = "Type one more letter to search every note.";
            return;
        }

        IReadOnlyList<NotesSearch.Hit> hits;
        try
        {
            hits = await _search.FindAsync(query);
        }
        catch (Exception ex)
        {
            SearchResults.Children.Clear();
            SearchHint.Text = "Could not search the notes: " + ex.Message;
            return;
        }

        // A later key has a search of its own under way. The old list stays
        // until then, so it doesn't blink empty between keys.
        if (ticket != _searchTicket)
            return;

        SearchResults.Children.Clear();
        SearchHint.Text = hits.Count switch
        {
            // The first search has nothing to look in until the notes are read.
            0 when _readingNotes > 0 => "Reading notes…",
            0 => "No notes contain that.",
            1 => "1 match - Enter opens it",
            >= 60 => "The first 60 matches - Enter opens the first",
            _ => $"{hits.Count} matches - Enter opens the first",
        };

        double small = Math.Max(9, UiTheme.PanelFontSize - 3);

        foreach (var hit in hits)
        {
            var line = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Foreground = _theme.Label,
                FontSize = small + 1,
            };
            line.Inlines.Add(new Run(hit.Before));
            line.Inlines.Add(new Run(hit.Match) { Foreground = _theme.NotesText, FontWeight = FontWeights.SemiBold });
            line.Inlines.Add(new Run(hit.After));

            var content = new StackPanel();
            content.Children.Add(new TextBlock
            {
                Text = hit.Game,
                Foreground = _theme.Section,
                FontWeight = FontWeights.SemiBold,
                FontSize = small,
            });
            content.Children.Add(line);

            var row = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 4, 6, 4),
                Cursor = Cursors.Hand,
                Child = content,
            };

            row.MouseEnter += (_, _) => row.Background = _theme.Separator;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;

            var captured = hit;
            row.MouseLeftButtonUp += (_, _) => OpenHit(captured, query);

            SearchResults.Children.Add(row);
        }
    }

    /// <summary>
    /// Opens the game the match is in and selects the match, scrolled to a
    /// third of the way down so there is context above it.
    /// </summary>
    private void OpenHit(NotesSearch.Hit hit, string query)
    {
        SearchPopup.IsOpen = false;

        // Refused, there is nothing to select: the match is in other notes.
        if (!string.Equals(hit.Game, _currentGame, StringComparison.OrdinalIgnoreCase)
            && !LoadGame(hit.Game, mayRefuse: true))
            return;

        // Laid out first, or there are no positions yet to scroll to.
        Editor.UpdateLayout();

        if (NotesSearch.Locate(Editor.Document, query, hit.Occurrence) is not { } found)
            return;

        Editor.Focus();
        Editor.Selection.Select(found.Start, found.End);

        Rect at = found.Start.GetCharacterRect(LogicalDirection.Forward);
        if (!at.IsEmpty)
            Editor.ScrollToVerticalOffset(Math.Max(0, Editor.VerticalOffset + at.Top - Editor.ViewportHeight / 3));
    }

    // --- Screenshots -------------------------------------------------------

    /// <summary>
    /// The camera button. The capture itself is the widget's job: it knows
    /// which window is the game, and it has windows of its own to keep out of
    /// the picture.
    /// </summary>
    public event Action? ScreenshotRequested;

    private void Screenshot_Click(object sender, RoutedEventArgs e) => ScreenshotRequested?.Invoke();

    /// <summary>
    /// Names the hotkey as it is set now, read as the tooltip opens: it can be
    /// changed or turned off in Settings while this window is open.
    /// </summary>
    private void ScreenshotButton_ToolTipOpening(object sender, ToolTipEventArgs e)
        => ScreenshotButton.ToolTip = string.IsNullOrWhiteSpace(_settings.ScreenshotHotkey)
            ? "Insert a screenshot\nTakes a picture of the game and puts it in the notes at the cursor."
            : $"Insert a screenshot ({_settings.ScreenshotHotkey})\nTakes a picture of the game and puts it in the notes at the cursor - in a game, press the key.";

    /// <summary>
    /// Adds a note written in the card shown as a game quits - see
    /// SessionNotePrompt - to the end of that game's notes, under a heading
    /// naming the session. At the end, like a journal, so the notes read in
    /// the order they were played.
    ///
    /// Into the editor only when the notes on screen are that game's: written
    /// to the file behind them, they would be lost on the window's next save.
    /// Any other game's go straight into its file - see AppendToFile. That
    /// used to switch the window to the game and back: two loads of notes
    /// full of screenshots on the UI thread, freezing every window as the
    /// note was saved, and the switch put the game that had just quit under
    /// PLAYING NOW - or took an open window off the game that is running.
    /// </summary>
    /// <returns>Null when it went in, or why it couldn't.</returns>
    public async Task<string?> AppendSessionNoteAsync(string game, string heading, string text)
    {
        if (ShowsNotesOf(game))
            return AppendToEditor(heading, text);

        string? error = await Task.Run(() => AppendOrHold(_store, _theme.AccentColor, game, heading, text));
        LoadAgainIfSwitched(game, error);
        return error;
    }

    /// <summary>
    /// Switched to this game while the file was written: it may have loaded
    /// the notes without the entry, and saving them would drop it. Loaded
    /// again - with nothing typed yet there is nothing to lose.
    /// </summary>
    private void LoadAgainIfSwitched(string game, string? error)
    {
        if (error is null && ShowsNotesOf(game) && !_dirty)
            LoadGame(game);
    }

    /// <summary>
    /// A held note - see NotesStore.HoldNote - tried again. True when it has
    /// gone in, so it can be let go. In the editor that counts even if the
    /// save fails: it is on screen by then with the autosave trying, and
    /// held as well it would go in a second time.
    /// </summary>
    public async Task<bool> AddHeldNoteAsync(NotesStore.HeldNote note)
    {
        if (ShowsNotesOf(note.Game))
        {
            AppendToEditor(note.Heading, note.Text);
            return true;
        }

        string? error = await Task.Run(() => AppendToFile(_store, _theme.AccentColor, note.Game, note.Heading, note.Text));
        LoadAgainIfSwitched(note.Game, error);
        return error is null;
    }

    /// <summary>
    /// <see cref="AppendSessionNoteAsync"/> waiting for the disk, for the way
    /// out - see MainWindow.SaveTypedSessionNote - where no later moment comes.
    /// </summary>
    public string? AppendSessionNote(string game, string heading, string text)
        => ShowsNotesOf(game) ? AppendToEditor(heading, text) : AppendOrHold(_store, _theme.AccentColor, game, heading, text);

    /// <summary>Whether the editor holds <paramref name="game"/>'s notes, loaded and so the ones its next save writes.</summary>
    private bool ShowsNotesOf(string game) => _saved is not null && SameNote(_currentGame, game);

    /// <summary>The entry put into the notes on screen, and saved at once.</summary>
    private string? AppendToEditor(string heading, string text)
    {
        var document = Editor.Document;

        // A gap above the heading unless the notes are empty or already end
        // in a blank line, so it reads as a new entry, not part of the last.
        if (document.Blocks.LastBlock is Paragraph last && new TextRange(last.ContentStart, last.ContentEnd).Text.Trim().Length > 0)
            document.Blocks.Add(new Paragraph());

        // In the accent and bold, like a link stands out - set on the run, so
        // it is saved in the RTF and the heading still stands out in WordPad.
        document.Blocks.Add(new Paragraph(new Run(heading)
        {
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.Accent,
        }));
        foreach (string line in NoteLines(text))
            document.Blocks.Add(new Paragraph(new Run(line)));

        MarkDirty();
        SaveNow();
        bool saved = !_dirty;

        if (IsOpen)
            ShowStatus(saved ? "Session note added at the end" : "Session note added - not saved yet", problem: !saved);
        return saved ? null : "the notes couldn't be saved";
    }

    /// <summary>
    /// The entry added to the end of a game's notes file, for notes that
    /// aren't on screen - or with no notes window at all. On a worker, or on
    /// the way out: file work only, no WPF. The file is backed up first, as
    /// the window's own first save after a load does. Notes still in an old
    /// .txt get it as their first lines, so the new .rtf - which is read in
    /// its place from now on - keeps them.
    /// </summary>
    internal static string? AppendToFile(NotesStore store, Color accent, string game, string heading, string text)
    {
        // Stopped here rather than taken for empty notes: the entry would then
        // have replaced the whole file, with nothing backed up.
        byte[]? rtf;
        try
        {
            rtf = store.LoadRtf(game);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "the notes file couldn't be read - another program may be holding it";
        }

        var lines = NoteLines(text);
        if (rtf is not { Length: > 0 } && store.LoadLegacyText(game) is { Length: > 0 } legacy)
            lines = NoteLines(legacy).Append(string.Empty).Concat(lines).ToArray();

        if (NotesRtf.WithParagraphsAdded(rtf, heading, accent, lines, DefaultTextSize) is not { } added)
            return "the notes file couldn't be read as RTF";

        if (rtf is { Length: > 0 })
            store.BackupLater(game, rtf);
        return store.SaveRtf(game, added, hasContent: true);
    }

    /// <summary>
    /// <see cref="AppendToFile"/> for a note just typed: when it can't go in,
    /// it is held to be tried again instead of being lost with the card. The
    /// reason returned says so, for the tray.
    /// </summary>
    internal static string? AppendOrHold(NotesStore store, Color accent, string game, string heading, string text)
    {
        string? error = AppendToFile(store, accent, game, heading, text);
        return error is not null && store.HoldNote(game, heading, text)
            ? $"{error}. It is kept, and goes in by itself once the file can be read"
            : error;
    }

    /// <summary>A note's lines, however its line breaks were typed.</summary>
    private static string[] NoteLines(string text) => text.Replace("\r\n", "\n").Split('\n');

    /// <summary>
    /// Puts a screenshot into the notes: the preview, itself a link to the
    /// full-size file and with the time stamped in its corner (see
    /// Screenshot.StampTime), then an empty line to carry on typing under it.
    ///
    /// The picture is the link, rather than an "open full size" link under
    /// it: the picture is what you'd click anyway, and a link inside the RTF
    /// wrapped around an image survives saving and loading - checked, it comes
    /// back as the same Hyperlink around the same image.
    ///
    /// At the caret when you are working in the notes - the camera button -
    /// and at the end otherwise: from the hotkey in a game, the caret is
    /// wherever it was last left, perhaps mid-sentence, and a picture dropped
    /// in there would split it.
    /// </summary>
    public void InsertScreenshot(BitmapSource preview, string fullPath, DateTime takenAt)
        => InsertPicture(preview, fullPath,
                         $"Screenshot added successfully - click it for full size, saved in {Path.GetDirectoryName(fullPath)}");

    /// <summary>
    /// Puts a picture taken out of the notes back in, from the pictures
    /// window: the file is still in the game's folder, so the preview is made
    /// again from it - the same size and time stamp as when it was taken, so
    /// it comes back looking as it did. The time is the one in the file's
    /// name, which is when it was taken; the file's own date is a fallback for
    /// a picture dropped into the folder by hand.
    ///
    /// At the end of the notes, as a screenshot from the hotkey goes: the
    /// pictures window has the focus, so the caret is wherever it was last
    /// left. Cut and paste moves it from there.
    /// </summary>
    /// <returns>Null when it went in, or why it couldn't.</returns>
    public async Task<string?> AddPictureBack(string fullPath)
    {
        // The picture is from the open game's folder; remembered so that
        // switching notes while the preview is made can't put it in another's.
        string game = _currentGame;
        DateTime takenAt = NotesPictures.TimeFromFileName(fullPath) ?? File.GetLastWriteTime(fullPath);

        BitmapSource preview;
        try
        {
            // Read whole and checked before it is decoded, so the file isn't
            // held open and nothing but a plain PNG or JPEG reaches GDI+ in
            // this elevated process - see Screenshot.LoadChecked.
            preview = await Task.Run(() =>
            {
                using var bitmap = Screenshot.LoadChecked(fullPath);
                return Screenshot.Preview(bitmap, takenAt);
            });
        }
        catch (Exception ex)
        {
            return ex.Message;
        }

        if (!string.Equals(game, _currentGame, StringComparison.OrdinalIgnoreCase))
            return $"the notes switched to {_currentGame} - open {game} and try again";

        // Said here too: InsertPicture refuses this in the status line, and
        // returning null after it told the pictures window it had gone in.
        if (_unreadable)
            return "these notes can't be read right now";

        // Shown if it had been put away, so the picture is seen going back in.
        if (!IsOpen)
            Show();

        InsertPicture(preview, fullPath, $"{Path.GetFileName(fullPath)} added back successfully, at the end of the notes");
        return null;
    }

    /// <summary>
    /// A picture's file was marked up in place - here, or in the pictures
    /// window. The notes keep a preview of it inside their own file, so that
    /// is made again from the new file, as AddPictureBack makes one, and the
    /// notes saved with it: the marks show here, and in the RTF.
    /// </summary>
    public async void PictureReplaced(string fullPath)
    {
        DateTime takenAt = NotesPictures.TimeFromFileName(fullPath) ?? File.GetLastWriteTime(fullPath);

        BitmapSource preview;
        try
        {
            // Checked before it is decoded - see Screenshot.LoadChecked.
            preview = await Task.Run(() =>
            {
                using var bitmap = Screenshot.LoadChecked(fullPath);
                return Screenshot.Preview(bitmap, takenAt);
            });
        }
        catch (Exception ex)
        {
            ShowStatus($"The marked picture couldn't be shown in the notes: {ex.Message}", problem: true);
            return;
        }

        // Guarded as the decode is: this is async void, so anything thrown
        // after the await would go past every caller to the crash handler.
        try
        {
            if (_pictures.Replace(fullPath, preview))
            {
                MarkDirty();
                ShowStatus($"{Path.GetFileName(fullPath)} marked up - the notes show it as it is now");
            }
        }
        catch (Exception ex)
        {
            ShowStatus($"The marked picture couldn't be shown in the notes: {ex.Message}", problem: true);
        }
    }

    // --- Right-click on a picture ----------------------------------------------

    /// <summary>
    /// A picture's own menu - view it, mark it up, copy it - instead of the
    /// editor's Cut/Copy/Paste, which a picture has little use for. Anywhere
    /// else in the notes the editor's menu opens as it always has.
    /// </summary>
    private void Editor_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        // A picture on this PC only: copy, mark up and Photos all open the
        // file, and a network one must not be - see LocalPictureFile.
        if (PictureLinkAt(e.GetPosition(Editor)) is not { NavigateUri: { } uri }
            || NotesPictures.LocalPictureFile(uri) is not { } path)
        {
            // Text: suggestions if the word is misspelt - handled, so the
            // editor's own menu doesn't open over it - else the editor's menu.
            if (ShowSpellingMenu(e.GetPosition(Editor)))
                e.Handled = true;
            return;
        }

        // Handled, so the editor's menu doesn't open as well.
        e.Handled = true;

        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenu"),
            PlacementTarget = Editor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };

        void Add(string header, Action click)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }

        Add("View", () => ViewPicture(path, markUp: false));
        Add("Mark up…", () => ViewPicture(path, markUp: true));
        Add("Copy picture", () =>
        {
            if (PictureClipboard.Copy(path) is { } error)
                ShowStatus($"Couldn't copy the picture: {error}", problem: true);
            else
                ShowStatus("Picture copied - paste it anywhere");
        });
        menu.Items.Add(new Separator());
        Add("Open in Photos app", () =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowStatus("Could not open the picture: " + ex.Message, problem: true);
            }
        });

        // No Delete here: the picture's own bin, in its corner, deletes - the
        // same bin and the same two clicks as in the pictures window.
        menu.IsOpen = true;
    }

    /// <summary>The picture in DeskMon's viewer - straight into mark-up for "Mark up…".</summary>
    private void ViewPicture(string path, bool markUp)
    {
        if (!File.Exists(path))
        {
            ShowStatus($"{Path.GetFileName(path)} isn't there any more - it may have been moved or deleted", problem: true);
            return;
        }

        string folder = Path.GetDirectoryName(path)!;
        var viewer = new PictureViewer(
            _theme, new[] { path }, 0, this,
            isFavourite: p => PictureFavourites.Load(folder).Contains(Path.GetFileName(p)),
            toggleFavourite: p => PictureFavourites.Toggle(folder, Path.GetFileName(p)),
            changed: () => PicturesChanged?.Invoke(),   // the pictures window lists the change
            replaced: PictureReplaced,
            delete: DeletePicture);

        if (markUp)
            viewer.MarkUpOnOpen();
        viewer.Show();
    }

    private void InsertPicture(BitmapSource preview, string fullPath, string status)
    {
        // Dropped into the blank stand-in, it would vanish with the next try
        // at reading the file - and look as if it had gone into the notes.
        if (_unreadable)
        {
            ShowStatus($"These notes can't be read right now, so the picture wasn't added - it is saved in {Path.GetDirectoryName(fullPath)}", problem: true);
            return;
        }

        bool working = IsActive;
        if (!working)
            Editor.CaretPosition = Editor.Document.ContentEnd;

        // Inserted at the preview's own width - which is what the file stores -
        // and then widened to the window by NotesPictures.
        var image = new Image
        {
            Source = preview,
            Width = preview.PixelWidth,
            Stretch = Stretch.Uniform,
        };

        var picture = new Paragraph(new Hyperlink(new InlineUIContainer(image))
        {
            NavigateUri = new Uri(fullPath),
        });

        // No caption line: the date is stamped into the picture itself.
        var after = new Paragraph();

        InsertBlocks(new Block[] { picture, after }, () => after.ContentStart, focus: working);
        _pictures.Add(image, preview, fullPath);
        PicturesChanged?.Invoke();
        ShowStatus(status);

        // Scrolled to, so it can be seen going in: without the focus, moving
        // the caret doesn't move the view, and a picture added at the end of
        // long notes would land out of sight. After layout, when it has a place.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(picture.BringIntoView));
    }

    /// <summary>
    /// A message in the status line, for the widget to report a capture that
    /// failed - which is all it is used for, so it shows as a problem.
    /// </summary>
    public void ShowMessage(string message) => ShowStatus(message, problem: true);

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

    /// <summary>Restarts the delay, so the write lands once the window stops moving.</summary>
    private void QueuePlacementSave()
    {
        _placementSave.Stop();
        _placementSave.Start();
    }

    /// <summary>Writes a pending placement change now, if there is one.</summary>
    private void SavePlacementNow()
    {
        if (!_placementSave.IsEnabled)
            return;

        _placementSave.Stop();
        SavePlacement();
    }

    private void SavePlacement()
    {
        if (WindowState != WindowState.Normal || !IsVisible)
            return;

        _settings.NotesLeft = Left;
        _settings.NotesTop = Top;
        _settings.NotesWidth = Width;
        _settings.NotesHeight = Height;
        _settings.Save();
    }

    private void ApplyTheme()
    {
        var background = _theme.NotesBackground;
        var text = _theme.NotesText;

        // Same shell as the widget: translucent panel, hairline border.
        Panel.Background = background;
        Panel.BorderBrush = _theme.Border;
        _theme.Dress(Panel);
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
        NoteDetail.FontSize = Math.Max(9, UiTheme.PanelFontSize - 3);

        // The rows carry their colours, so a theme change needs them made again.
        if (NoteList.ItemsSource is not null)
            BuildList();

        Editor.Foreground = text;
        Editor.CaretBrush = text;
        Editor.SelectionBrush = _theme.Section;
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
        // Tip boxes, dividers and code in the new accent and the right ground
        // for a light or dark theme.
        // Flagged, and as one change, so TextChanged - raised when the change
        // ends - sees the flag and doesn't take it for an edit; see _dressing.
        if (Editor.Document is { } shown)
        {
            _dressing = true;
            Editor.BeginChange();
            try { DressBlocks(shown); }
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
