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

// The FPS overlay - split out of MainWindow.xaml.cs by area.
public partial class MainWindow
{
    // --- FPS overlay ------------------------------------------------------

    /// <summary>
    /// Shows the overlay over a game that is being measured, hides it
    /// otherwise, and refreshes its figure. Runs on its own timer while it is
    /// up, and whenever a game, a setting or the hotkey changes what it should
    /// be doing - so it never needs to know which of those it was.
    ///
    /// Not over a game that isn't measured: with MeasureFps off, or the widget
    /// set to hide during games (which skips measuring), it would only ever
    /// show a dash. It doesn't depend on the widget being on screen, though -
    /// hiding the widget from the tray and keeping just the big figure is a
    /// sensible way to play.
    /// </summary>
    private void UpdateOverlay()
    {
        bool wanted = _settings.ShowFpsOverlay
                      && _inGame
                      && _settings.MeasureFps
                      && !_settings.PauseWhenFullscreen;

        if (!wanted)
        {
            _overlayTimer.Stop();
            _overlay?.Hide();
            return;
        }

        // Kept running while hidden for a tab-out, so it is back within half a
        // second of returning to the game rather than at the next tick.
        if (!_overlayTimer.IsEnabled)
            _overlayTimer.Start();

        if (!GameInFront())
        {
            _overlay?.Hide();
            return;
        }

        _overlay ??= new FpsOverlayWindow(_settings, _theme);
        _overlay.SetFps(_fps.CurrentFps);   // not Current: that also sorts for the lows
        _overlay.ShowOn(OverlayAnchor());
    }

    /// <summary>
    /// Whether the game is the window being used, for the overlay - which is
    /// topmost, and so would otherwise float over whatever was tabbed to: a
    /// browser on the game's monitor, a chat window over a windowed game.
    ///
    /// DeskMon's own windows count as the game: the notepad opened over it is
    /// part of playing, and the overlay staying up there is what is wanted.
    /// Nothing in front at all - Windows has that for a moment while switching
    /// - counts too, so an Alt+Tab doesn't blink it out and back.
    /// </summary>
    private bool GameInFront()
    {
        IntPtr front = GetForegroundWindow();
        if (front == IntPtr.Zero)
            return true;

        GetWindowThreadProcessId(front, out uint pid);
        return pid == _gamePid || pid == _ownPid;
    }

    /// <summary>
    /// The game's window, looked up again only once the one held has gone - a
    /// game that recreates its window on a mode switch, say.
    ///
    /// Failing that, the window in front - but only if it is the game's. The
    /// overlay can also be switched on from the settings window or its hotkey,
    /// and what is in front then may be anything: taking it unchecked put the
    /// overlay in the settings window's corner, for good, since that window is
    /// only ever hidden. With neither, zero - the primary monitor's corner -
    /// and it is looked for again on the next refresh.
    /// </summary>
    private IntPtr OverlayAnchor()
    {
        if (_overlayAnchor != IntPtr.Zero && IsWindow(_overlayAnchor))
            return _overlayAnchor;

        _overlayAnchor = TrackedGameWindow();

        if (_overlayAnchor == IntPtr.Zero)
        {
            IntPtr front = GetForegroundWindow();
            GetWindowThreadProcessId(front, out uint pid);

            if (_gamePid != 0 && pid == _gamePid)
                _overlayAnchor = front;
        }

        return _overlayAnchor;
    }

    /// <summary>
    /// The hotkey. Saved, like "Always on top", so the overlay stays the way
    /// it was left across a restart. Pressed outside a game it still flips the
    /// setting; the next game shows the result.
    /// </summary>
    private void ToggleFpsOverlay()
    {
        _settings.ShowFpsOverlay = !_settings.ShowFpsOverlay;
        _settings.Save();
        _settingsWindow?.RefreshValues();
        UpdateOverlay();
    }
}
