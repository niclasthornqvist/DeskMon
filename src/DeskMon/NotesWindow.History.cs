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

// Pictures and the note's history - split out of NotesWindow.xaml.cs by area.
public partial class NotesWindow
{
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
        RedrawSelection();   // the lines wrap anew
    }

    /// <summary>The selection highlight moved with the text as the notes scroll - it is drawn over the editor, not in it.</summary>
    private void Editor_ScrollChanged(object sender, ScrollChangedEventArgs e) => RedrawSelection();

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
}
