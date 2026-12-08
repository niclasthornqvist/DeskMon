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

// Achievements - split out of MainWindow.xaml.cs by area.
public partial class MainWindow
{
    // --- Achievements -----------------------------------------------------

    private AchievementsWindow? _achievementsWindow;

    /// <summary>When each was unlocked and which were seen - achievements.json, read on first use.</summary>
    private Achievements.Book? _achievementBook;

    /// <summary>The last check's results, for the window to show at once while a new check runs.</summary>
    private List<Achievements.Result>? _achievementResults;

    /// <summary>
    /// A card waiting to be shown: one unlock, or with <paramref name="More"/>
    /// set, the card that stands for that many more - see QueueToasts. With
    /// no unlock, the player level's card: <paramref name="Level"/> reached
    /// with <paramref name="Points"/>.
    /// </summary>
    private readonly record struct ToastItem(Achievements.Unlock? Unlock, int More = 0, int Level = 0, int Points = 0);

    /// <summary>Cards waiting - one at a time, and only once no game is running.</summary>
    private readonly Queue<ToastItem> _pendingToasts = new();
    private AchievementToast? _toast;

    /// <summary>At most this many cards for one check; the rest go on one "and N more" card.</summary>
    private const int MostToastsAtOnce = 3;

    private bool _checkingAchievements, _checkAchievementsAgain;

    /// <summary>Counted up by each CLEAR ALL, so a check that began before it knows its results are stale.</summary>
    private int _achievementGeneration;
    private bool _celebrateAgain;

    /// <summary>
    /// Session notes saved while achievements.json couldn't be read: added
    /// in once it can, rather than lost - see AchievementBook.
    /// </summary>
    private int _sessionNotesWaiting;

    /// <summary>
    /// achievements.json, read on first use - or null while it is there but
    /// can't be read, held by antivirus or a backup, say. Tried again on the
    /// next call. Null is not taken for "no file": a fresh book saved in its
    /// place would undo a CLEAR ALL and lose the dates and the Storyteller count.
    /// </summary>
    private Achievements.Book? AchievementBook()
    {
        if (_achievementBook is null && Achievements.Book.Load() is { } loaded)
        {
            _achievementBook = loaded;
            if (_sessionNotesWaiting > 0)
            {
                loaded.SessionNotes += _sessionNotesWaiting;
                _sessionNotesWaiting = 0;
                loaded.SaveLater();
            }
        }
        return _achievementBook;
    }

