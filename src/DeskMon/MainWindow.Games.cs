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

// Game detection, the session it records and the game title - split out of MainWindow.xaml.cs by area.
public partial class MainWindow
{
    // --- Game detection ---------------------------------------------------

    /// <summary>
    /// Decides whether a game is running and, if so, which process it is.
    ///
    /// Tracking is sticky: once a fullscreen app has been spotted it stays the
    /// tracked game until that process exits, so clicking the widget or tabbing
    /// out doesn't make the FPS section flicker away while the game is still up.
    /// </summary>
    private void UpdateGameState()
    {
        // First, because quitting the game is the only thing that ends a
        // session and it has to be seen wherever it happens - including long
        // after tracking let go of it, which is what Alt+Tab out and then
        // quitting from the desktop looks like. Before the rest, so a pid
        // Windows has handed to something new can never be mistaken for the
        // session still being open.
        //
        // Not ended on the spot, though: kept open for RelaunchGrace in case
        // the game comes back - see BeginOrResumeSession for the way back.
        // Its line is written now all the same, so it is in the history the
        // moment the game is gone instead of three minutes later; a game that
        // does come back takes it out again. The end written is still the
        // moment it exited.
        if (_sessionProcess is not null && _sessionExitedAt is null && SessionProcessExited())
        {
            _sessionExitedAt = _sessionProcess.ExitTime ?? DateTime.Now;
            LogExitedSession();
        }

        if (_sessionExitedAt is { } exitedAt && Elapsed(exitedAt, DateTime.Now) >= RelaunchGrace)
            FinishSession();

        var foreground = ForegroundState.Inspect(_handle);
        bool isGame = false;
        bool listed = false;
        bool measurable = foreground.Pid != 0 && foreground.Pid != _ownPid;

        // The name cache is by pid, and Windows hands an exited process's pid
        // to new ones. Forgotten whenever nothing measurable is in front - the
        // desktop, a DeskMon window - which is what follows a game quitting, so
        // a program given the old game's pid is looked up afresh.
        if (!measurable)
            _namedPid = 0;

        // Asked first, and whatever the window looks like: the list exists for
        // the games the fullscreen test below can't see, played in a window.
        if (measurable && IsListedGame(foreground.Pid))
        {
            isGame = true;
            listed = true;
        }
        else if (foreground.IsFullscreen && measurable)
        {
            // Answering this needs the executable's name, so the answer is kept
            // for as long as that process stays in front: a fullscreen video
            // would otherwise re-ask on every single tick.
            // The tracked game passed the NotGames test when it was picked up,
            // so it isn't asked again: that test opens the process by pid,
            // which enumerates every process on the machine, and this runs on
            // every tick for as long as the game is in front.
            if (_inGame && foreground.Pid == _gamePid)
                isGame = true;
            else if (foreground.Pid == _rejectedPid)
                isGame = false;
            else if (IsNotAGame(foreground.Pid))
                _rejectedPid = foreground.Pid;
            else
                isGame = true;
        }
        else
        {
            _rejectedPid = 0;   // nothing fullscreen in front; decide afresh next time
        }

        if (isGame)
        {
            // Picked up a tick later, once its name is known - see NameReady.
            if ((_inGame && foreground.Pid == _gamePid) || NameReady(foreground.Pid))
                TrackGame(foreground.Pid, listed);
            return;
        }

        // Nothing in front counts as a game - but a tracked game can still be
        // running behind whatever is, so stickiness is only given up once the
        // game's own window goes away. Deliberately reached for an excluded app
        // too, or a game that exited behind a fullscreen video would stay in the
        // GAME section until something else happened.
        if (_inGame && (HasGameExited() || !TrackedWindowStillFullscreen(foreground.IsFullscreen)))
            StopTrackingGame();
    }

    /// <summary>
    /// Whether this process is on the "never a game" list in settings.json.
    ///
    /// The window tests in <see cref="ForegroundState"/> cannot help here: a
    /// fullscreen YouTube video has no title bar and covers the monitor, which
    /// is exactly what a game looks like. Only the name of the program tells
    /// them apart, so this is a list rather than a rule.
    /// </summary>
    private bool IsNotAGame(int pid) => IsOnList(pid, _settings.NotGames);

    /// <summary>
    /// Whether this process is on the "always a game" list - for games played
    /// in a window, which the fullscreen test never picks up.
    /// </summary>
    private bool IsListedGame(int pid) => IsOnList(pid, _settings.AlwaysGames);

