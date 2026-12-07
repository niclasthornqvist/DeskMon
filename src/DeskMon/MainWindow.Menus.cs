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

// Alerts, updates, the context menu and the toolbar - split out of MainWindow.xaml.cs by area.
public partial class MainWindow
{
    // --- Alerts and updates -------------------------------------------------

    /// <summary>
    /// Says a reading has stayed in the red: in the notification area, and
    /// under the FPS overlay while it is up - over a fullscreen game Windows
    /// holds notifications back, so the overlay is where it can be seen.
    /// </summary>
    private void Alert(string text)
    {
        int seconds = Math.Max(5, _settings.AlertAfterSeconds);
        string held = seconds % 60 == 0
            ? (seconds == 60 ? "a minute" : $"{seconds / 60} minutes")
            : $"{seconds} seconds";

        _tray?.Notify("DeskMon", $"{text} - in the red for over {held}.", warning: true);

        if (_overlay is { IsVisible: true })
            _overlay.ShowAlert(text);
    }

    /// <summary>
    /// Asks for the newest release, and announces one newer than this - once
    /// per version, so the same news isn't repeated every day. Clicking the
    /// notification opens the release page.
    /// </summary>
    private async Task CheckForUpdatesAsync()
    {
        if (!_settings.CheckForUpdates || string.IsNullOrWhiteSpace(_settings.UpdateRepository))
            return;

        var release = await AppUpdate.CheckAsync(_settings.UpdateRepository);
        _versions?.RefreshUpdate();

        if (release is null || release.Version.ToString() == _settings.UpdateAnnounced)
            return;

        _settings.UpdateAnnounced = release.Version.ToString();
        _settings.Save();

        _tray?.Notify("DeskMon update", $"DeskMon {release.Version} is out - you have {AppUpdate.Running}. Click to see what's new.",
                      warning: false, clicked: () => OpenLink(release.Url));
    }

    private static void OpenLink(string url)
    {
        if (string.IsNullOrEmpty(url))
            return;
        try { WebLink.Open(url); }
        catch { /* no browser to open it in */ }
    }

    private void ToggleMetric(MetricRow row)
    {
        // As ToggleSection: a pending fade is finished first, and the flag
        // flips before the fade so the arrow turns on the click.
        FinishPendingFold();
        TurnArrow(row, () => row.IsExpanded = !row.IsExpanded, () => row.ChevronAngle);

        _settings.ExpandedMetrics.RemoveAll(
            key => string.Equals(key, row.Key, StringComparison.OrdinalIgnoreCase));

        if (row.IsExpanded)
            _settings.ExpandedMetrics.Add(row.Key);

        _settings.Save();

        // The rows under this one fade out before they go and cascade in
        // when they come back - see FadeOutThen and FadeIn.
        var details = _allItems.Where(entry => entry.DetailOf == row).Select(entry => entry.Item).ToList();
        if (row.IsExpanded)
        {
            // Faded before they are shown where they already have a container
            // (side by side, kept as spares), so the re-fit can't paint them
            // at full strength first; the rest once they are drawn.
            var notYet = FadeIn(details);
            RefreshVisibleItems();
            FadeIn(notYet);
        }
        else
        {
            FadeOutThen(details, () => RefreshVisibleItems());
        }
    }

    // --- Context menu -----------------------------------------------------
    //
    // The same commands as the tray menu, which calls the same methods below.

    /// <summary>
    /// The ticks, read fresh each time the menu opens - the tray menu and the
    /// settings window can change both, and this way none of them has to
    /// remember to tell the others.
    /// </summary>
    private void WidgetMenu_Opened(object sender, RoutedEventArgs e)
    {
        MenuOnTop.IsChecked = _settings.AlwaysOnTop;
        MenuLocked.IsChecked = _settings.Locked;
    }