    /// <summary>
    /// Works the achievements out again from the logs, notes and screenshots
    /// - on a worker, it reads them all - and takes in what is newly unlocked.
    /// Called after each session, at start, when a session note is saved and
    /// when the window opens. One at a time: a call while one runs is folded
    /// into a second run after it. Async void, so everything is caught here.
    /// </summary>
    /// <param name="celebrate">New unlocks get their card beside the widget - not when the window is up to show them itself.</param>
    private async void CheckAchievements(bool celebrate)
    {
        if (_checkingAchievements)
        {
            _checkAchievementsAgain = true;
            _celebrateAgain |= celebrate;
            return;
        }

        // The file there but not readable: nothing is taken in, so nothing
        // is saved over it; the next check tries again.
        if (AchievementBook() is not { } book)
            return;

        _checkingAchievements = true;
        try
        {
            int sessionNotes = book.SessionNotes;
            var from = book.CountFrom;   // after a CLEAR ALL, only what came since
            int generation = _achievementGeneration;
            var results = await Task.Run(() =>
                Achievements.Check(Achievements.Gather(_sessions, _notesStore, _settings, sessionNotes, from)));

            // Cleared while this read: its results are from before, and taking
            // them in would unlock everything again. Read once more instead -
            // by falling through to the re-run below, not returning past it.
            if (generation != _achievementGeneration)
                _checkAchievementsAgain = true;
            else
            {
                // The player level before and after: higher gets a card of its
                // own after the unlocks'. Not on the first, quiet take of a long
                // history - that is no level-up, only where things stand.
                bool seeded = book.Seeded;
                int levelBefore = Achievements.PlayerLevel(book.PointsNow());
                var fresh = book.Take(results);
                int points = book.PointsNow();
                int levelAfter = Achievements.PlayerLevel(points);
                // The list from before kept when nothing in it changed, the
                // same object: the window keeps its cards while hidden and
                // only makes them again for a list it hasn't shown - see
                // AchievementsWindow.Fill. A new list every check, all equal,
                // had every opening make every card again.
                var previous = _achievementResults;
                bool changed = fresh.Count > 0 || !SameAchievements(previous, results);
                _achievementResults = changed ? results : previous!;
                ShowAchievementCount();

                // On screen, the window plays the new ones itself - they are
                // not seen yet - so no card for them as well. Not filled again
                // when nothing it shows has changed: opening the window fills
                // it with the last results and then runs this check, and
                // making every card a second time a moment later was half of
                // what made it lag on opening, for nothing new to show.
                if (_achievementsWindow is { IsVisible: true } window)
                {
                    if (changed)
                        window.Fill(results, book);
                }
                else if (celebrate)
                {
                    QueueToasts(fresh);
                    if (seeded && levelAfter > levelBefore)
                        _pendingToasts.Enqueue(new ToastItem(null, Level: levelAfter, Points: points));
                    ShowNextToast();
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("checking the achievements", ex);
        }
        finally
        {
            _checkingAchievements = false;
        }

        if (_checkAchievementsAgain)
        {
            _checkAchievementsAgain = false;
            bool again = _celebrateAgain;
            _celebrateAgain = false;
            CheckAchievements(again);
        }
    }

    /// <summary>
    /// The cards for one check's unlocks. One per achievement, with its
    /// highest new level - Bronze and Silver earned together are one card,
    /// not two - and no more than MostToastsAtOnce: the rest go on one last
    /// card that says how many more. A first session after CLEAR ALL can
    /// unlock eight levels at once, and eight cards of 7 s each held the
    /// widget's side for a minute.
    /// </summary>
    private void QueueToasts(IReadOnlyList<Achievements.Unlock> fresh)
    {
        var best = fresh
            .GroupBy(u => u.Achievement.Id)
            .Select(g => g.MaxBy(u => u.Level))
            .ToList();

        bool overflow = best.Count > MostToastsAtOnce;
        int shown = overflow ? MostToastsAtOnce - 1 : best.Count;
        foreach (var unlock in best.Take(shown))
            _pendingToasts.Enqueue(new ToastItem(unlock));
        if (overflow)
            _pendingToasts.Enqueue(new ToastItem(best[shown], More: best.Count - shown));
    }

    /// <summary>
    /// The same achievements at the same levels and figures - all a card
    /// shows of a result. The unlock dates are the book's, which only a fresh
    /// unlock changes, so CheckAchievements looks at those itself.
    /// </summary>
    private static bool SameAchievements(IReadOnlyList<Achievements.Result>? a, IReadOnlyList<Achievements.Result> b)
    {
        if (a is null || a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!ReferenceEquals(a[i].Achievement, b[i].Achievement)
                || a[i].Level != b[i].Level
                || a[i].Measure.Value != b[i].Measure.Value)
                return false;
        }
        return true;
    }

    /// <summary>"Level 7 · Veteran · 12 of 93 tiers" in the toolbar button's tooltip, once known.</summary>
    private void ShowAchievementCount()
    {
        if (_achievementResults is null || _achievementBook is null)
            return;
        // The player level first, as the window's corner shows it - see
        // AchievementsWindow.Fill - then the tiers it is made of.
        var book = _achievementBook;
        int unlocked = _achievementResults.Sum(r => book.LevelOf(r.Achievement));
        int player = Achievements.PlayerLevel(_achievementResults.Sum(r => Achievements.PointsFor(r.Achievement, book.LevelOf(r.Achievement))));
        ToolAchievements.ToolTip = $"Achievements  ·  Level {player}, {Achievements.RankName(player)}  ·  {unlocked} of {Achievements.LevelCount} tiers\n" +
                                   "Badges for how you play - long sessions, late nights, notes and more.";
    }

    /// <summary>
    /// The next waiting card, beside the widget - if none is up, no game is
    /// running, and the widget is on screen to stand beside; called again
    /// when either of those changes. Below the session-note card when that
    /// is up, so the two don't cover each other.
    /// </summary>
    private void ShowNextToast()
    {
        if (_toast is not null || _inGame || _pendingToasts.Count == 0 || !IsVisible)
            return;

        try
        {
            var item = _pendingToasts.Dequeue();
            var toast = item.Unlock is { } unlock
                ? new AchievementToast(_theme, unlock, VisiblePanel(), NoteCardBelow(), item.More)
                : new AchievementToast(_theme, item.Level, item.Points, VisiblePanel(), NoteCardBelow());
            toast.Opened += () => Open("achievements window", ShowAchievements);

            void Follow(object? sender, EventArgs e) => toast.Follow(VisiblePanel(), NoteCardBelow());
            LocationChanged += Follow;
            SizeChanged += Follow;
            toast.Closed += (_, _) =>
            {
                LocationChanged -= Follow;
                SizeChanged -= Follow;
                if (ReferenceEquals(_toast, toast))
                    _toast = null;
                // The next one a moment after, so two cards don't read as one.
                var next = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                next.Tick += (_, _) =>
                {
                    next.Stop();
                    ShowNextToast();
                };
                next.Start();
            };
            _toast = toast;
            toast.Show();
        }
        catch (Exception ex)
        {
            App.Log("showing an achievement", ex);
        }
    }

    /// <summary>
    /// How far down the toast stands so its card starts under the note
    /// card's: that card's height less its shadow room (6 above and below),
    /// plus a gap. Nothing when no note card is up.
    /// </summary>
    private double NoteCardBelow() => _notePrompt is { IsVisible: true } prompt ? prompt.ActualHeight - 6 : 0;

    /// <summary>
    /// The achievements window, made on first use like the others. Shown at
    /// once with the last results, then checked again so it is up to date.
    /// Cards still waiting are dropped: the window plays those unlocks
    /// itself, and they kept sliding in beside it after a card was clicked.
    /// The card on screen is left to go by itself.
    /// </summary>
    private void ShowAchievements()
    {
        if (_achievementsWindow is null)
        {
            _achievementsWindow = Track(new AchievementsWindow(_settings, _theme));
            _achievementsWindow.ClearRequested += ClearAchievements;
        }
        _pendingToasts.Clear();
        if (_achievementResults is not null && AchievementBook() is { } book)
            _achievementsWindow.Fill(_achievementResults, book);
        _achievementsWindow.ShowAndFocus();
        CheckAchievements(celebrate: false);
    }

    /// <summary>
    /// CLEAR ALL in the window, confirmed: everything locked and counted from
    /// now (Book.Clear). Cards still waiting are dropped - they are for
    /// unlocks that no longer stand - and the window is filled again at once.
    /// </summary>
    private void ClearAchievements()
    {
        try
        {
            // Not cleared while the file can't be read: the clear would be
            // saved over it, and it would then be read back as it was.
            if (AchievementBook() is not { } book)
            {
                _tray?.Notify("DeskMon", "The achievements couldn't be cleared - achievements.json can't be read right now. Try again in a moment.", warning: true);
                return;
            }

            _achievementGeneration++;   // a check already reading is from before - see CheckAchievements
            book.Clear();
            // Forgotten, so the check after it counts as a change and the
            // window is filled again: it now skips a list equal to the last,
            // and a reset with nothing yet unlocked can give an equal one -
            // while the "counting from" line under the level has changed.
            _achievementResults = null;
            _pendingToasts.Clear();
            _toast?.Close();
            CheckAchievements(celebrate: false);
        }
        catch (Exception ex)
        {
            App.Log("clearing the achievements", ex);
        }
    }

    /// <summary>
    /// A session note saved from the card: the one count no file keeps, for
    /// Storyteller. Held over if the file can't be read just now.
    /// </summary>
    /// <param name="check">False on the way out, where there is no time for a check.</param>
    private void CountSessionNote(bool check = true)
    {
        if (AchievementBook() is { } book)
        {
            book.SessionNotes++;
            book.SaveLater();
        }
        else
            _sessionNotesWaiting++;

        if (check)
            CheckAchievements(celebrate: true);
    }

    /// <summary>
    /// The settings window, created on first use like the others. Its two
    /// events are subscribed here rather than at the call site, so they are
    /// wired exactly once however often the window is opened and closed.
    /// </summary>
    private SettingsWindow SettingsPanel()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = Track(new SettingsWindow(_settings, _theme));
            _settingsWindow.Changed += ApplySettings;
            _settingsWindow.ReloadRequested += RestartForSettings;
        }

