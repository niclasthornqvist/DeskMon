using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskMon.Metrics;
using DeskMon.Notes;
using DeskMon.Sensors;
using DeskMon.Ui;
using Microsoft.Win32;

namespace DeskMon;

// Screenshots - split out of MainWindow.xaml.cs by area.
public partial class MainWindow
{
    // --- Screenshots -------------------------------------------------------

    /// <summary>
    /// Puts a screenshot of the game into its notes - from the hotkey in a
    /// game, or the notepad's camera button.
    ///
    /// DeskMon's own windows are kept out of the picture while it is taken,
    /// and put back straight after. The full-size image is saved beside the
    /// notes and a smaller copy goes into them; see Notes/Screenshot.cs for
    /// why there are two.
    /// </summary>
    private async Task TakeScreenshotAsync()
    {
        if (_capturing)
            return;

        _capturing = true;
        try
        {
            // The game's window when one is tracked: the camera button is
            // pressed in the notepad, but it is still the game that is wanted.
            IntPtr target = TrackedGameWindow();
            if (target == IntPtr.Zero)
                target = GetForegroundWindow();

            // The notes the picture belongs with: the game's own, or whichever
            // are open when no game is running.
            string game = _inGame && _gameName is not null
                ? _gameName
                : _notes?.CurrentGame ?? NotesStore.GeneralNotes;

            var ours = OwnWindowHandles();
            System.Drawing.Bitmap shot;

            Screenshot.ExcludeFromCapture(ours, exclude: true);
            try
            {
                // Windows needs a frame or two to recompose the screen without
                // them; capturing straight away still catches them.
                await Task.Delay(150);
                shot = await Task.Run(() => Screenshot.CaptureMonitorOf(target));
            }
            finally
            {
                Screenshot.ExcludeFromCapture(ours, exclude: false);
            }

            using (shot)
            {
                var notes = Notes();

                // Only these notes on screen, not "this game is running": with
                // no game running, game is just the notes that were open, and
                // the plain ShowFor put it under PLAYING NOW. While a game
                // runs, its start already marked it.
                notes.ShowFor(game, running: false);

                if (Screenshot.IsBlank(shot))
                {
                    notes.ShowMessage("The screenshot came out black - a game in exclusive fullscreen " +
                                      "can't be captured. Borderless or windowed works.");
                    return;
                }

                var takenAt = DateTime.Now;
                int quality = _settings.ScreenshotQuality;
                string path = _notesStore.ScreenshotPathFor(game, takenAt, Screenshot.ExtensionFor(quality));

                // Named to the second, and the hotkey can be pressed twice in
                // one: the second would have been saved over the first, leaving
                // the notes with two pictures of one file. Moved on a second
                // instead, so the name still reads as when it was taken.
                while (System.IO.File.Exists(path))
                {
                    takenAt = takenAt.AddSeconds(1);
                    path = _notesStore.ScreenshotPathFor(game, takenAt, Screenshot.ExtensionFor(quality));
                }

                // Saving a 4K image and scaling it down take a while; not on the UI thread.
                var preview = await Task.Run(() =>
                {
                    Screenshot.Save(shot, path, quality);
                    return Screenshot.Preview(shot, takenAt);
                });

                // The notes may have moved on while the file was saved - the
                // game exiting takes them to General, or another was picked -
                // and the picture would have gone into those. Back to the
                // game it was taken for, whose folder the file is in.
                if (!string.Equals(notes.CurrentGame, game, StringComparison.OrdinalIgnoreCase))
                    notes.ShowFor(game, running: false);   // as above

                notes.InsertScreenshot(preview, path, takenAt);
            }
        }
        catch (Exception ex)
        {
            // Logged, and said in the tray when no notes window is on screen
            // to say it in: a capture or folder failing before Notes() had
            // made one - the hotkey in a game, the notes not opened this run -
            // was reported nowhere, and error.log had nothing either. A hidden
            // notes window only held it in a status line nobody saw.
            App.Log("taking a screenshot", ex);
            _notes?.ShowMessage("Screenshot failed: " + ex.Message);
            if (_notes is not { IsVisible: true })
                _tray?.Notify("DeskMon", "Screenshot failed: " + ex.Message, warning: true);
        }
        finally
        {
            _capturing = false;
        }
    }

