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

// Screenshots and right-click on a picture - split out of NotesWindow.xaml.cs by area.
public partial class NotesWindow
{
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
}