        return _settingsWindow;
    }

    /// <summary>
    /// Starts or stops PresentMon for a game already running, when a setting
    /// changed what it should be doing. Asked on every keystroke in Settings,
    /// and does nothing unless that differs from what is running. The frames so
    /// far go to the session first, as Stop forgets them.
    /// </summary>
    private void ApplyMeasuring()
    {
        if (!_inGame)
            return;

        bool wanted = _settings.MeasureFps && !_settings.PauseWhenFullscreen;
        if (wanted && _fps.TargetPid is null)
        {
            _fps.Start(_gamePid, _settings.PresentMonPath, LoadingLockFor(_sessionGame), MenuAboveFor(_sessionGame));
        }
        else if (!wanted && _fps.TargetPid is not null)
        {
            HarvestFrames();
            _fps.Stop();
        }
    }

    /// <summary>
    /// Re-reads the settings into the running widget, for the settings window.
    ///
    /// Everything here is cheap and idempotent, so it can run on every
    /// keystroke in that window rather than needing to know what changed. The
    /// rows hold no copies of their own - see IPanelRow - so telling their
    /// bindings to look again is what repaints the panel in the new colours and
    /// column widths.
    ///
    /// The polling intervals need nothing: the tick works them out from the
    /// settings every time round. Neither do PresentMonPath or NotGames, which
    /// are read where they are used. MeasureFps and PauseWhenFullscreen are in
    /// <see cref="ApplyMeasuring"/>: only a game starting read them, so a
    /// change waited for the next game.
    /// </summary>
    private void ApplySettings()
    {
        _theme.Apply(_settings);

        Topmost = _settings.AlwaysOnTop;
        FontSize = SafeFontSize();
        FontFamily = SafeFont(_settings.FontFamily);
        ApplyOpacity();

        Panel.Background = _theme.Background;
        Panel.BorderBrush = Ui.WidgetEdge.Outline(_theme.Border);
        _theme.Dress(Panel);
        _edge.Refresh();   // new accent or corner radius: neither re-lays it out, so it wouldn't redraw
        _backdrop.Strength = _settings.WidgetBackdrop;
        UpdateDrift();   // a strength of 0 or back from it
        ApplyMeasuring();
        ApplyVersionStyle();
        ApplyToolbarTheme();   // a theme change is when these brushes change

        foreach (var entry in _allItems)
            (entry.Item as IPanelRow)?.Refresh();

        _sessionsWindow?.RedrawChart();   // the bar gradient
        // The notes' text width: nothing else tells the notes window, whose
        // theme event only fires when the look changes. Cheap - it only sets
        // a padding, and only when that differs - so every step of the drag.
        _notes?.FitTextColumn();

        // Only when what decides visibility actually changed: this runs on
        // every keystroke in the settings window, and rebuilding the list
        // redraws every row on the panel.
        if (_visibilityApplied != VisibilitySettings())
            RefreshVisibleItems();

        // The column lines follow the theme like the heading lines do; the
        // layout itself only when it was changed, since that re-measures.
        if (_sectionsPanel is not null)
            _sectionsPanel.SeparatorBrush = _theme.Separator;
        if (_horizontalApplied is not null && _horizontalApplied != Horizontal)
            ApplyLayoutMode();

        _overlay?.ApplyStyle();
        UpdateOverlay();   // ShowFpsOverlay, MeasureFps or PauseWhenFullscreen may have changed

        // A release page just set, or the check just switched on, is looked
        // up now rather than at the next daily check. Each keystroke in the
        // box comes here; only a value that stays put a moment is asked about.
        // The art lookups are kept per game; one made with the store switched
        // off found less than it would now, so they are made again.
        if (_onlineArtApplied != _settings.OnlineGameArt)
        {
            _onlineArtApplied = _settings.OnlineGameArt;
            GameArt.Forget();
        }

        string updateCheck = _settings.CheckForUpdates ? _settings.UpdateRepository.Trim() : string.Empty;
        if (updateCheck != _updateCheckApplied)
        {
            _updateCheckApplied = updateCheck;
            _updateSoon.Stop();
            if (updateCheck.Length > 0)
                _updateSoon.Start();
            _versions?.RefreshUpdate();
        }

        // The pinned width was measured from the old font and column widths, so
        // it has to be measured again - once typing pauses. Measuring lays out
        // every row there is, folded or not, and doing that on each keystroke
        // in the settings window made typing in it visibly lag.
        //
        // Not before the sensor lists exist, though: measuring without them
        // would pin a width too narrow for them, and the startup path that
        // normally does this would then find the width already pinned and leave
        // it that way.
        //
        // The hotkeys wait for the pause too: typed a key at a time,
        // "Ctrl+Shift+F12" passes through "Ctrl+Shift+F" and "Ctrl+Shift+F1",
        // and each of those would be registered - taken from every other
        // program - for the moment it lasted.
        _relayout.Stop();
        _relayout.Start();
    }

    /// <summary>
    /// What ApplySettings leaves until typing pauses: the width re-measure
    /// and the hotkeys.
    /// </summary>
    private void OnSettingsSettled()
    {
        _relayout.Stop();
        RegisterHotkeys();

        if (_detailsBuilt)
            RelockWidth();
    }

    /// <summary>Drops the pinned width and measures it again. See <see cref="ApplySettings"/>.</summary>
    private void RelockWidth()
    {
        _widthLocked = false;
        Width = double.NaN;
        LockPanelWidth();
    }

    /// <summary>
    /// (Re)registers the screenshot and FPS overlay hotkeys from the settings.
    /// A failure - the combination taken by another program, or not a
    /// combination at all - goes in the tooltip rather than a dialog: nothing
    /// else about the widget is wrong, and the settings window shows what was
    /// typed.
    /// </summary>
    private void RegisterHotkeys()
    {
        // | rather than ||, so the second is registered even when the first changed.
        bool changed =
            Reregister(_screenshotHotkey, _settings.ScreenshotHotkey,
                       ref _registeredHotkey, ref _hotkeyNote, "Screenshot hotkey")
            | Reregister(_overlayHotkey, _settings.FpsOverlayHotkey,
                         ref _registeredOverlayHotkey, ref _overlayHotkeyNote, "FPS overlay hotkey");

        if (changed)
            UpdateTooltip();
    }

    /// <summary>
    /// One hotkey of <see cref="RegisterHotkeys"/>. Does nothing - and says so
    /// - when the text is the one already registered, so unchanged settings
    /// don't take the key away from Windows and hand it back.
    ///
    /// Only a combination Windows took counts as registered. One that was
    /// refused - held by another program at logon, say - used to be recorded
    /// all the same and never tried again, so the hotkey stayed dead until the
    /// setting was changed; now every call tries it again (see TrackGame).
    /// True when the tooltip's note changed.
    /// </summary>
    private static bool Reregister(GlobalHotkey? hotkey, string gesture,
                                   ref string? registered, ref string? note, string name)
    {
        if (hotkey is null || registered == gesture)
            return false;

        string? error = hotkey.Register(gesture);
        registered = error is null ? gesture : null;

        string? wanted = error is null ? null : $"{name}: {error}";
        bool changed = wanted != note;
        note = wanted;
        return changed;
    }
}