    /// <summary>The tracked game's main window, or zero when there is no game or no window.</summary>
    private IntPtr TrackedGameWindow()
    {
        if (!_inGame || _gameProcess is null)
            return IntPtr.Zero;

        try
        {
            return GameWindow();
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// The tracked game's main window, remembered between ticks.
    ///
    /// Process.Refresh and MainWindowHandle walk every top-level window on the
    /// desktop to find it, and this is asked every tick while you are tabbed
    /// out. A window that still exists and still belongs to the game is kept,
    /// as OverlayAnchor keeps its own; only when it has gone - closed, hidden,
    /// or the game swapped a splash window for the real one - is it looked up
    /// again. Visible is part of the test because MainWindowHandle only ever
    /// gives a visible window: a hidden splash kept here would stand in for
    /// the game's real one. Throws as MainWindowHandle does; the callers catch.
    /// </summary>
    private IntPtr GameWindow()
    {
        if (_gameProcess is null)
            return IntPtr.Zero;

        if (_gameWindow != IntPtr.Zero && _gameWindowPid == _gameProcess.Id
            && IsWindow(_gameWindow) && IsWindowVisible(_gameWindow)
            && GetWindowThreadProcessId(_gameWindow, out uint owner) != 0 && owner == _gameWindowPid)
        {
            return _gameWindow;
        }

        _gameProcess.Refresh();
        _gameWindow = _gameProcess.MainWindowHandle;
        _gameWindowPid = _gameProcess.Id;
        return _gameWindow;
    }

    private IntPtr _gameWindow;
    private int _gameWindowPid;

    /// <summary>The widget and every DeskMon window on screen - what a capture must not include.</summary>
    private List<IntPtr> OwnWindowHandles()
    {
        var handles = new List<IntPtr> { _handle };

        foreach (var window in PanelWindows())
            if (window.IsVisible)
                handles.Add(new WindowInteropHelper(window).Handle);

        if (_overlay is { IsVisible: true })
            handles.Add(new WindowInteropHelper(_overlay).Handle);

        return handles;
    }

    /// <summary>
    /// Shows the window, or puts it away if it is already up.
    ///
    /// Close(), not Hide(): all three cancel their own closing and hide instead,
    /// and on the way they save their placement - and the notes their text.
    /// Hiding directly would skip that, so the button would quietly behave
    /// differently from the window's own ✕.
    /// </summary>
    private void ToggleWindow(Window? window, string what, Action show)
    {
        if (window is { IsVisible: true })
            window.Close();
        else
            Open(what, show);

        // Normally redundant - the visibility change has already called this -
        // but it also puts the toggle back when a click changed nothing, which
        // is what a failed show would otherwise leave lit.
        RefreshToolButtons();
    }

    /// <summary>
    /// Shows a window, and if making or showing it fails, says so instead of
    /// crashing. Unguarded, the error reached the UI thread's handler: a
    /// window whose setup fails once fails on every click - the sessions
    /// window's broken static setup did - and five clicks in a minute shut
    /// DeskMon down and restarted it into the same state. The window's field
    /// is only set once its constructor has finished, so the next click tries
    /// again from scratch.
    /// </summary>
    /// <param name="what">The window as the message names it: "sessions window".</param>
    private void Open(string what, Action show)
    {
        try
        {
            show();
        }
        catch (Exception ex)
        {
            App.Log($"opening the {what}", ex);
            _tray?.Notify("DeskMon", $"The {what} couldn't open - the details are in error.log.", warning: true);
        }
    }

    /// <summary>
    /// Lights each toggle according to what is actually on screen.
    ///
    /// The clicks deliberately do not decide this. A window can also be put
    /// away by its own ✕, and the notes open themselves when a game starts, so
    /// a toggle that remembered what it was last told would sooner or later
    /// claim a window was up when it wasn't. Every one of these windows reports
    /// through IsVisibleChanged instead - see <see cref="Track"/>.
    /// </summary>
    private void RefreshToolButtons()
    {
        ToolHardware.IsChecked = _hardware is { IsVisible: true };
        ToolSessions.IsChecked = _sessionsWindow is { IsVisible: true };
        _notes?.SetSessionsOpen(_sessionsWindow is { IsVisible: true });   // the notes' ALL SESSIONS, with LOG
        ApplyVersionStyle();   // the version number is the versions window's toggle now
        ToolNotes.IsChecked = _notes is { IsVisible: true };
        ToolSettings.IsChecked = _settingsWindow is { IsVisible: true };
        ToolAchievements.IsChecked = _achievementsWindow is { IsVisible: true };
    }

    /// <summary>
    /// Subscribes a window to the toolbar, at the one place each is created.
    /// </summary>
    private T Track<T>(T window) where T : Window
    {
        window.IsVisibleChanged += (_, _) => RefreshToolButtons();

        // A window opened during a game has to start faded like the rest -
        // this is the one place all of them are created, so it is the one place
        // that can say so.
        if (window is PanelWindow panel)
            panel.SetGameRunning(_inGame);

        return window;
    }

    /// <summary>
    /// What the machine is, rather than what it is doing. Kept out of the
    /// widget so the panel stays about live numbers.
    /// </summary>
    private void MenuHardware_Click(object sender, RoutedEventArgs e) => _ = ShowHardwareAsync();

    private async Task ShowHardwareAsync()
    {
        // Re-read only on an actual open. The tray and menu also land here
        // while the window is already up, and bringing it forward should not
        // ask nvidia.com again each time.
        bool opening = _hardware is not { IsVisible: true };

        // Caught here: every caller discards this task (the tray, the menu,
        // the toolbar), so an error making or showing the window otherwise
        // went nowhere until a garbage collection reported it, if ever.
        try
        {
            _hardware ??= Track(new HardwareWindow(_settings, _theme));
            _hardware.ShowAndFocus();

            // Names come from the sensor library so the card listed is the one the
            // temperatures are actually read from.
            if (opening)
                await _hardware.LoadAsync(_hub?.CpuName, _hub?.GpuName);
        }
        catch (Exception ex)
        {
            App.Log("opening the hardware window", ex);
        }
    }

    private void MenuVersions_Click(object sender, RoutedEventArgs e) => Open("versions window", ShowVersions);

    private void MenuSettings_Click(object sender, RoutedEventArgs e) => Open("settings window", () => SettingsPanel().ShowAndFocus());

    /// <summary>
    /// What has changed, version by version. Created on first use and then kept
    /// like the other windows, so reopening it keeps the scroll position.
    /// </summary>
    private void ShowVersions()
    {
        if (_versions is null)
        {
            _versions = Track(new VersionsWindow(_settings, _theme));
            _versions.InstallRequested += OfferTools;
        }
        _versions.ShowAndFocus();
    }

    private void MenuSessions_Click(object sender, RoutedEventArgs e) => Open("sessions window", () => ShowSessions(null));

    /// <summary>
    /// The session history, opened on <paramref name="game"/> - or, with none
    /// given, on the game running now, else the one played last.
    /// </summary>
    private void ShowSessions(string? game)
    {
        if (_sessionsWindow is null)
        {
            _sessionsWindow = Track(new SessionsWindow(_settings, _theme, _sessions, _notesStore.ScreenshotFolderFor));

            // The notepad's last-session footer may be the session just
            // deleted, and would otherwise show it until the next game ends.
            _sessionsWindow.SessionDeleted += () => _notes?.RefreshLastSession();
        }

        _sessionsWindow.ShowAndFocus(game ?? _gameName);
    }

    private void MenuNotesFolder_Click(object sender, RoutedEventArgs e) => OpenNotesFolder();

    /// <summary>Explorer on the notes folder - no need to open the notepad for that.</summary>
    private void OpenNotesFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_notesStore.FolderPath}\"")
            {
                UseShellExecute = true
            });
        }
        catch { /* nothing useful to do */ }
    }

    /// <summary>
    /// The notes window is created on first use and then kept: closing it only
    /// hides it, so notes, caret and scroll position survive until exit.
    /// </summary>
    private NotesWindow Notes()
    {
        if (_notes is null)
        {
            _notes = Track(new NotesWindow(_settings, _theme, _notesStore, _sessions));

            // Here, at the one place it is created, so it is wired exactly once.
            _notes.ScreenshotRequested += () => _ = TakeScreenshotAsync();
            // A toggle, like LOG: open on this game's sessions, or put away.
            // ToggleWindow ends by relighting the toolbar, ALL SESSIONS with it.
            _notes.SessionsRequested += game => ToggleWindow(_sessionsWindow, "sessions window", () => ShowSessions(game));
            // A toggle, like the widget's own window buttons - see ToggleWindow.
            // The button is put right afterwards whatever happened: clicking a
            // toggle flips it before anything is asked, so a show that failed
            // would otherwise leave it lit over no window.
            _notes.PicturesRequested += () =>
            {
                ToggleWindow(_pictures, "pictures window", ShowPictures);
                _notes.SetPicturesOpen(_pictures is { IsVisible: true });
            };

            // Hidden with the notes: it shows their game's pictures, and on
            // its own it would be a window about notes nobody has open.
            // Along with them, through its own Close - which hides smoothly, so
            // its picture and banner aren't kept in the frame Windows shows on
            // reopening. The Hide below is only for the notes hidden some other way.
            _notes.Hiding += () => _pictures?.Close();
            _notes.IsVisibleChanged += (_, _) =>
            {
                if (!_notes.IsVisible)
                    _pictures?.Hide();
            };
        }

        return _notes;
    }

    /// <summary>
    /// The open game's pictures. Made here, like every panel window, so it
    /// fades with the others during a game, is kept out of screenshots, and
    /// closes with DeskMon.
    /// </summary>
    private void ShowPictures()
    {
        if (_pictures is null)
        {
            _pictures = Track(new PicturesWindow(_settings, _theme, Notes()));

            // Docked beside the notes, but never over the widget: the two are
            // both always on top, and the one clicked last would hide the other.
            _pictures.KeepClearOf = () => IsVisible ? new Rect(Left, Top, ActualWidth, ActualHeight) : null;

            // The notes' PICTURES button lit while this is up, however it came
            // and went: that button, its own ✕, or hidden with the notes.
            _pictures.IsVisibleChanged += (_, _) => _notes?.SetPicturesOpen(_pictures.IsVisible);
        }

        _pictures.ShowAndFocus();
    }

    private void MenuOpenSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsFile();

    private void OpenSettingsFile()
    {
        // Waited for: Notepad opening before the queued write lands would
        // find no file, or one a change behind.
        if (!System.IO.File.Exists(AppSettings.FilePath))
            _settings.SaveAndWait();   // write the file so there is something to open
        else
            AtomicFile.Flush(TimeSpan.FromSeconds(5));

        // Guarded like every other Process.Start: a menu click that fails
        // should say so, not end up as an unhandled error in error.log. The
        // path quoted, so a folder with a space in it still opens.
        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{AppSettings.FilePath}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _tray?.Notify("DeskMon", "Couldn't open settings.json: " + ex.Message, warning: true);
        }
    }

    private void MenuReload_Click(object sender, RoutedEventArgs e) => RestartForSettings();

    /// <summary>
    /// Restart in place so hand-edited settings.json takes effect. Simpler and
    /// more predictable than re-applying two dozen properties live.
    /// </summary>
    private void RestartForSettings()
    {
        string? exe = Environment.ProcessPath;
        if (exe is null) return;

        // Must NOT save on this path: these settings were loaded at startup, so
        // writing them back would overwrite the very edits we are reloading.
        // The position is already saved at the end of every drag.
        _restarting = true;

        // The open session written now, before the new copy starts: it
        // recovers whatever session was left open, and racing this copy's own
        // close, it could write the same evening twice - its last checkpoint,
        // then this copy's line. Ended here, there is nothing left to recover.
        FinishSession("cut short, settings reloaded");

        // The session's clean-up and any queued save on disk before the new
        // copy reads them - it recovers an open session it finds.
        AtomicFile.Flush(TimeSpan.FromSeconds(5));

        // Let go of the single-instance lock first, or the replacement sees
        // this process still holding it and exits immediately.
        var app = Application.Current as App;
        app?.ReleaseSingleInstanceLock();

        // Stopped and waited for before the new copy starts: PresentMon's
        // trace goes by one shared name, so this copy's shutdown could end the
        // new copy's trace. Clears the frames too, so none are left to count
        // in the session that carries on if the start below fails.
        _fps.StopAndWait();

        // Started before anything is closed: if Windows won't start it, this
        // copy carries on as it was - lock taken back, windows still its own -
        // rather than running on half shut down, with a second copy free to
        // start beside it.
        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _restarting = false;
            app?.TakeSingleInstanceLock();

            // Carrying on: the game still running gets a session again,
            // since the one above was ended for a restart that didn't happen.
            if (_inGame && _gamePid != 0)
            {
                BeginOrResumeSession(_gamePid, _gameName);
                ApplyMeasuring();
            }
            _tray?.Notify("DeskMon", "Couldn't restart to reload the settings: " + ex.Message, warning: true);
            return;
        }

        PrepareForShutdown();
        Application.Current.Shutdown();
    }
}
