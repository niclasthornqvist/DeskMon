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

// The status line, checkboxes and links in the editor, new and delete - split out of NotesWindow.xaml.cs by area.
public partial class NotesWindow
{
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
    /// After a mouse selection is made - see CollapseLoneLineBreak.
    /// </summary>
    private void Editor_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // After the editor has finished with the release, so the selection
        // read is the one the click or drag made.
        Dispatcher.BeginInvoke(CollapseLoneLineBreak, DispatcherPriority.Input);
    }

    /// <summary>
    /// A mouse selection of nothing but one line break - a double-click past
    /// the end of a line, or a drag begun after its last letter - made a
    /// plain caret there. The selection highlight never covers line breaks
    /// (see SelectionHighlight), so such a selection showed nothing at all,
    /// not even the caret, and the next key typed would have joined two lines.
    /// </summary>
    private void CollapseLoneLineBreak()
    {
        var selection = Editor.Selection;
        if (!selection.IsEmpty && selection.Text == Environment.NewLine)
            selection.Select(selection.Start, selection.Start);
    }

    /// <summary>The notes' own selection highlight, put on the editor once it is shown.</summary>
    private SelectionHighlight? _selectionHighlight;

    /// <summary>The selection's colour, kept from the theme until the highlight exists to take it.</summary>
    private Brush? _selectionFill;

    /// <summary>
    /// Puts the selection highlight on the editor. On Loaded: before that the
    /// editor has no adorner layer to put it in.
    /// </summary>
    private void Editor_Loaded(object sender, RoutedEventArgs e)
    {
        if (_selectionHighlight is not null || AdornerLayer.GetAdornerLayer(Editor) is not { } layer)
            return;

        _selectionHighlight = new SelectionHighlight(Editor) { Fill = _selectionFill };
        layer.Add(_selectionHighlight);
    }

    /// <summary>The highlight drawn again - after anything that moves the selected text on screen.</summary>
    private void RedrawSelection() => _selectionHighlight?.InvalidateVisual();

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
}