    /// <summary>
    /// A program in the RAM or SWAP list: a menu of its own with End, so the
    /// widget that named the culprit can deal with it without Task Manager.
    /// A sensor or drive row has no Key and gets the widget's menu as before.
    ///
    /// Two clicks, like the session history's DELETE: the first turns the
    /// item into "Click again…" in the warning colour, so ending thirty
    /// browser processes is a decision, not a slip of the right hand. The
    /// dark menu's items have no submenus, which is why not "End > Yes".
    /// </summary>
    private void DetailRow_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DetailRow { Key: { } name } } strip)
            return;

        // Handled, so the panel's own menu doesn't open on top of this one.
        e.Handled = true;

        string? why = MemoryUsers.WhyNotEnd(name, out int count);
        string what = count > 1 ? $"End {name} ({count} processes)" : $"End {name}";

        var menu = new System.Windows.Controls.ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenu"),
            PlacementTarget = strip,
        };

        var end = new System.Windows.Controls.MenuItem
        {
            Header = why is null ? what : $"{what} - {why}",
            IsEnabled = why is null,
            StaysOpenOnClick = true,
        };

        bool armed = false;
        end.Click += (_, _) =>
        {
            if (!armed)
            {
                armed = true;
                end.Header = count > 1
                    ? $"Click again to end all {count} {name} processes"
                    : $"Click again to end {name}";
                end.Foreground = _theme.Warn;
                return;
            }

            menu.IsOpen = false;

            // Unsaved work in it is lost, which the second click has already
            // accepted; only a failure is worth a notification.
            if (MemoryUsers.End(name) is { } error)
                _tray?.Notify("DeskMon", $"Couldn't end {name}: {error}", warning: true);
        };

        menu.Items.Add(end);
        menu.IsOpen = true;
    }

    /// <summary>Through the tray, so its own item turns into "Show widget".</summary>
    private void MenuHideWidget_Click(object sender, RoutedEventArgs e) => _tray?.HideWidget();

    private void MenuOnTop_Click(object sender, RoutedEventArgs e) => SetAlwaysOnTop(MenuOnTop.IsChecked);

    private void MenuLocked_Click(object sender, RoutedEventArgs e) => SetLocked(MenuLocked.IsChecked);

    private void MenuResetPeaks_Click(object sender, RoutedEventArgs e) => ResetPeaks();

    // These three are also tick boxes in the settings window, which is told so
    // its tick follows - see SettingsWindow.RefreshValues.

    private void SetAlwaysOnTop(bool on)
    {
        _settings.AlwaysOnTop = on;
        Topmost = on;
        _settings.Save();
        _settingsWindow?.RefreshValues();
    }

    private void SetLocked(bool on)
    {
        _settings.Locked = on;
        _settings.Save();
        _settingsWindow?.RefreshValues();
    }

    /// <summary>
    /// Forgets every row's worst reading. Nothing is saved: peaks describe the
    /// session, so carrying them across a restart would be a lie.
    /// </summary>
    private void ResetPeaks()
    {
        foreach (var row in _rows)
            row.ResetPeak();
    }

    /// <summary>
    /// Opens the notepad for whatever is running, or the general notes when
    /// nothing is. Asked for explicitly, so this one does take focus.
    /// </summary>
    private void MenuNotes_Click(object sender, RoutedEventArgs e)
        => Open("notes window", () => Notes().ShowAndFocus(_gameName));

    // --- Toolbar ----------------------------------------------------------
    //
    // The three window buttons are toggles, so the button that opened a window
    // puts it away again - the menu items above stay plain "open this", since a
    // menu entry called "Hardware info" that closes the hardware window would
    // be a surprise rather than a convenience.

    private void ToolHardware_Click(object sender, RoutedEventArgs e)
        => ToggleWindow(_hardware, "hardware window", () => _ = ShowHardwareAsync());

    private void ToolSessions_Click(object sender, RoutedEventArgs e)
        => ToggleWindow(_sessionsWindow, "sessions window", () => ShowSessions(null));

    private void ToolNotes_Click(object sender, RoutedEventArgs e)
        => ToggleWindow(_notes, "notes window", () => Notes().ShowAndFocus(_gameName));

    private void ToolSettings_Click(object sender, RoutedEventArgs e)
        => ToggleWindow(_settingsWindow, "settings window", () => SettingsPanel().ShowAndFocus());

    private void ToolAchievements_Click(object sender, RoutedEventArgs e)
        => ToggleWindow(_achievementsWindow, "achievements window", ShowAchievements);

    private void MenuAchievements_Click(object sender, RoutedEventArgs e) => Open("achievements window", ShowAchievements);
}