    /// <summary>
    /// Whether the process's executable is named on <paramref name="names"/>.
    /// An empty list answers without looking the process up at all.
    /// </summary>
    private bool IsOnList(int pid, List<string>? names)
    {
        if (names is null || names.Count == 0 || ProcessNameOf(pid) is not { } name)
            return false;

        foreach (string entry in names)
        {
            // Task Manager shows "Arc.exe", so accept it written either way.
            string candidate = entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? entry[..^4]
                : entry;

            if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>The process's name without ".exe", or null if it can't be opened. See <see cref="_namedPid"/>.</summary>
    private string? ProcessNameOf(int pid)
    {
        if (pid == _namedPid)
            return _namedProcess;

        _namedPid = pid;
        try
        {
            using var process = Process.GetProcessById(pid);
            _namedProcess = process.ProcessName;   // no extension, and cheaper than MainModule
        }
        catch
        {
            _namedProcess = null;
        }

        return _namedProcess;
    }

    /// <summary>
    /// Whether the tracked game still owns a screen. Stickiness exists so that
    /// clicking the widget doesn't drop game mode while the game is still up -
    /// but it must not outlive the game's fullscreen window, or a window that
    /// was misread as a game would hold game mode until the process exited,
    /// which for something like Explorer is never.
    ///
    /// When the window can't be inspected the answer is "yes": dropping a real
    /// game by mistake is worse than keeping it a little too long.
    /// </summary>
    /// <param name="foregroundFullscreen">
    /// What this tick's ForegroundState.Inspect found - passed in rather than
    /// inspected again, which looked the whole screen over twice a tick while
    /// tabbed out of a game.
    /// </param>
    private bool TrackedWindowStillFullscreen(bool foregroundFullscreen)
    {
        if (_gameProcess is null)
            return true;

        try
        {
            IntPtr window = GameWindow();

            if (window == IntPtr.Zero)
                return true;

            // A listed game never needed to be fullscreen to count, so it
            // counts for as long as its window is on screen - clicking past a
            // windowed game to another program leaves it measured, as tabbing
            // out of a borderless one does. Minimised, it is put away.
            if (_gameListed)
                return !IsIconic(window);

            // Exclusive-fullscreen games still report a window covering the
            // monitor, so this holds for them too.
            return ForegroundState.IsFullscreenLike(window)
                   || foregroundFullscreen;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Cheap: asks the handle opened when the game was first seen.</summary>
    private bool HasGameExited()
    {
        if (_gameProcess is null)
            return true;

        return HasExited(_gameProcess);
    }

    /// <summary>
    /// Whether a process has gone. HasExited can throw for a process very much
    /// alive, when anti-cheat refuses the handle it asks for; counted as gone,
    /// that ended the session on its first tick. So on an error, whether the
    /// id is still running decides - which a reused id can get wrong for as
    /// long as that process lasts, but only in this already rare case.
    /// </summary>
    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch
        {
            try
            {
                using var same = Process.GetProcessById(process.Id);
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    private void TrackGame(int pid, bool listed)
    {
        // Before the early return: a game first seen fullscreen can turn out
        // to be listed too, the moment it is windowed.
        _gameListed = listed;

        if (_gamePid == pid && _inGame)
            return;   // already measuring this one

        if (_inGame)
            StopTrackingGame(refresh: false);   // a different fullscreen app took over

        _gamePid = pid;
        try
        {
            _gameProcess = Process.GetProcessById(pid);
            _gameName = CachedFriendlyName(_gameProcess);
        }
        catch
        {
            _gameProcess = null;
            _gameName = null;
        }

        _inGame = true;
        UpdateDrift();   // each step redraws the whole widget - not worth it over a game

        // A hotkey Windows refused earlier is tried again now - a game is
        // when the screenshot and overlay keys are wanted. Does nothing for
        // ones already registered.
        RegisterHotkeys();
        ApplyOpacity();   // fade back, so the panel stops competing with the game
        ApplyLayout();    // the game's folded sections, if it has its own

        // Starts the history's clock, or carries on with a session this is
        // merely a return to.
        bool newSession = BeginOrResumeSession(pid, _gameName);

        // Title the section after what is actually running: "GAME The Witcher 3",
        // or "GAME: The Witcher 3" if the heading is set to "GAME:".
        UpdateGameTitle();

        // PauseWhenFullscreen hides the widget for the whole game, so there is
        // no FPS row to fill. Measuring anyway would spend a child process and
        // an ETW trace session on a number nobody can see - which is the exact
        // overhead that setting is chosen to avoid.
        if (_settings.MeasureFps && !_settings.PauseWhenFullscreen)
            _fps.Start(pid, _settings.PresentMonPath, LoadingLockFor(_sessionGame), MenuAboveFor(_sessionGame));

        // Placed by this game's window, so it lands on the monitor being played on.
        _overlayAnchor = IntPtr.Zero;

        // The lowest FPS starts over: the overlay outlives a game, and the
        // last game's worst moment would otherwise show over this one.
        _overlay?.ResetLowest();
        UpdateOverlay();

        // Start the peaks over, so they describe this game rather than
        // everything that has happened since logon. Only for a new session:
        // clearing them on the way back from an Alt+Tab would leave both the
        // panel and the history reporting the worst of the stretch played after
        // tabbing back, as though the hour before it had never happened.
        if (newSession)
        {
            foreach (var row in _rows)
                row.ResetPeak();

            // Free the heap right when the game wants memory - once per game,
            // not on every return from Alt+Tab: it is a full blocking,
            // compacting collection, too costly to repeat each time. After the
            // tick rather than in it, on top of everything else a game's start
            // does there, and the rows' first draw.
            //
            // Skipped on a busy disk, as the young collection in the tick is:
            // a game start usually is one, and a smaller forced collection
            // took 22 s on such a disk with every window stopped behind it.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!_diskBusy)
                    TrimMemory();
            }));
        }
        UpdateTooltip();

        // Bring up this game's notepad. ShowFor deliberately does not activate
        // the window: taking focus here would tab the player out of the game
        // they just launched.
        // Through Open: this runs in the tick, where a notes window that can't
        // be made would otherwise fail on every game start.
        //
        // Posted out of the tick, and the notes file read on a worker first
        // (ShowForAsync): loading notes full of screenshots inside the tick
        // froze every window right as the game launched. Checked again when
        // it runs, in case the game was already left by then.
        string? game = _gameName;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_inGame || _gamePid != pid)
                return;

            if (_settings.AutoOpenNotesWithGame)
                Open("notes window", () => _ = ShowNotesForGameAsync(game));
            else if (_notes is not null)
                _ = ShowNotesForGameAsync(game);   // already open: at least switch it over
        }));
    }

    /// <summary>The notes' ShowForAsync with its errors logged - nothing waits on it.</summary>
    private async Task ShowNotesForGameAsync(string? game)
    {
        try
        {
            await Notes().ShowForAsync(game);
        }
        catch (Exception ex)
        {
            App.Log("opening the notes for a game", ex);
        }
    }

    /// <summary>The process whose friendly name was last worked out - by pid and start time, as pids are reused - and the name.</summary>
    private int _friendlyPid;
    private DateTime _friendlyStart;
    private string? _friendlyName;

    /// <summary>
    /// The process's own name, for a process whose start time can't be read
    /// (_friendlyStart is then default) - what tells it from another program
    /// given the same pid later. Null when the start time was read.
    /// </summary>
    private string? _friendlyExe;

    /// <summary>The process's name without ".exe", or null when it has gone.</summary>
    private static string? ExeNameOf(Process process)
    {
        try { return process.ProcessName; }
        catch { return null; }
    }

    /// <summary>
    /// <see cref="FriendlyName"/>, worked out once per process. It reads the
    /// executable's version info through MainModule, which lists every module
    /// in the game - hundreds - on the UI thread, and throws for a process an
    /// anti-cheat protects. Tracking starts again on every return from
    /// Alt+Tab, so that happened each time the game came back to the front.
    /// </summary>
    private string? CachedFriendlyName(Process process)
    {
        DateTime started;
        try
        {
            started = process.StartTime;
        }
        catch
        {
            // No start time - anti-cheat refusing the handle. Kept by pid and
            // process name instead: not kept at all, the exe's version info was
            // read on the UI thread at every return to the game, the very stall
            // the worker lookup in NameReady is there to avoid. The name tells
            // a program given the pid later apart, if not a new copy of the game.
            string? exe = ExeNameOf(process);
            if (process.Id != _friendlyPid || _friendlyStart != default || exe is null || exe != _friendlyExe)
            {
                _friendlyName = FriendlyName(process);
                _friendlyPid = process.Id;
                _friendlyStart = default;
                _friendlyExe = exe;
            }
            return _friendlyName;
        }

        if (process.Id != _friendlyPid || started != _friendlyStart)
        {
            _friendlyName = FriendlyName(process);
            _friendlyPid = process.Id;
            _friendlyStart = started;
            _friendlyExe = null;
        }

        return _friendlyName;
    }

    /// <summary>The process a name is being worked out for, and the last one that has been, found or not.</summary>
    private int _namingPid, _namedTriedPid;

    /// <summary>
    /// Whether the process's name has been looked up, starting that off on a
    /// worker when it hasn't. FileVersionInfo opens the game's exe, which goes
    /// through the disk and the antivirus, and inside the tick that was part
    /// of the seconds every window stalled as a game started. A game can wait
    /// a tick to be picked up; the name is then the cached one.
    /// </summary>
    private bool NameReady(int pid)
    {
        if (pid == _friendlyPid || pid == _namedTriedPid)
            return true;

        if (pid != _namingPid)
        {
            _namingPid = pid;
            _ = LookUpNameAsync(pid);
        }

        return false;
    }

    private async Task LookUpNameAsync(int pid)
    {
        try
        {
            // The name looked up even without a start time: giving up there
            // left CachedFriendlyName to read the exe on the UI thread instead.
            // Kept by process name then, as CachedFriendlyName does.
            var (started, name, exe) = await Task.Run(() =>
            {
                using var process = Process.GetProcessById(pid);
                DateTime? start = null;
                try { start = process.StartTime; } catch { /* refused - see above */ }
                return (start, FriendlyName(process), start is null ? ExeNameOf(process) : null);
            });

            _friendlyPid = pid;
            _friendlyStart = started ?? default;
            _friendlyExe = exe;
            _friendlyName = name;
        }
        catch
        {
            // Gone: CachedFriendlyName does what it can as tracking starts.
        }
        finally
        {
            _namedTriedPid = pid;
            if (_namingPid == pid)
                _namingPid = 0;
        }
    }

    /// <summary>
    /// A readable name for the game, preferring what the publisher put in the
    /// executable ("The Witcher 3: Wild Hunt") over the file name ("witcher3").
    /// Falls back through the window title to the process name, since neither
    /// version info nor a window title is guaranteed to exist.
    /// </summary>
    private static string? FriendlyName(Process process)
    {
        try
        {
            // From the exe's path rather than MainModule: that lists every
            // module in the game - hundreds - on the UI thread, and is refused
            // by anti-cheat, while the path needs only the limited query right.
            string? path = SteamPlaytime.ExePath(process.Id);
            string? description = path is null ? null : FileVersionInfo.GetVersionInfo(path).FileDescription;

            // NW.js games - RPG Maker MV and MZ among them - ship the runtime
            // unchanged, so the version info only says "nwjs" and every one
            // of them was filed under that. The window title is the game's
            // own; "RPG Maker MZ" only when there is none to go by.
            if (string.Equals(description?.Trim(), "nwjs", StringComparison.OrdinalIgnoreCase))
            {
                string title = process.MainWindowTitle;
                return string.IsNullOrWhiteSpace(title) ? "RPG Maker MZ" : Shorten(title);
            }

            if (!string.IsNullOrWhiteSpace(description))
                return Shorten(description);
        }
        catch
        {
            // Protected or cross-architecture process; the fallbacks still work.
        }

        try
        {
            string title = process.MainWindowTitle;
            if (!string.IsNullOrWhiteSpace(title))
                return Shorten(title);
        }
        catch { }

        try
        {
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Keeps a long name from stretching the widget. The title also trims with
    /// an ellipsis in the UI; this just stops anything absurd reaching it.
    /// </summary>
    private static string Shorten(string value)
    {
        value = value.Trim();
        return value.Length <= 32 ? value : value[..31].TrimEnd() + "…";
    }

    /// <summary>
    /// Gives up tracking. Deliberately says nothing to the history: this runs
    /// every time you tab out of a game, and writing a line here is exactly how
    /// one evening used to end up as a column of sessions in the notes.
    /// </summary>
    private void StopTrackingGame(bool refresh = true)
    {
        // Before _fps.Stop(), which forgets the frame counts this session's
        // average is built from.
        HarvestFrames();
        _fps.Stop();

        _gameProcess?.Dispose();
        _gameProcess = null;
        _gameName = null;
        _gamePid = 0;
        _inGame = false;
        UpdateDrift();
        _gameListed = false;
        _namedPid = 0;   // the game may have exited, freeing its pid - see UpdateGameState
        UpdateGameTitle();
        ApplyOpacity();
        ApplyLayout();

        _overlayAnchor = IntPtr.Zero;
        UpdateOverlay();   // goes with the game

        // A session whose process could never be opened cannot be watched for
        // an exit, so tracking letting go of it is the only end it will ever
        // get. Without this it would sit there open and swallow the next one.
        if (_sessionPid != 0 && _sessionProcess is null)
            FinishSession();

        // Back to the general notes now that no game is running. SwitchTo, not
        // ShowFor: the notes that were open should change, but a closed window
        // must not spring open just because a game exited. Not with refresh
        // off: another game is taking over, or DeskMon is closing.
        if (refresh)
        {
            _ = ShowGeneralNotesAsync();
            UpdateTooltip();
        }
    }

    /// <summary>
    /// The notes window on General with the file read off the tick - see
    /// NotesWindow.SwitchToAsync - unless a game started while it was read.
    /// </summary>
    private async Task ShowGeneralNotesAsync()
    {
        try
        {
            if (_notes is { } notes)
                await notes.SwitchToAsync(null, () => !_inGame);
        }
        catch (Exception ex)
        {
            App.Log("switching the notes to General", ex);
        }
    }

    /// <summary>
    /// What follows the GAME heading: the game and how long it has been played
    /// in all - "Dawnwalker (playtime: 13.3 hours)" - or N/A with no game.
    ///
    /// The time is the history plus the session running now, so it counts up
    /// while you play instead of jumping when you quit. Cheap enough to call
    /// every tick: SetSuffix only redraws when the text actually changed, which
    /// in tenths of an hour is every six minutes.
    /// </summary>
    /// <summary>The heading as last built, for the game name and whole minute it was built for - see UpdateGameTitle.</summary>
    private string? _titleFor, _titleText;
    private long _titleMinute;

    private void UpdateGameTitle()
    {
        string title = NoGameTitle;

        if (_inGame && _gameName is { } name)
        {
            // The name alone for something in front of the game whose session
            // is open - an overlay - rather than "(playtime: 0 min)": it has no
            // session of its own, so zero would be a made-up figure.
            // The name alone, too, while the playtime is still being looked up.
            if (_sessionPid == _gamePid && _sessionPlayedKnown)
            {
                // Built again only when the minute moves - the finest the
                // playtime is ever written in - rather than a new string
                // every tick for a heading that changes every few minutes.
                var played = _sessionPlayedBefore + Elapsed(_sessionStartedAt, DateTime.Now);
                long minute = (long)played.TotalMinutes;
                if (!ReferenceEquals(name, _titleFor) || minute != _titleMinute || _titleText is null)
                {
                    _titleFor = name;
                    _titleMinute = minute;
                    _titleText = $"{name} (playtime: {GamePlaytime.Describe(played)})";
                }
                title = _titleText;
            }
            else
            {
                title = name;
            }
        }

        foreach (var section in _gameSections)
            section.SetSuffix(title);
    }

    /// <summary>
    /// Opens a session for <paramref name="pid"/>, or keeps the one already
    /// open for it. True when this is a new one.
    ///
    /// The pid test is the whole point. Tracking is taken up again every time
    /// you come back to a game, so this runs many times over one evening, and
    /// before sessions were told apart from tracking each of those runs ended
    /// up as its own summary line - every one of them timing nothing but the
    /// stretch the panel happened to be watching.
    /// </summary>
    private bool BeginOrResumeSession(int pid, string? game)
    {
        // Not while it waits after an exit: Windows reuses pids, and a new
        // program given the old number is not the game coming back.
        if (_sessionPid == pid && _sessionExitedAt is null)
            return false;   // the same game, back in front

        // The same game under a new pid - it restarted itself, or a launcher
        // handed over to it. The session carries on with the new process; the
        // minute it took to restart counts as played.
        if (_sessionPid != 0 && game is not null
            && string.Equals(game, _sessionGame, StringComparison.OrdinalIgnoreCase))
        {
            TakeBackLoggedLine();
            WatchSessionProcess(pid);
            return false;
        }

        // Something else fullscreen in front while the game still runs behind
        // it - an overlay such as NVIDIA's Alt+Z, Game Bar, a window tabbed to.
        // It used to end the session there and then, and tabbing back to the
        // game started a second one. The session ends when the game does; the
        // newcomer is shown on the widget but not logged meanwhile.
        if (_sessionPid != 0 && _sessionProcess is not null && _sessionExitedAt is null)
            return false;

        FinishSession();    // a different game: whatever was open is over

        _sessionPid = pid;
        _sessionGame = game;
        _sessionStartedAt = DateTime.Now;
        _sessionStats = new FrameStats();
        _timeline = new SessionTimeline(_sessionStartedAt);
        _bottleneck = new Bottleneck();
        _pingAtStart = _ping.Totals;
        _routerAtStart = _router.Totals;
        _lag = new LagWatch();
        _sessionEnergyWh = null;
        _lastEnergyAt = default;
        _sessionDriver = _sessionBuild = null;

        // Off the tick: the registry read is quick, but the tick is what the
        // game's first seconds are measured on. And the look at what else is
        // running, a while in - see CheckAlongsideAsync.
        _ = ReadSessionVersionsAsync(_sessionStartedAt);
        if (game is not null && _settings.GameStartCheck)
            _ = CheckAlongsideAsync(game, pid, _sessionStartedAt);

        // Read once per session: the log can't gain a line for this game while
        // its own session is still the one open, and Steam only adds this
        // session to its count when the game closes. The same choice of source
        // as the session history makes - see GamePlaytime.
        _sessionPlayedBefore = TimeSpan.Zero;
        _sessionPlayedKnown = game is null;
        if (game is not null)
            _ = LookUpPlayedBeforeAsync(game, pid);

        WatchSessionProcess(pid);
        return true;
    }

    /// <summary>
    /// Counts lookups, so one finishing after its session has been replaced
    /// by another doesn't put the old game's hours on the new game's heading.
    /// </summary>
    private int _playedLookup;

    /// <summary>
    /// Whether <see cref="_sessionPlayedBefore"/> holds the looked-up figure
    /// yet. Until it does, the heading shows the game's name alone: "(playtime:
    /// 2 min)" for a game with 140 hours would be a wrong figure for a moment.
    /// </summary>
    private bool _sessionPlayedKnown;

    /// <summary>
    /// The new session's game's playtime, looked up on a worker thread. Done
    /// inline, it parsed every Steam manifest in the library, queried GOG
    /// Galaxy's database and read the save files on the UI thread - inside the
    /// polling tick, and so freezing every DeskMon window just as the game
    /// started. The ids it finds are written to the settings back here, on the
    /// UI thread they belong to.
    /// </summary>
    private async Task LookUpPlayedBeforeAsync(string game, int pid)
    {
        int ticket = ++_playedLookup;
        try
        {
            var found = await Task.Run(() => GamePlaytime.Look(game, _settings, _sessions, pid));
            GamePlaytime.Remember(game, _settings, found.SteamFromProcess, found.GogFromProcess);

            if (ticket != _playedLookup || !string.Equals(_sessionGame, game, StringComparison.OrdinalIgnoreCase))
                return;

            _sessionPlayedBefore = found.Playtime.Time;
            _sessionPlayedKnown = true;
            UpdateGameTitle();
        }
        catch (Exception ex)
        {
            // Only the heading's figure is lost; the session itself is logged regardless.
            App.Log("looking up playtime", ex);
        }
    }

    /// <summary>
    /// The driver and Windows build for the session's line, read on a worker
    /// thread. <paramref name="session"/> is the session's start, so a read
    /// that finishes after its session has been replaced is dropped rather
    /// than put on the next one.
    /// </summary>
    private async Task ReadSessionVersionsAsync(DateTime session)
    {
        try
        {
            string? gpu = _hub?.GpuName;
            var (driver, build) = await Task.Run(() => Hardware.SystemInfo.QuickVersions(gpu));
            if (session != _sessionStartedAt || _sessionPid == 0)
                return;

            // Spaces out: a part of the line is split at " · ", and read back
            // as one word after "driver" - see SessionRecord.
            _sessionDriver = driver?.Replace(" ", string.Empty);
            _sessionBuild = build?.Replace(" ", string.Empty);
        }
        catch (Exception ex)
        {
            App.Log("reading the driver for a session", ex);   // the line goes without them
        }
    }

    /// <summary>How long into a session before looking at what else is running: past the game's own loading.</summary>
    private static readonly TimeSpan AlongsideCheckAfter = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Once per session, a while in: one quiet notification if something heavy
    /// is running beside the game - a browser holding gigabytes, Windows Update
    /// or a Defender scan eating CPU - since that is the usual answer to "why
    /// does it stutter tonight". Nothing at all when nothing stands out.
    /// See GameStartCheck for what counts.
    /// </summary>
    private async Task CheckAlongsideAsync(string game, int pid, DateTime session)
    {
        try
        {
            await Task.Delay(AlongsideCheckAfter);
            if (session != _sessionStartedAt || _sessionPid == 0)
                return;   // the game has gone, or another took its place

            var found = await Task.Run(() => Sensors.GameStartCheck.Run(_sessionPid));
            if (session != _sessionStartedAt || found.Count == 0)
                return;

            _tray?.Notify("DeskMon", $"Running alongside {game}: {string.Join("  ·  ", found)}", warning: false);
        }
        catch (Exception ex)
        {
            App.Log("checking what runs beside the game", ex);
        }
    }

    /// <summary>
    /// Adds this tick's CPU and GPU power to the session's energy: watts times
    /// the real time since the last reading, so the slower in-game interval
    /// counts as much as it should. Only while the game is running - not the
    /// minute an exited game is waited on - and a gap of three missed readings
    /// (the PC locked or asleep) is not filled in with a guess.
    /// </summary>
    private void AddSessionEnergy(SensorSnapshot snapshot)
    {
        if (_sessionPid == 0 || _sessionExitedAt is not null)
            return;

        var now = DateTime.Now;
        var since = now - _lastEnergyAt;
        _lastEnergyAt = now;

        if (snapshot.CpuPower is null && snapshot.GpuPower is null)
            return;

        // A gap is three readings missed, and never under 10 s: a fixed 10 s
        // skipped every reading for anyone with the game interval set that
        // slow, and the session logged no energy at all.
        var gap = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(10).Ticks, _timer.Interval.Ticks * 3));
        if (since <= TimeSpan.Zero || since > gap)
            return;   // the first reading, or after a gap: only a start point

        double watts = (snapshot.CpuPower ?? 0) + (snapshot.GpuPower ?? 0);
        _sessionEnergyWh = (_sessionEnergyWh ?? 0) + watts * since.TotalHours;
    }

    /// <summary>
    /// Points the open session at <paramref name="pid"/>: a new session's
    /// game, or the same game come back as a new process.
    ///
    /// A handle of the session's own, because tracking disposes its handle the
    /// moment you tab out - and the exit this one is held for usually happens
    /// long after that.
    /// </summary>
    private void WatchSessionProcess(int pid)
    {
        _sessionProcess?.Dispose();
        _sessionPid = pid;
        _sessionExitedAt = null;

        // Null if it has gone already: see the fallback in StopTrackingGame.
        _sessionProcess = ProcessWatch.Open(pid);
    }

    /// <summary>
    /// Ends the open session and writes its line. Does nothing when there is
    /// none, so callers never have to check.
    /// </summary>
    /// <param name="note">
    /// Added to the line when the session is being closed for some reason other
    /// than the game quitting, so that a short line is not read months later as
    /// a short evening.
    /// </param>
    private void FinishSession(string? note = null)
    {
        if (_sessionPid == 0)
            return;

        _lastCheckpoint = default;

        // Whatever the monitor still holds belongs to this session - usually
        // nothing, since tracking normally stops first, but quitting straight
        // out of a game ends the session while PresentMon is still counting.
        HarvestFrames();

        string? game = _sessionGame;
        var started = _sessionStartedAt;

        // The game's own exit time in preference to "now": a game quit while
        // the machine was locked is only noticed when polling resumes, and the
        // hours in between were not time played. Nor were the minutes spent
        // waiting to see whether it would restart.
        var ended = _sessionExitedAt ?? _sessionProcess?.ExitTime ?? DateTime.Now;

        // A game that had already quit was not cut short by DeskMon closing
        // while its session waited out RelaunchGrace.
        if (_sessionExitedAt is not null)
            note = null;
        _sessionExitedAt = null;

        var frames = _sessionStats;
        var extras = SessionExtras();
        var timeline = _timeline;
        _timeline = null;
        _bottleneck = null;

        _sessionProcess?.Dispose();
        _sessionProcess = null;
        _sessionGame = null;
        _sessionPid = 0;
        _sessionStats = new FrameStats();
        _sessionEnergyWh = null;
        _sessionDriver = _sessionBuild = null;

        // Written when the game quit, and it never came back - see
        // LogExitedSession. A second line now would log the session twice.
        bool alreadyLogged = _loggedLine is not null;
        _loggedLine = null;

        // Nothing to file it under, switched off, or too short to count.
        if (!alreadyLogged && _settings.LogSessionToFile && game is not null
            && Elapsed(started, ended) >= ShortestLoggedSession)
        {
            // Queued, not written here: this runs in the tick, and a busy disk
            // froze every window as the game quit. The windows redraw once it lands.
            // The timeline first, so it is on disk by the time the line's
            // RefreshAfterSession redraws the history and looks for it.
            if (timeline is not null)
                _sessions.SaveTimelineLater(game, timeline);
            _sessions.AppendLater(game, DescribeSession(started, ended, frames, extras, note), RefreshAfterSession);
        }

        // Ended properly, logged or not: there is nothing left to recover.
        // Last, behind the append on the same writer, as in LogExitedSession:
        // first, a flush timing out at exit lost the checkpoint and the line both.
        _sessions.ClearOpenSession();
    }

    /// <summary>
    /// The line in the log for the session waiting out RelaunchGrace, written
    /// when its game quit; null while the game runs, or if nothing was written.
    /// Kept so the game coming back can take it out again.
    /// </summary>
    private string? _loggedLine;

    /// <summary>
    /// Writes the session's line the moment its game is seen to have quit,
    /// rather than once RelaunchGrace is over: three minutes of an empty
    /// history after quitting read as the session not having been logged at
    /// all. The session itself stays open for the grace - see
    /// TakeBackLoggedLine for a game that comes back.
    /// Under FinishSession's rules: nothing when logging is off or the session
    /// is too short - FinishSession then decides as it always did.
    /// </summary>
    private void LogExitedSession()
    {
        if (_sessionGame is null || _sessionExitedAt is not { } ended || !_settings.LogSessionToFile)
            return;
        if (Elapsed(_sessionStartedAt, ended) < ShortestLoggedSession)
            return;

        // What HarvestFrames would add, without taking it, as CheckpointSession
        // does: harvesting here and again when tracking stops would count the
        // game's frames twice.
        var frames = _sessionStats.Copy();
        if (_gamePid == _sessionPid)
            frames.Add(_fps.SessionTotals);

        string line = DescribeSession(_sessionStartedAt, ended, frames, SessionExtras(), null);

        // Queued on the writer, off the tick - see FinishSession. Counted as
        // logged straight away: a write that fails after all is in error.log,
        // which beats the tick waiting on the disk to find out.
        // The timeline as it stands - the game has gone, so nothing more
        // comes in unless it is back within the grace and the session goes on.
        if (_timeline is not null)
            _sessions.SaveTimelineLater(_sessionGame, _timeline);

        _loggedLine = line;
        _sessions.AppendLater(_sessionGame, line, RefreshAfterSession);

        // Behind the append on the same writer: the line is in the log by the
        // time the saved copy goes, so a crash in between can't lose it, and a
        // recovery after one can't add it twice.
        _sessions.ClearOpenSession();

        AskForNote(_sessionGame, line);
    }

    /// <summary>The "Anything to note?" card on screen, if any - one at a time.</summary>
    private SessionNotePrompt? _notePrompt;

    /// <summary>
    /// The panel as it is seen on screen: the window less the room it keeps
    /// round the panel for the glow (UiTheme.GlowRoom). Lined up with the
    /// window instead, the note card stood that much further off than it looked.
    /// </summary>
    private Rect VisiblePanel()
    {
        var room = Panel.Margin;
        return new Rect(Left + room.Left, Top + room.Top,
                        Math.Max(0, ActualWidth - room.Left - room.Right),
                        Math.Max(0, ActualHeight - room.Top - room.Bottom));
    }

    /// <summary>
    /// The card asking for a note on the session just logged - see
    /// SessionNotePrompt. Here, where the line is written as the game quits,
    /// so it comes while the evening is fresh, and only for a session long
    /// enough to be logged. Not while another game has already taken the
    /// screen: the card would sit over it.
    /// </summary>
    private void AskForNote(string game, string line)
    {
        if (!_settings.AskNoteAfterGame || (_inGame && _gamePid != _sessionPid))
            return;
        if (SessionRecord.Parse(line) is not { } session)
            return;
        session.Game = game;   // for its score, which may use the game's own target

        string summary = $"{game}  ·  {SessionRecord.Describe(session.Length)}";
        if (session.AverageFps is double fps)
            summary += $"  ·  {fps:0} fps";
        if (PerformanceScore.For(session) is { } score)
            summary += $"  ·  score {score.Score}";

        string heading = $"Session {session.Start.ToString("ddd d MMM, HH:mm", System.Globalization.CultureInfo.InvariantCulture)}" +
                         $"–{session.End:HH:mm}  ·  {SessionRecord.Describe(session.Length)}";

        SaveTypedSessionNote();   // a card still up with a note typed in it is not thrown away for the new one
        _notePrompt?.Close();
        var prompt = new SessionNotePrompt(_theme, summary, VisiblePanel(), async note =>
        {
            // Said in the tray when it fails: the card is gone by then, and
            // a note typed and lost without a word would be worse than none.
            // Through the notes window only when there is one: otherwise the
            // file is all there is to write, and making the window for it
            // would load the notes for nothing.
            try
            {
                string? error = _notes is { } notes
                    ? await notes.AppendSessionNoteAsync(game, heading, note)
                    : await Task.Run(() => NotesWindow.AppendOrHold(_notesStore, _theme.AccentColor, game, heading, note));
                if (error is not null)
                {
                    _tray?.Notify("DeskMon", $"The session note couldn't be added to {game}'s notes: {error}.", warning: true);
                    _heldNotes.Start();
                }
                else
                    CountSessionNote();   // Storyteller's count - see Achievements
            }
            catch (Exception ex)
            {
                App.Log("adding a session note", ex);
                _tray?.Notify("DeskMon", $"The session note couldn't be added to {game}'s notes.", warning: true);
            }
        });
        // Locked to the widget's side: moved with it while it is dragged or
        // grows and shrinks - the GAME section folding away as the game quits
        // changes its height right after the card appears.
        void Follow(object? sender, EventArgs e) => prompt.Follow(VisiblePanel());
        LocationChanged += Follow;
        SizeChanged += Follow;
        prompt.Closed += (_, _) =>
        {
            LocationChanged -= Follow;
            SizeChanged -= Follow;
            if (ReferenceEquals(_notePrompt, prompt))
                _notePrompt = null;
        };
        _notePrompt = prompt;
        _notePromptFor = (game, heading);
        prompt.Show();
    }

    /// <summary>The game and heading the card on screen is for - see SaveTypedSessionNote.</summary>
    private (string Game, string Heading) _notePromptFor;

    /// <summary>
    /// A note typed into the card but not saved yet, saved now - for DeskMon
    /// going away, or a new card taking its place. It used to be closed with
    /// the rest and the note lost without a word. Waits for the disk: on the
    /// way out there is no later moment for a background write to finish in.
    /// </summary>
    private void SaveTypedSessionNote()
    {
        if (_notePrompt?.TakeTypedNote() is not { Length: > 0 } note)
            return;

        var (game, heading) = _notePromptFor;
        try
        {
            string? error = _notes is { } notes
                ? notes.AppendSessionNote(game, heading, note)
                : NotesWindow.AppendOrHold(_notesStore, _theme.AccentColor, game, heading, note);
            if (error is not null)
            {
                App.Log("adding a session note", error);
                _heldNotes.Start();
            }
            else
            {
                // Storyteller's count, as for a SAVE - it missed these. No
                // check: this is often the way out; the next check counts it.
                CountSessionNote(check: false);
            }
        }
        catch (Exception ex)
        {
            App.Log("adding a session note", ex);
        }
    }

    /// <summary>
    /// Tries the session notes that couldn't go in - see NotesStore.HoldNote -
    /// once a minute, and only while there are some: nothing says when a file
    /// is let go. Started by a failure, or at start for one a last run left.
    /// </summary>
    private readonly DispatcherTimer _heldNotes = new() { Interval = TimeSpan.FromMinutes(1) };

    /// <summary>
    /// One pass over the held notes. Stopped while it runs, so a slow pass
    /// can't overlap the next, and started again only if some are left.
    /// Caught in full as this is async void, on a timer in the UI thread.
    /// </summary>
    private async void AddHeldNotes()
    {
        _heldNotes.Stop();
        bool left = false;

        try
        {
            foreach (var note in await Task.Run(_notesStore.HeldNotes))
            {
                bool added = _notes is { } notes
                    ? await notes.AddHeldNoteAsync(note)
                    : await Task.Run(() => NotesWindow.AppendToFile(_notesStore, _theme.AccentColor, note.Game, note.Heading, note.Text) is null);

                if (added)
                {
                    _notesStore.LetGo(note);
                    _tray?.Notify("DeskMon", $"The kept session note is now in {note.Game}'s notes.", warning: false);
                }
                else
                {
                    left = true;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("adding a kept session note", ex);
            left = true;
        }

        if (left)
            _heldNotes.Start();
    }

    /// <summary>
    /// The game came back within RelaunchGrace, so the session carries on:
    /// the line written when it quit comes out of the log, and one line for
    /// the whole stretch is written when it really ends.
    /// </summary>
    private void TakeBackLoggedLine()
    {
        if (_loggedLine is not { } line || _sessionGame is null)
            return;

        _loggedLine = null;

        // The card asked about a session that turns out not to be over: left
        // up, it sat over the game and a second came when it really quit.
        // Anything already typed is kept, under the heading it was asked with.
        SaveTypedSessionNote();
        _notePrompt?.Close();

        // On the writer, behind the append that wrote it - see SessionHistory.DeleteLater.
        if (SessionRecord.Parse(line) is { } logged)
            _sessions.DeleteLater(_sessionGame, logged, RefreshAfterSession);
    }

    /// <summary>
    /// The notepad shows the last session under the notes, and the history
    /// window lists them, so both are redrawn whenever the log changes.
    ///
    /// Guarded, because this runs inside the polling tick, and an error on
    /// the UI thread shuts DeskMon down: a fault in redrawing either window
    /// must not take the widget away - perhaps in the middle of the next
    /// game. The line is already written; the windows catch up on reopening.
    /// </summary>
    private void RefreshAfterSession()
    {
        try
        {
            _notes?.RefreshLastSession();
            _sessionsWindow?.Refresh();
        }
        catch (Exception ex)
        {
            App.Log("refreshing after a session", ex);
        }

        // Most achievements are earned by a session, so the check comes with
        // the line it may have earned them - on disk by now.
        CheckAchievements(celebrate: true);
    }

    /// <summary>
    /// Saves the open session's line as it would read if the session ended
    /// now, so that DeskMon stopping without closing - a crash, a power cut,
    /// being killed - costs at most the last minute rather than the evening.
    /// The next start writes it into the log; see
    /// <see cref="SessionHistory.RecoverOpenSession"/>.
    ///
    /// Under the rules FinishSession would apply: nothing for a session too
    /// short to be logged, and the game's own exit time once it has quit and
    /// the session is only waiting to see whether it comes back.
    /// </summary>
    private void CheckpointSession()
    {
        // Nor once its line is in the log: recovered after a crash, the saved
        // copy would put the session there twice.
        if (_sessionPid == 0 || _sessionGame is null || !_settings.LogSessionToFile || _loggedLine is not null)
            return;

        var now = DateTime.Now;
        if (Elapsed(_lastCheckpoint, now) < CheckpointEvery)
            return;

        var ended = _sessionExitedAt ?? now;
        if (Elapsed(_sessionStartedAt, ended) < ShortestLoggedSession)
            return;

        _lastCheckpoint = now;

        // What HarvestFrames would add, without taking it: the monitor's
        // counts must still be there for the real harvest later.
        var frames = _sessionStats.Copy();
        if (_gamePid == _sessionPid)
            frames.Add(_fps.SessionTotals);

        // A game that had already quit wasn't cut short by anything.
        string? note = _sessionExitedAt is null ? "cut short, DeskMon stopped unexpectedly" : null;

        _sessions.SaveOpenSession(_sessionGame, DescribeSession(_sessionStartedAt, ended, frames, SessionExtras(), note));

        // The timeline with it, so a crash keeps the curve as well as the line.
        if (_timeline is not null)
            _sessions.SaveTimelineLater(_sessionGame, _timeline);
    }

    /// <summary>What the line carries besides the frames and peaks: the energy, the driver and the build.</summary>
    /// <param name="Limits">The log's "limit gpu 72 cpu 18 ..." part, or null.</param>
    /// <param name="Ping">The log's "ping 18 ms ±6 loss 0.4 %" part, or null.</param>
    /// <param name="Router">The log's "router 2 ms ±1 loss 0 %" part, or null.</param>
    /// <param name="Lag">The log's "lag home 3 internet 12" part, or null.</param>
    /// <param name="Dip">The log's "dip 21:40 62 fps of 120: ..." part, or null.</param>
    private sealed record SessionExtrasInfo(double? EnergyWh, string? Driver, string? WindowsBuild, string? Limits, string? Ping,
                                            string? Router, string? Lag, string? Dip);

    private SessionExtrasInfo SessionExtras()
    {
        // The lag only with the router's own figures: too few pings to log
        // those is too few to say where any lag came from.
        string? router = _router.Totals.Since(_routerAtStart).ToLogPart("router");
        return new(_sessionEnergyWh, _sessionDriver, _sessionBuild,
                   _bottleneck?.ToLogPart(), _ping.Totals.Since(_pingAtStart).ToLogPart(),
                   router, router is null ? null : _lag?.ToLogPart(), _timeline?.DipLogPart());
    }

    /// <summary>The router's address into _routerHost for the tick to pick up. Async void is safe here: FindRouter catches its own faults.</summary>
    private async void FindRouter() => _routerHost = await Task.Run(LagWatch.FindRouter);

    /// <summary>
    /// Adds what PresentMon has counted so far to the session's running totals,
    /// because <see cref="FpsMonitor.Stop"/> forgets them - and a session
    /// interrupted by an Alt+Tab is measured in several runs.
    ///
    /// Harmless to call twice: the counters are cleared with the chains, so a
    /// second look at a stopped monitor adds nothing.
    /// </summary>
    private void HarvestFrames()
    {
        // Only frames from the session's own game: PresentMon may be watching
        // an overlay or another window in front of it, which the session now
        // outlasts, and its frame rate is not the game's.
        if (_sessionPid == 0 || _gamePid != _sessionPid)
            return;

        _sessionStats.Add(_fps.SessionTotals);
    }

    /// <summary>
    /// Whether the game whose session is open has gone. Only ever asked with a
    /// handle in hand; without one there is nothing to ask, and the answer "it
    /// exited" would end every session on the next tick.
    /// </summary>
    private bool SessionProcessExited()
        => _sessionProcess is null || _sessionProcess.HasExited;

    /// <summary>
    /// The one line that records a session: when it ran, for how long, its
    /// average frame rate, and the worst figure every row saw.
    ///
    /// The peaks need no extra bookkeeping - they are reset when a session
    /// starts and left alone on a return from Alt+Tab, so they already describe
    /// this session and nothing else. The frame rate does, because the panel
    /// only ever shows a rolling window; see <see cref="HarvestFrames"/>.
    ///
    /// Every row is included rather than a chosen few, so a metric added to
    /// MetricRegistry turns up here too without this method knowing about it.
    /// </summary>
    private string DescribeSession(DateTime started, DateTime ended, FrameStats frames, SessionExtrasInfo extras, string? note)
    {
        var line = new StringBuilder();
        // Invariant like the figures below: in a format string ':' means the
        // culture's time separator, and a culture that uses '.' would write a
        // line SessionRecord.Parse can't read back.
        line.Append(FormattableString.Invariant($"{started:yyyy-MM-dd HH:mm}–{ended:HH:mm} · {Describe(Elapsed(started, ended))}"));

        // Frame times, averaged and then inverted - not an average of rates;
        // the same reasoning as FpsMonitor's percentiles.
        if (frames.AverageFps is double average)
        {
            line.Append($" · avg {average:0} fps");

            // The loading screen the figures leave out (see FrameStats), even
            // at 0 s: a wrong guess then shows in the log, and a line without
            // it says it was logged before loading screens were left out.
            line.Append(FormattableString.Invariant($" · loading {Math.Round(frames.LoadingMs / 1000):0} s"));
        }

        // Over the whole session, unlike the LOW and WORST peaks further on,
        // which are the lowest the widget's last-25-seconds figure dipped to -
        // and so mostly a loading screen. These are what the performance
        // score is made of; see PerformanceScore.
        if (frames.OnePercentLow is double low)
            line.Append(FormattableString.Invariant($" · 1% low {low:0} fps"));
        if (frames.PointOnePercentLow is double lowest)
            line.Append(FormattableString.Invariant($" · 0.1% low {lowest:0} fps"));
        if (frames.JitterMs is double jitter)
            line.Append(FormattableString.Invariant($" · jitter {jitter:0.0} ms"));

        // The hitches the average and the lows can hide - see FrameStats.Stutters.
        if (frames.Stutters is long stutters)
            line.Append(FormattableString.Invariant($" · stutters {stutters}"));

        // A frame cap the game sat at - see FrameStats.CapFps - for the session
        // history to offer as the game's own target.
        if (frames.CapFps is int cap)
            line.Append(FormattableString.Invariant($" · cap {cap} fps"));

        // What held the frame rate back, and how the connection was - see
        // Bottleneck and PingTotals. Each left out when there was too little to say.
        if (extras.Limits is { } limits)
            line.Append($" · {limits}");
        if (extras.Ping is { } ping)
            line.Append($" · {ping}");
        if (extras.Router is { } router)
            line.Append($" · {router}");
        if (extras.Lag is { } lag)
            line.Append($" · {lag}");

        // The worst moment, and what was busy then - see SessionTimeline.WorstDip.
        if (extras.Dip is { } dip)
            line.Append($" · {dip}");

        // CPU and GPU only, not the PC from the wall - the LOG window says so.
        if (extras.EnergyWh is double energy)
            line.Append(FormattableString.Invariant($" · energy {energy:0} Wh"));

        // So a session played on a new driver or after a Windows update can be
        // marked against the one before - see SessionsWindow's change marks.
        if (extras.Driver is { } driver)
            line.Append($" · driver {driver}");
        if (extras.WindowsBuild is { } build)
            line.Append($" · windows {build}");

        foreach (var row in _rows)
        {
            if (row.WorstText is not { } worst)
                continue;   // nothing was ever read for this one

            line.Append($" · {row.Label} {(row.LowerIsWorse ? '↓' : '↑')}{worst}");
        }

        if (note is not null)
            line.Append($" · {note}");

        return line.ToString();
    }

    /// <summary>
    /// The time between two local clock readings, by the real clock. Plain
    /// subtraction goes wrong across a clock change: when the clocks go back,
    /// a session from 02:50 to 02:20 came out negative and was dropped as too
    /// short. The times written in the line stay local, as they read.
    /// </summary>
    private static TimeSpan Elapsed(DateTime from, DateTime to) => to.ToUniversalTime() - from.ToUniversalTime();

    /// <summary>"2 h 14 min", or just minutes below an hour.</summary>
    private static string Describe(TimeSpan length)
        => length.TotalHours >= 1
            ? $"{(int)length.TotalHours} h {length.Minutes} min"
            : $"{(int)length.TotalMinutes} min";

    /// <summary>The widget's background colour at a fixed, nearly opaque alpha - see Toolbar.KeyBacking.</summary>
    private Brush KeyBacking
    {
        get
        {
            var color = (_theme.Background as SolidColorBrush)?.Color ?? Color.FromRgb(0x12, 0x12, 0x16);
            var brush = new SolidColorBrush(Color.FromArgb(0xE6, color.R, color.G, color.B));
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>
    /// BUILD in the theme's warning colour - see WidgetDevButtonChrome. Its
    /// label and hammer too: the button's own Theme.Text and Toolbar.IconFill
    /// win over the window's for everything inside it, so the icon styles
    /// shared with the other keys need no copy of their own.
    /// </summary>
    private void ApplyDevButtonStyle()
    {
        var warn = (_theme.Warn as SolidColorBrush)?.Color ?? Color.FromRgb(0xE8, 0xB0, 0x30);
        Brush At(byte alpha)
        {
            var brush = new SolidColorBrush(Color.FromArgb(alpha, warn.R, warn.G, warn.B));
            brush.Freeze();
            return brush;
        }

        // Toned down: at full strength the amber outshone the readings it
        // sits above. The stripes and the wash still mark it as different
        // from the everyday keys, so a fainter wash and edge are enough.
        Resources["Toolbar.DevFill"] = At(0x14);
        Resources["Toolbar.DevHover"] = At(0x2E);
        Resources["Toolbar.DevEdge"] = At(0x66);

        // Diagonal stripes, amber and clear, 45 degrees: a gradient repeated
        // every 4 px with hard stops rather than a tiled drawing, so it is
        // one frozen brush with nothing to lay out.
        var stripes = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(3, 3),
            SpreadMethod = GradientSpreadMethod.Repeat,
        };
        stripes.GradientStops.Add(new GradientStop(Color.FromArgb(0x80, warn.R, warn.G, warn.B), 0));
        stripes.GradientStops.Add(new GradientStop(Color.FromArgb(0x80, warn.R, warn.G, warn.B), 0.5));
        stripes.GradientStops.Add(new GradientStop(Colors.Transparent, 0.5));
        stripes.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        stripes.Freeze();
        Resources["Toolbar.DevStripes"] = stripes;

        // Part-transparent so the label settles toward the widget's colour
        // instead of glaring in pure amber; still readable on the dark key.
        var text = At(0xB3);
        ToolRebuild.Foreground = text;
        ToolRebuild.Resources["Theme.Text"] = text;
        ToolRebuild.Resources["Toolbar.IconFill"] = text;
    }

    /// <summary>
    /// The toolbar's theme-only brushes: the keys' backing and BUILD's look.
    /// Kept out of ApplyVersionStyle, which runs on every hover of the version
    /// chip and every side window opening or closing: each new brush set on
    /// the window's resources makes WPF walk the whole widget to re-resolve
    /// its dynamic references, and these only change with the theme. So this
    /// runs at start and on a settings change only.
    /// </summary>
    private void ApplyToolbarTheme()
    {
        // What the toolbar keys and the version chip sit on: the widget's
        // own colour, nearly opaque. Their fills were faint washes over the
        // panel, so the drifting backdrop art showed straight through behind
        // the labels and made them hard to read while it moved. Opaque in
        // its own colour, not the panel's alpha: over the art the panel's
        // own see-through colour is exactly what let it through.
        var backing = KeyBacking;
        Resources["Toolbar.KeyBacking"] = backing;
        VersionChipBacking.Background = backing;
        ApplyDevButtonStyle();
    }

    /// <summary>
    /// The version label's colour and size. Separate from the text, which never
    /// changes, because both of these follow settings that can - so this runs
    /// again when they do.
    ///
    /// Header colour and a size below the rows': the same treatment the peak
    /// figures get, for the same reason. It is reference, not a reading.
    /// </summary>
    private void ApplyVersionStyle()
    {
        // Lit, like the toolbar toggles, while its window is open or the mouse
        // is on it - so it reads as something to click, not only a label.
        // The chip's own hover, not the text's: the padding round the number
        // is part of the button.
        bool lit = VersionChip.IsMouseOver || _versions is { IsVisible: true };
        // The labels' colour at rest, a step up from the header grey it had,
        // and semi-bold a point under the day's size: in the dim grey at
        // 2.5 under the rows it was hard to read over a bright wallpaper or
        // game, and the version is what people check when asking "am I up
        // to date?". Still under the day, so the clock keeps leading.
        VersionText.Foreground = lit ? _theme.Section : _theme.Label;
        VersionText.FontSize = Math.Max(8, _settings.FontSize - 1.5);
        VersionText.FontWeight = FontWeights.SemiBold;
        // A faint fill as well as the outline at rest, so the chip reads as
        // a button and the number has a backing of its own; the accent when lit.
        VersionChip.BorderBrush = lit ? _theme.Accent : _theme.Shade(0x26);
        VersionChip.Background = lit ? _theme.AccentAt(0x40) : _theme.Shade(0x0F);

        // The clock: the time well above the rows' size so it is readable at a
        // glance from across the desk, in the section colour. The day, date and
        // week half a point under the rows' size: at 1.5 under they were still
        // hard to read, and two lines at this size stay no taller than the time
        // beside them. From the font setting rather than fixed, so it scales
        // with the rest.
        ClockAccent.Background = _theme.SectionAccent;
        // The toolbar icons' shading, the same accent gradient as the section
        // icons' so the two rows of icons match. A window resource the icon
        // styles read dynamically, so a theme change recolours them in place.
        Resources["Toolbar.IconFill"] = _theme.SectionAccent;
        // The keys' backing and BUILD's brushes are in ApplyToolbarTheme -
        // too costly to set again on every hover.
        ClockTime.Foreground = _theme.Section;
        ClockTime.FontSize = _settings.FontSize + 10;
        double clockSmall = Math.Max(8, _settings.FontSize - 0.5);
        ClockDay.Foreground = _theme.Section;
        ClockDay.FontSize = clockSmall;
        // The labels' colour: brighter than the header grey, still a step
        // under the day's, so the day keeps leading.
        ClockDate.Foreground = _theme.Label;
        ClockDate.FontSize = clockSmall;
        ClockWeek.Foreground = _theme.Label;
        ClockWeek.FontSize = clockSmall;
        // The divider between them in the accent bar's colour, so the line
        // takes the clock's accent rather than adding a grey of its own.
        ClockBullet.Fill = _theme.SectionAccent;
    }

    /// <summary>Fires on each new minute - see UpdateClock.</summary>
    private readonly DispatcherTimer _clockTimer = new();

    /// <summary>
    /// Shows the time and sets the timer for the next whole minute. Its own
    /// timer, not the polling tick: that one slows down in games, stops while
    /// paused and runs at whatever interval is set, so the minute would turn
    /// over up to seconds late. English day names, as the rest of the widget.
    /// </summary>
    private void UpdateClock()
    {
        var now = DateTime.Now;
        // The day in capitals, like the section headings it sits under.
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        ClockTime.Text = now.ToString("HH:mm", culture);
        ClockDay.Text = now.ToString("dddd", culture).ToUpperInvariant();
        // The ISO week, as Sweden and most of Europe count them - weeks start
        // on Monday and week 1 holds the year's first Thursday. Not
        // Calendar.GetWeekOfYear, which gives the US count and is a week off
        // in some years, around New Year especially.
        // Date and week in their own blocks, at the two ends of the line.
        ClockDate.Text = now.ToString("yyyy-MM-dd", culture);
        ClockWeek.Text = $"Week {System.Globalization.ISOWeek.GetWeekOfYear(now)}";

        // A few milliseconds past the minute, so a timer that fires a hair
        // early still lands on the new one rather than showing the old again.
        _clockTimer.Interval = TimeSpan.FromSeconds(60 - now.Second) - TimeSpan.FromMilliseconds(now.Millisecond)
                               + TimeSpan.FromMilliseconds(50);
    }

    /// <summary>
    /// The version number opens and closes the versions window, as the VER
    /// button did. Handled here so the press doesn't also start dragging the
    /// widget, which every other part of the panel does.
    /// </summary>
    private void VersionText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        ToggleWindow(_versions, "versions window", ShowVersions);
        e.Handled = true;
    }

    private void VersionText_HoverChanged(object sender, MouseEventArgs e) => ApplyVersionStyle();

    /// <summary>
    /// Picks the opacity the current state calls for. Called on every change of
    /// <c>_inGame</c> rather than set once at startup, because the two states
    /// want different things from the panel and one value cannot serve both.
    ///
    /// Clamped, since a hand-edited 0 would leave the widget invisible and
    /// unclickable for a whole game - which reads as a bug, not as a setting.
    /// Snapped rather than faded: an animation would be re-composited over the
    /// game for its whole duration, and this happens as a game starts, which is
    /// the worst moment to ask anything of the GPU.
    /// </summary>
    private void ApplyOpacity()
    {
        Opacity = Math.Clamp(_inGame ? _settings.GameOpacity : _settings.Opacity, 0.1, 1.0);

        // The other windows fade back with the widget: they are sitting over
        // the same game. Unlike the widget they can be focused, and each lifts
        // its own dimming while it is the window being used - see
        // PanelWindow.DimDuringGames.
        foreach (var window in PanelWindows())
            window.SetGameRunning(_inGame);

        // Unlocks held back while a game ran come now it is over.
        if (!_inGame)
            ShowNextToast();
    }

    /// <summary>
    /// The extra windows that exist at this moment. They are created on first
    /// use, so most of the time this is one or none.
    /// </summary>
    private IEnumerable<PanelWindow> PanelWindows()
    {
        if (_notes is not null) yield return _notes;
        if (_pictures is not null) yield return _pictures;
        if (_hardware is not null) yield return _hardware;
        if (_versions is not null) yield return _versions;
        if (_sessionsWindow is not null) yield return _sessionsWindow;
        if (_settingsWindow is not null) yield return _settingsWindow;
        if (_achievementsWindow is not null) yield return _achievementsWindow;
    }

    private void UpdateTooltip()
    {
        string text;

        if (!_inGame)
        {
            text = _baseTooltip;
        }
        else
        {
            string target = _gameName is null ? $"pid {_gamePid}" : $"{_gameName} (pid {_gamePid})";
            text = _fps.Error is { } error
                ? $"Measuring {target}\n\nFPS unavailable: {error}"
                : $"Measuring {target}";
        }

        // In both states: the missing programs are why rows read n/a, on the
        // desktop as much as in a game.
        if (_missingNote is not null)
            text += "\n\n" + _missingNote;

        if (_hotkeyNote is not null)
            text += "\n\n" + _hotkeyNote;

        if (_overlayHotkeyNote is not null)
            text += "\n\n" + _overlayHotkeyNote;

        Panel.ToolTip = text;
    }
}
