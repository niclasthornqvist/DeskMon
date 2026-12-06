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

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly UiTheme _theme;
    private readonly List<MetricRow> _rows = new();          // just the measured rows, for refreshing

    /// <summary>
    /// Everything that could be drawn, with what its visibility hangs on: a
    /// game-only row goes with the game, a section's rows fold with their
    /// heading, and a detail row shows only while its metric is expanded.
    /// </summary>
    private sealed record PanelItem(
        object Item,
        bool GameOnly,
        SectionRow? Section,
        MetricRow? DetailOf = null);

    private readonly List<PanelItem> _allItems = new();
    private readonly ObservableCollection<object> _visibleItems = new();     // what is drawn right now
    private readonly FpsMonitor _fps = new();

    /// <summary>The FPS error the tooltip last showed - see OnTick.</summary>
    private string? _fpsErrorShown;

    /// <summary>Round trips to PingHost, only while a game runs - see PingMonitor.</summary>
    private readonly PingMonitor _ping = new();

    /// <summary>The same to the router, beside it - see LagWatch. Only with a PingHost, as alone it says nothing about lag.</summary>
    private readonly PingMonitor _router = new();
    private string? _routerHost;
    private bool _routerAsked;

    /// <summary>What is busiest beside the session's game - see BusyWatch.</summary>
    private readonly BusyWatch _busyWatch = new();

    /// <summary>Readings that stay in the red, said once - see AlertWatcher.</summary>
    private AlertWatcher? _alerts;

    /// <summary>Looks for a newer release once a day - see CheckForUpdatesAsync.</summary>
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(24) };

    /// <summary>A check soon after the release page is changed in the settings, once typing stops.</summary>
    private readonly DispatcherTimer _updateSoon = new() { Interval = TimeSpan.FromSeconds(2) };

    /// <summary>The release page the checks were last set up for, so a settings change can tell it moved.</summary>
    private string? _updateCheckApplied;

    /// <summary>OnlineGameArt as the art lookups were made with - see ApplySettings.</summary>
    private bool? _onlineArtApplied;
    private readonly List<SectionRow> _gameSections = new();   // titled after the running game
    private readonly NotesStore _notesStore;
    private readonly SessionHistory _sessions;
    private NotesWindow? _notes;
    private PicturesWindow? _pictures;
    private HardwareWindow? _hardware;
    private VersionsWindow? _versions;
    private SessionsWindow? _sessionsWindow;
    private SettingsWindow? _settingsWindow;
    private TrayIcon? _tray;

    /// <summary>DeskMon's mark behind the readings; see WidgetBackdrop.</summary>
    private readonly Banner _backdrop;
    private HeaderRow? _header;

    /// <summary>The widget was hidden from the tray menu, not by a game.</summary>
    private bool _userHidden;

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);

    /// <summary>Delays the width re-measure until a burst of settings edits is over.</summary>
    private readonly DispatcherTimer _relayout = new() { Interval = TimeSpan.FromMilliseconds(300) };

    /// <summary>One re-fit after a burst of screen changes - see <see cref="RefitAfterDisplayChange"/>.</summary>
    private readonly DispatcherTimer _displayRefit = new() { Interval = TimeSpan.FromMilliseconds(300) };

    /// <summary>
    /// How long the display adapters have to stay put before the sensors are
    /// opened again - see <see cref="OnDisplayAdapterChanged"/>. A driver
    /// update takes the card away and brings it back, sometimes more than
    /// once, over a minute or more; opening on it halfway would be the crash
    /// this is for.
    /// </summary>
    private readonly DispatcherTimer _gpuSettle = new() { Interval = TimeSpan.FromSeconds(30) };

    /// <summary>The widget has closed; a sensor reopen finishing after it must not put a new hub in place.</summary>
    private bool _closed;

    private readonly int _ownPid = Environment.ProcessId;

    // The tracked game, if any.
    private Process? _gameProcess;
    private string? _gameName;
    private int _gamePid;
    private bool _inGame;

    /// <summary>
    /// What the drawn list was last built for - HideFpsWithoutGame and both
    /// layouts' hidden sections - so ApplySettings can tell whether it needs
    /// redoing. See <see cref="VisibilitySettings"/>.
    /// </summary>
    private string? _visibilityApplied;

    private string VisibilitySettings()
        => $"{_settings.HideFpsWithoutGame}|{string.Join(",", _settings.HiddenSections)}|{string.Join(",", _settings.HiddenSectionsInGame)}";

    /// <summary>
    /// The sections the layout in use leaves out entirely, heading and all -
    /// the game's list while one runs, the desktop's otherwise. Set with the
    /// tick boxes under "Sections shown" in the settings window.
    /// </summary>
    private bool IsHidden(SectionRow section)
        => (_inGame ? _settings.HiddenSectionsInGame : _settings.HiddenSections)
            .Contains(section.Key, StringComparer.OrdinalIgnoreCase);

    // --- The session being recorded ---------------------------------------
    //
    // Deliberately apart from the tracking above, because the two have
    // different lifetimes. Tracking follows what is in front of you: an
    // exclusive-fullscreen game minimises itself when you Alt+Tab, so tracking
    // ends there and starts again when you come back. A session is one sitting
    // with one game, from launch to quit, however often you tab away in
    // between - and that is the only thing worth a line in the history.
    private ProcessWatch? _sessionProcess;
    private string? _sessionGame;
    private int _sessionPid;
    private DateTime _sessionStartedAt;

    /// <summary>
    /// What the CPU and GPU have drawn this session, in watt-hours, added up
    /// from their power readings each tick - see AddSessionEnergy. Null until
    /// either has reported a figure, so a PC without power sensors logs no
    /// "energy 0 Wh" that would read as a measurement.
    /// </summary>
    private double? _sessionEnergyWh;
    private DateTime _lastEnergyAt;

    /// <summary>The GPU driver and Windows build the session is played on - see SystemInfo.QuickVersions.</summary>
    private string? _sessionDriver, _sessionBuild;

    /// <summary>
    /// The session's game's time from its history, read once when the session
    /// opens. The heading adds the running session to it every tick, which
    /// would otherwise mean reading the whole log every tick.
    /// </summary>
    private TimeSpan _sessionPlayedBefore;

    /// <summary>After the GAME heading while nothing is being played, so the heading never ends in mid-air.</summary>
    private const string NoGameTitle = "N/A";

    /// <summary>
    /// When the session's game process exited, while the session waits to see
    /// whether the game comes back. Null while it is running.
    /// </summary>
    private DateTime? _sessionExitedAt;

    /// <summary>
    /// How long an exited game has to come back under the same name and carry
    /// on its session. Some games close and start themselves again - after a
    /// graphics setting, or a launcher handing over - and each restart used to
    /// split one evening into two sessions a minute apart.
    /// </summary>
    private static readonly TimeSpan RelaunchGrace = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The session's frames so far, kept as sums and a histogram rather than as
    /// a rate: a session broken by Alt+Tab is measured in several PresentMon
    /// runs and only sums carry across them. See <see cref="HarvestFrames"/>.
    /// </summary>
    private FrameStats _sessionStats = new();

    /// <summary>The open session over time - see SessionTimeline. Null with no session open.</summary>
    private SessionTimeline? _timeline;

    /// <summary>What held the open session's frame rate back - see Bottleneck. Null with no session open.</summary>
    private Bottleneck? _bottleneck;

    /// <summary>The ping's counts when the session began, so it logs its own share - see PingTotals.</summary>
    private PingTotals _pingAtStart;
    private PingTotals _routerAtStart;

    /// <summary>Where the open session's lag came from - see LagWatch. Null with no session open.</summary>
    private LagWatch? _lag;

    /// <summary>The ping count LagWatch last heard about: a tick is not a ping, and the same one twice would read as two in a row.</summary>
    private long _lagSeen;

    /// <summary>
    /// Sessions shorter than this are not written to the history. A game that
    /// was launched and quit, or a window briefly mistaken for one, should not
    /// leave a line behind.
    /// </summary>
    private static readonly TimeSpan ShortestLoggedSession = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often the open session is saved to disk, in case DeskMon is stopped
    /// without the chance to write it - see <see cref="CheckpointSession"/>.
    /// Also the most a crash can cost: the minute since the last save.
    /// </summary>
    private static readonly TimeSpan CheckpointEvery = TimeSpan.FromMinutes(1);

    private DateTime _lastCheckpoint;

    // --- What counts as a game, by name ---------------------------------

    /// <summary>The tracked game is on AlwaysGames, so it counts while windowed.</summary>
    private bool _gameListed;

    /// <summary>
    /// The last process whose name was looked up, and the name. Both name
    /// lists are asked about whatever is in front, on every tick, and the
    /// lookup enumerates every process on the machine - so it is done once
    /// per process that comes to the front, not once per tick.
    /// </summary>
    private int _namedPid;
    private string? _namedProcess;

    /// <summary>
    /// A fullscreen app already ruled out by <see cref="IsNotAGame"/>, so the
    /// lookup behind that decision runs once rather than once per tick.
    /// </summary>
    private int _rejectedPid;

    private string _baseTooltip = "Drag to move\nRight-click for options";

    /// <summary>Which optional programs are missing, as tooltip lines; null when none are.</summary>
    private string? _missingNote;

    private GlobalHotkey? _screenshotHotkey;

    /// <summary>The hotkey text last registered, so unchanged settings don't re-register it.</summary>
    private string? _registeredHotkey;

    /// <summary>Why the hotkey couldn't be registered, for the tooltip; null when it was.</summary>
    private string? _hotkeyNote;

    /// <summary>A capture is under way; a second press waits for it rather than overlapping.</summary>
    private bool _capturing;

    // --- The FPS overlay ----------------------------------------------------

    /// <summary>The big figure in the game's corner. Made the first time a game is measured.</summary>
    private FpsOverlayWindow? _overlay;

    private GlobalHotkey? _overlayHotkey;
    private string? _registeredOverlayHotkey;
    private string? _overlayHotkeyNote;

    /// <summary>
    /// The overlay's own refresh, apart from the tick. The tick runs every
    /// GameIntervalMs during a game - two seconds by default - which is fine
    /// for temperatures but sluggish for a number that is there to be watched.
    /// Reading the frame rate is only a look at what PresentMon has already
    /// counted, so twice a second costs nothing the game would notice.
    /// </summary>
    private readonly DispatcherTimer _overlayTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(500),
    };

    /// <summary>The game window the overlay goes by, kept so it isn't looked up twice a second.</summary>
    private IntPtr _overlayAnchor;

    private SensorHub? _hub;
    private IntPtr _handle;
    private bool _reading;    // a background read is still in flight
    private bool _hidden;     // parked behind a fullscreen app
    private bool _paused;     // machine locked or asleep
    private bool _trimmed;    // startup memory has been handed back

    /// <summary>The young-object GC in OnTick: when it last ran, and how often.</summary>
    private DateTime _lastYoungCollect = DateTime.UtcNow;
    private static readonly TimeSpan YoungCollectEvery = TimeSpan.FromSeconds(30);

    /// <summary>
    /// When the disks count as busy - see NoteDiskLoad. Far above the few MB/s
    /// of everyday use, and well below the 70-350 MB/s of a game installing.
    /// </summary>
    private const double DiskBusyMbPerSecond = 50;

    /// <summary>
    /// Busy for this long after the last high reading: an installer's load
    /// comes in waves, and letting go in a lull would lose the memory just
    /// before the next one.
    /// </summary>
    private static readonly TimeSpan DiskBusyHold = TimeSpan.FromSeconds(60);

    private DateTime _diskBusyAt = DateTime.MinValue;
    private bool _diskBusy;
    private bool _detailsBuilt; // expandable rows have had their lists filled in
    private bool _widthLocked;  // panel width pinned, so only height follows content
    private bool _restarting; // restarting to reload settings.json
    private bool _needsPrime; // CPU-time baseline went stale while paused

    public MainWindow()
    {
        _settings = AppSettings.Load();
        _theme = new UiTheme(_settings);
        // Every plain tooltip in every window as a card in this theme, so
        // they all share one design - see InfoTip.UseCardsEverywhere.
        Ui.InfoTip.UseCardsEverywhere(_theme);
        GameIcons.Use(_settings);
        PerformanceScore.Use(_settings);
        _notesStore = new NotesStore(_settings.NotesFolder);
        _sessions = new SessionHistory(_settings.SessionFolder);

        // Before anything can open a session of its own: the last run may have
        // stopped without closing - a crash, a power cut - with one still open.
        _sessions.RecoverOpenSession();

        // Temporary files left by a write DeskMon was stopped in the middle
        // of - see AtomicFile.SweepStrays. On the writer thread, so the start
        // doesn't wait on it; the notes and sessions may live elsewhere.
        AtomicFile.SweepStrays(new[] { DataFolder.Root, _notesStore.FolderPath, _settings.SessionFolder });

        InitializeComponent();

        // DeskMon's own mark behind the readings, over the whole widget. How
        // strongly is a setting (WidgetBackdrop): the numbers are what the
        // widget is for, and it sits over games. Fades in each time it shows.
        // Drifting at a fixed size, so it doesn't rescale with the widget.
        _backdrop = new Banner(Panel, height: null, strength: _settings.WidgetBackdrop, drift: true);
        _backdrop.Show(GameArt.Motif.DeskMon);

        Panel.Background = _theme.Background;
        Panel.BorderBrush = _theme.Border;
        _theme.Dress(Panel);
        ApplyOpacity();
        Topmost = _settings.AlwaysOnTop;
        FontSize = SafeFontSize();
        FontFamily = SafeFont(_settings.FontFamily);

        // The menu's ticks are set as it opens - see WidgetMenu_Opened.
        Panel.ToolTip = _baseTooltip;

        // Says so when DeveloperRebuild is on, so a widget with the BUILD
        // button - which runs the source tree as administrator - is never
        // mistaken for a normal install.
        VersionText.Text = "v" + Changelog.Current + (_settings.DeveloperRebuild ? " (Developer mode)" : "");
        VersionChip.ToolTip = $"DeskMon {Changelog.Current}\nClick to see what changed.";
        ApplyVersionStyle();

        _clockTimer.Tick += (_, _) => UpdateClock();
        UpdateClock();
        _clockTimer.Start();

        // Only for working on DeskMon itself - see AppSettings.DeveloperRebuild.
        if (BuildScript() is { } script)
        {
            ToolRebuild.Visibility = Visibility.Visible;
            ToolRebuild.ToolTip = $"Rebuild DeskMon from the source and restart it\n{script}";
        }

        BuildRows();
        RowsHost.ItemsSource = _visibleItems;

        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, _settings.IntervalMs));
        _timer.Tick += OnTick;
        _relayout.Tick += (_, _) => OnSettingsSettled();
        _displayRefit.Tick += (_, _) =>
        {
            _displayRefit.Stop();
            RefitNow();
        };
        _gpuSettle.Tick += (_, _) =>
        {
            _gpuSettle.Stop();
            _ = ReopenSensorsAsync();
        };
        _overlayTimer.Tick += (_, _) => UpdateOverlay();

        SetUpTray();

        Loaded += OnLoaded;
        Closed += OnClosed;

        // Achievement cards stand beside the widget, so they wait while it is
        // hidden to the tray - and come once it is shown again, rather than
        // only at the next check.
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
                ShowNextToast();
        };

        // Stop polling while nobody can see the screen.
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // A monitor plugged in, switched or woken after a reboot - see RefitAfterDisplayChange.
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    /// <summary>
    /// The widget moved to a screen with another scale, which also happens at
    /// startup: it is made on the main screen, then RestorePosition puts it
    /// back on the one it was left on. Windows resizes it to its own guess
    /// for the new scale, and that size sticks - SizeToContent does not
    /// measure again on its own - so the bottom of the panel, the GAME
    /// section, was cut off until something else re-fitted it.
    /// </summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RefitAfterDisplayChange();
    }

    /// <summary>
    /// SystemEvents calls from a thread of its own, hence the dispatcher.
    /// Also the case with no change of scale: a screen coming up late after
    /// a reboot, or a resolution change, can still leave a stale size.
    /// </summary>
    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => RefitAfterDisplayChange();

    /// <summary>
    /// Re-measures the panel once the screens have settled. Waking from sleep
    /// or switching monitors sends several of these in a row, and each one
    /// re-measured every row twice; restarting a short timer on each makes it
    /// one re-fit at the end. Later than the DPI change itself, too, which
    /// still sees the old scale and would pin the same wrong size again.
    /// Through the dispatcher: SystemEvents calls from a thread of its own.
    /// </summary>
    private void RefitAfterDisplayChange()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _displayRefit.Stop();
            _displayRefit.Start();
        }));
    }

    /// <summary>
    /// The re-fit itself. The width is measured afresh too: text widths in
    /// DIPs shift a little with the scale, and a stale pinned width trims or
    /// wraps rows.
    /// </summary>
    private void RefitNow()
    {
        if (!IsLoaded || _closed)
            return;

        // First, or the re-fit below is held to the old screen's width - see RefreshSizeLimit.
        RefreshSizeLimit();

        if (_detailsBuilt && !Horizontal)
            RelockWidth();
        else if (Horizontal)
            RemakeRows();   // a plain re-fit kept the rows' stale widths - see RemakeRows
        else
            ResizeToContent();
    }

    /// <summary>
    /// Hands WPF today's largest window size. It takes that from Windows
    /// (WM_GETMINMAXINFO) and never lets the widget grow past it - but Windows
    /// only sends it while a window is made or resized by its border, and the
    /// widget has no border. So the size from the moment it was made held for
    /// the whole run: started while the screen was still at boot resolution,
    /// 640 px across, the widget was stuck at 660 px with the GAME column cut
    /// off, and every re-fit since - after the screens settled, on each tick's
    /// check - was held to that same 660. Sent here by hand with the screen
    /// as it is now, so WPF reads it in again. Leaves it be when the window
    /// is not made yet: then the size Windows gives is already today's.
    /// </summary>
    private void RefreshSizeLimit()
    {
        if (_handle == IntPtr.Zero)
            return;

        var info = new MINMAXINFO
        {
            MaxSize = new POINT { X = GetSystemMetrics(SM_CXMAXIMIZED), Y = GetSystemMetrics(SM_CYMAXIMIZED) },
            MinTrackSize = new POINT { X = GetSystemMetrics(SM_CXMINTRACK), Y = GetSystemMetrics(SM_CYMINTRACK) },
            MaxTrackSize = new POINT { X = GetSystemMetrics(SM_CXMAXTRACK), Y = GetSystemMetrics(SM_CYMAXTRACK) },
        };

        // A metric of 0 means the call failed; better the old limit than none at all.
        if (info.MaxTrackSize.X <= 0 || info.MaxTrackSize.Y <= 0)
            return;

        SendMessage(_handle, WM_GETMINMAXINFO, IntPtr.Zero, ref info);
    }

    /// <summary>
    /// Side by side, remakes every row and re-fits, as folding a section
    /// does. Re-fitting alone was not enough after a screen change at start:
    /// the GAME rows kept a width measured before it, too narrow for them,
    /// and WPF reuses a measure it thinks is still valid. Each row was
    /// squeezed down to its label - no value, no bar - and the window,
    /// sized to those widths, looked right to every check. Freshly made rows
    /// are measured afresh. Stacked needs none of this: RelockWidth already
    /// remakes the list.
    /// </summary>
    private void RemakeRows()
    {
        _visibleItems.Clear();
        RefreshVisibleItems(refit: true);
    }

    // --- The graphics driver changing ------------------------------------------

    /// <summary>The registration for display adapter arrivals and removals - see OnSourceInitialized.</summary>
    private IntPtr _adapterNotifications;

    /// <summary>A new sensor hub is being opened; a second ask meanwhile waits for the settle timer again.</summary>
    private bool _reopening;

    /// <summary>
    /// A display adapter went away or came back - a graphics driver being
    /// installed, mostly. The GPU reads stop at once, before the next one can
    /// call into a driver on its way out - see SensorHub.GpuPaused - and the
    /// sensors are opened again on the new driver once nothing has changed for
    /// <see cref="_gpuSettle"/>'s 30 s. Also catches a card that only came up
    /// after DeskMon started, at logon, whose readings stayed n/a all day.
    /// </summary>
    private void OnDisplayAdapterChanged(bool removed)
    {
        if (!_gpuSettle.IsEnabled)
            App.Log("graphics driver", $"A display adapter {(removed ? "went away" : "came back")} - GPU readings paused until it settles.");

        if (_hub is { } hub)
            hub.GpuPaused = true;

        _gpuSettle.Stop();
        _gpuSettle.Start();
    }

    /// <summary>
    /// Opens a new sensor hub on the driver there now and puts it in place of
    /// the old one, as at startup: off the UI thread, since opening the
    /// library loads a driver and walks the hardware. The old one is closed
    /// first, also off the UI thread - its Dispose waits for a read still in
    /// flight. Ticks meanwhile read the closed hub and get readings without
    /// temperatures, which is all that costs.
    /// </summary>
    private async Task ReopenSensorsAsync()
    {
        if (_hub is not { } old || _reopening || _closed)
            return;

        _reopening = true;
        try
        {
            // Closed before the new one opens, never after: the library keeps
            // its CPU access and NVIDIA's NVML in statics that every open copy
            // shares, and closing a copy shuts those down for all of them.
            // Closed after the swap, it took the new hub's readings with it -
            // CPU and GPU both n/a for good after a driver update (2026-11-25).
            await Task.Run(old.Dispose);

            var fresh = await Task.Run(() => new SensorHub(_settings.PreferredGpu, _settings.SensorIntervalMs));
            if (_closed)
            {
                fresh.Dispose();
                return;
            }

            // Still settling - the adapter changed again while this opened:
            // paused like the old one, and the timer opens another after it.
            fresh.GpuPaused = _gpuSettle.IsEnabled;
            _hub = fresh;

            _header?.SetHardware(fresh.CpuName, fresh.GpuName);
            if (fresh.StartupError is not null)
            {
                _baseTooltip = "Temperatures unavailable\nRun DeskMon as administrator.\n\n" + fresh.StartupError;
                UpdateTooltip();
            }

            App.Log("graphics driver", $"Sensors opened again on the new driver ({fresh.GpuName ?? "no graphics card found"}).");
        }
        catch (Exception ex)
        {
            // The old hub stays in place, closed: n/a rather than reading a
            // driver that may be gone. The next adapter change tries again.
            App.Log("opening the sensors again", ex);
        }
        finally
        {
            _reopening = false;
        }
    }

    /// <summary>
    /// Asks Windows to say when a display adapter comes or goes. Only those:
    /// WM_DEVICECHANGE also arrives for every USB stick and drive letter.
    /// </summary>
    private static IntPtr RegisterForDisplayAdapters(IntPtr window)
    {
        var filter = new DevBroadcastDeviceInterface
        {
            Size = Marshal.SizeOf<DevBroadcastDeviceInterface>(),
            DeviceType = DbtDevtypDeviceInterface,
            ClassGuid = DisplayAdapterInterface,
        };
        return RegisterDeviceNotification(window, ref filter, DeviceNotifyWindowHandle);
    }

    /// <summary>
    /// A WM_DEVICECHANGE about a display adapter arriving or going, as
    /// registered for above. Checked by its class as well, since drives and
    /// volumes send the same two messages to every window unasked.
    /// </summary>
    private void NoteDeviceChange(IntPtr wParam, IntPtr lParam)
    {
        long eventType = wParam.ToInt64();
        if ((eventType != DbtDeviceArrival && eventType != DbtDeviceRemoveComplete) || lParam == IntPtr.Zero)
            return;

        if (Marshal.ReadInt32(lParam, 4) != DbtDevtypDeviceInterface
            || Marshal.PtrToStructure<Guid>(lParam + 12) != DisplayAdapterInterface)
            return;

        OnDisplayAdapterChanged(removed: eventType == DbtDeviceRemoveComplete);
    }

    /// <summary>GUID_DEVINTERFACE_DISPLAY_ADAPTER.</summary>
    private static readonly Guid DisplayAdapterInterface = new("5B45201D-F2F2-4F3B-85BB-30FF1F953599");

    private const int WM_DEVICECHANGE = 0x0219;
    private const long DbtDeviceArrival = 0x8000;
    private const long DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevtypDeviceInterface = 5;
    private const int DeviceNotifyWindowHandle = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct DevBroadcastDeviceInterface
    {
        public int Size;
        public int DeviceType;
        public int Reserved;
        public Guid ClassGuid;
        public short Name;   // dbcc_name[1]; nothing is read from it
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterDeviceNotification(IntPtr recipient, ref DevBroadcastDeviceInterface filter, int flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterDeviceNotification(IntPtr handle);

    /// <summary>
    /// The one notification-area icon that stands for the whole program. The
    /// widget and the other windows are kept out of the taskbar, so this is the
    /// only place DeskMon appears - the way Steam and Discord do it.
    /// </summary>
    private void SetUpTray()
    {
        _tray = new TrayIcon("DeskMon");
        _tray.ApplyTheme();
        _theme.Changed += _tray.ApplyTheme;

        // Said, so a widget that vanished for a moment mid-game isn't a mystery
        // - see App.RestartAfterCrash.
        if (App.StartedAfterCrash)
            _tray.Notify("DeskMon", "DeskMon restarted after a crash - the details are in error.log.", warning: true);

        // The data stayed in app\ this run - see DataFolder.Prepare. Said, so
        // it isn't a silent mystery why it still lives there.
        if (DataFolder.MoveProblem is { } problem)
            _tray.Notify("DeskMon", DataFolder.UsingOldFolder
                ? $"Couldn't move your data to %APPDATA%\\DeskMon: {problem} It stays in app\\ for now; the next start tries again."
                : problem, warning: true);

        // Said for the same reason: this run's folders are the defaults, so
        // with custom ones set the notes and sessions seem to have vanished.
        if (_settings.NotLoaded)
            _tray.Notify("DeskMon", "settings.json couldn't be read, so this run uses the default settings and folders. " +
                                    "The file is unchanged - restart DeskMon to load it. If this comes back, a value in it is mistyped: see error.log.", warning: true);

        _heldNotes.Tick += (_, _) => AddHeldNotes();
        if (_notesStore.HeldNotes().Count > 0)
            _heldNotes.Start();

        _tray.ToggleWidget += show =>
        {
            _userHidden = !show;
            if (show) Show(); else Hide();
            UpdateDrift();
        };
        _tray.SetAlwaysOnTop += SetAlwaysOnTop;
        _tray.SetLocked += SetLocked;
        _tray.ResetPeaks += ResetPeaks;
        _tray.IsAlwaysOnTop = () => _settings.AlwaysOnTop;
        _tray.IsLocked = () => _settings.Locked;
        _tray.OpenHardware += () => _ = ShowHardwareAsync();
        // Through Open, like the toolbar and menu, so a window that can't be
        // made says so rather than counting towards a crash.
        _tray.OpenVersions += () => Open("versions window", ShowVersions);
        _tray.OpenSessions += () => Open("sessions window", () => ShowSessions(null));
        _tray.OpenAchievements += () => Open("achievements window", ShowAchievements);
        _tray.OpenNotes += () => Open("notes window", () => Notes().ShowAndFocus(_gameName));
        _tray.OpenNotesFolder += OpenNotesFolder;
        _tray.OpenSettingsWindow += () => Open("settings window", () => SettingsPanel().ShowAndFocus());
        _tray.OpenSettings += OpenSettingsFile;
        _tray.ReloadSettings += RestartForSettings;
        _tray.ExitRequested += () =>
        {
            PrepareForShutdown();
            Application.Current.Shutdown();
        };
    }

    /// <summary>
    /// Flattens the registry into the list the panel draws: the hardware header,
    /// then each section's title followed by its rows. A separator goes above
    /// every section except the first.
    /// </summary>
    private void BuildRows()
    {
        if (_settings.ShowHardwareNames)
        {
            _header = new HeaderRow(_theme, _settings);
            _allItems.Add(new PanelItem(_header, false, null));
        }

        foreach (var section in OrderedSections())
        {
            if (section.Metrics.Length == 0)
                continue;   // an all-commented-out section shouldn't leave a stray title

            // The shade and fill too, for the duotone icon - see MetricSection.
            var sectionRow = new SectionRow(section.Title, _theme, _settings, section.Icon, section.Tooltip,
                                            section.IconShade, section.IconFill);
            if (section.OnlyWhileGaming)
            {
                _gameSections.Add(sectionRow);
                sectionRow.SetSuffix(NoGameTitle);   // until a game starts
            }
            _allItems.Add(new PanelItem(sectionRow, section.OnlyWhileGaming, null));

            // By label, so a later row can find the one it folds under.
            var byLabel = new Dictionary<string, MetricRow>(StringComparer.OrdinalIgnoreCase);

            foreach (var metric in section.Metrics)
            {
                var row = new MetricRow(metric, section.Title, _theme, _settings);
                _rows.Add(row);

                // A row folding under another is drawn like a detail row is -
                // only while that one is unfolded - so the hiding is the same
                // DetailOf check. A FoldsUnder naming no earlier row in the
                // section is ignored and the row just shows, rather than going
                // missing for a typo in the registry.
                MetricRow? parent = null;
                if (metric.FoldsUnder is { } under && byLabel.TryGetValue(under, out var found))
                {
                    parent = found;
                    parent.AddFolded(row);
                }

                _allItems.Add(new PanelItem(row, section.OnlyWhileGaming, sectionRow, parent));
                byLabel.TryAdd(metric.Label, row);
            }
        }

        RefreshVisibleItems();
    }

    /// <summary>
    /// MetricRegistry's sections in the order they were last dragged into:
    /// those named in SectionOrder first, in that order, then any others in
    /// the registry's own order - a section added to the registry since still
    /// shows, at the bottom.
    /// </summary>
    private IEnumerable<MetricSection> OrderedSections()
    {
        var order = _settings.SectionOrder;

        return MetricRegistry.Sections
            .Select((section, index) => (section, index))
            .OrderBy(entry =>
            {
                int saved = order.FindIndex(key => string.Equals(key, entry.section.Title, StringComparison.OrdinalIgnoreCase));
                return saved >= 0 ? saved : order.Count + entry.index;
            })
            .Select(entry => entry.section);
    }

    /// <summary>
    /// Rebuilds the drawn list for the current game state, dropping game-only
    /// sections when no game is running and fixing up which section shows a
    /// separator, since that depends on what ends up above it.
    ///
    /// Nothing is redrawn when the list comes out the same. Clearing it remakes
    /// every row's template and lays the window out twice, on the UI thread,
    /// and a game starting or ending came here twice each - to no effect when
    /// the desktop and game layouts show the same sections - which is part of
    /// the 2-3 s stalls the log shows there.
    /// </summary>
    /// <param name="refit">Re-fit the window even if the list is unchanged: its size is what is being put right.</param>
    private void RefreshVisibleItems(bool refit = false)
    {
        // Remembered so ApplySettings can tell whether the list needs redoing.
        _visibilityApplied = VisibilitySettings();

        var wanted = new List<object>(_allItems.Count);
        var spares = new HashSet<object>(ReferenceEqualityComparer.Instance);

        bool isFirstSection = true;
        foreach (var entry in _allItems)
        {
            if (entry.GameOnly && !_inGame && _settings.HideFpsWithoutGame)
                continue;

            // Left out of this layout altogether: the heading by itself, the
            // rows by the section they are in.
            if ((entry.Item as SectionRow ?? entry.Section) is { } owner && IsHidden(owner))
                continue;

            if (entry.Item is SectionRow section)
            {
                // Side by side, the panel draws an upright line between the
                // columns instead; a heading's own line would sit across the
                // top of its column, under nothing.
                section.SetSeparator(!isFirstSection && !Horizontal);
                isFirstSection = false;
                wanted.Add(section);   // headings always stay, so a folded
                continue;              // section can be unfolded again
            }

            if (entry.Section is { IsCollapsed: true })
                continue;

            // A detail row hides with its metric's arrow as well as with the
            // section, so folding a section also hides anything unfolded in it.
            if (entry.DetailOf is { IsExpanded: false })
            {
                // Side by side, kept as a spare instead: its column keeps the
                // room for it, so unfolding the list doesn't widen the strip
                // and push every column after it along. Stacked, the width is
                // pinned to the unfolded layout already - see LockPanelWidth.
                if (Horizontal)
                {
                    spares.Add(entry.Item);
                    wanted.Add(entry.Item);
                }
                continue;
            }

            wanted.Add(entry.Item);
        }

        // By reference, as _spareItems is: two rows can be equal in every value.
        bool same = wanted.Count == _visibleItems.Count && _spareItems.SetEquals(spares);
        for (int i = 0; same && i < wanted.Count; i++)
            same = ReferenceEquals(wanted[i], _visibleItems[i]);

        if (!same)
        {
            _visibleItems.Clear();
            _spareItems.Clear();
            _spareItems.UnionWith(spares);
            foreach (object item in wanted)
                _visibleItems.Add(item);
        }

        if (!same || refit)
            ResizeToContent();
    }

    /// <summary>
    /// Folded rows in the list only to hold their column's width - see
    /// <see cref="SectionsPanel.IsSpare"/>. Compared by reference: two rows
    /// can be equal in every value they show.
    /// </summary>
    private readonly HashSet<object> _spareItems = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Makes the window re-fit its content. SizeToContent doesn't always
    /// revisit the size when items are added or removed after the window is up,
    /// which is exactly what happens when a game starts.
    ///
    /// Once the width has been pinned this only revisits the height, so folding
    /// a section moves the bottom edge and nothing else.
    /// </summary>
    private void ResizeToContent()
    {
        if (!IsLoaded)
            return;

        // Named for the freeze log - see Activity. The 1.67.1 freeze came as a
        // section was unfolded, and this is the layout pass that follows it.
        using var step = Activity.Begin("re-fitting the widget");

        SizeToContent = SizeToContent.Manual;
        UpdateLayout();
        SizeToContent = _widthLocked ? SizeToContent.Height : SizeToContent.WidthAndHeight;
        UpdateLayout();
        RestorePosition();   // a taller panel must not end up off the screen edge
    }

    /// <summary>
    /// Pins the panel's width to the widest layout it could ever need, measured
    /// with every section and every sensor list unfolded.
    ///
    /// Folding used to re-measure both dimensions, so clicking an arrow moved
    /// the panel's left and right edges as well as its bottom - the whole thing
    /// twitched on every click. Only the height follows the content now.
    ///
    /// It has to be the unfolded layout that is measured, not the current one:
    /// the width must already be enough for rows that are not on screen yet, or
    /// unfolding one would clip it. Anything wider still than that - a long
    /// game name in a heading - trims with an ellipsis instead of stretching
    /// the panel, which is what the MaxWidth in the templates is there for.
    /// </summary>
    private void LockPanelWidth()
    {
        if (!IsLoaded || _widthLocked)
            return;

        // Side by side, folding a section is how the strip is made narrower,
        // so the width is left to follow the columns. Still redrawn, as the
        // callers expect: the first one has just added the detail rows.
        if (Horizontal)
        {
            RefreshVisibleItems(refit: true);
            return;
        }

        // Draw everything, including what is folded away and the game-only
        // rows, purely to find out how wide the worst case is.
        _visibleItems.Clear();
        foreach (var entry in _allItems)
            _visibleItems.Add(entry.Item);

        SizeToContent = SizeToContent.WidthAndHeight;
        UpdateLayout();

        double widest = ActualWidth;

        _widthLocked = true;
        Width = widest;

        RefreshVisibleItems(refit: true);   // puts back what should actually be on screen
    }

    // --- Vertical or horizontal ---------------------------------------------

    /// <summary>The sections side by side rather than stacked - the WidgetLayout setting.</summary>
    private bool Horizontal => string.Equals(_settings.WidgetLayout, "horizontal", StringComparison.OrdinalIgnoreCase);

    /// <summary>The panel the rows are laid out in, once the list has made it - see SectionsPanel_Loaded.</summary>
    private SectionsPanel? _sectionsPanel;

    /// <summary>The layout the panel was last set to, so a settings change can tell it moved.</summary>
    private bool? _horizontalApplied;

    /// <summary>
    /// The list makes its panel from a template, so it can't be named in the
    /// XAML: it says when it is there instead, and takes the layout then.
    /// </summary>
    private void SectionsPanel_Loaded(object sender, RoutedEventArgs e)
    {
        _sectionsPanel = sender as SectionsPanel;
        if (_sectionsPanel is not null)
            _sectionsPanel.IsSpare = item => item is not null && _spareItems.Contains(item);
        ApplyLayoutMode();
    }

    /// <summary>
    /// Switches between stacked and side by side, live.
    ///
    /// Side by side, the width is let go of - it follows the columns, so
    /// folding one narrows the strip. Stacked again, it is pinned to the
    /// widest layout once more, as at startup, so folding there moves only
    /// the bottom edge - see <see cref="LockPanelWidth"/>.
    /// </summary>
    private void ApplyLayoutMode()
    {
        _horizontalApplied = Horizontal;

        if (_sectionsPanel is not null)
        {
            _sectionsPanel.Columns = Horizontal;
            _sectionsPanel.SeparatorBrush = _theme.Separator;
        }

        if (Horizontal)
        {
            _widthLocked = false;
            Width = double.NaN;
            RefreshVisibleItems(refit: true);
        }
        else if (_detailsBuilt)
        {
            RelockWidth();
        }
        else
        {
            RefreshVisibleItems(refit: true);   // the width is pinned once the sensor lists exist
        }
    }

    /// <summary>
    /// Keeps the widget out of Alt+Tab. A tool window still draws and still
    /// takes mouse input, it just isn't a "real" app window to the shell.
    /// </summary>
    private TopmostGuard? _topmost;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;

        int style = GetWindowLong(_handle, GWL_EXSTYLE);
        SetWindowLong(_handle, GWL_EXSTYLE, style | WS_EX_TOOLWINDOW);

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(OnWindowMessage);

            // So a graphics driver being replaced is noticed before the next
            // GPU read calls into it - see OnDisplayAdapterChanged. Without it
            // DeskMon runs as before; only the pause is lost.
            _adapterNotifications = RegisterForDisplayAdapters(_handle);
            if (_adapterNotifications == IntPtr.Zero)
                App.Log("graphics driver", $"Couldn't ask to hear about display adapter changes (error {Marshal.GetLastWin32Error()}).");

            // Always on top kept on top: Windows can take it away without WPF
            // noticing - see TopmostGuard. Also checked on every tick.
            _topmost = new TopmostGuard(this);
            _topmost.Attach(source);
        }

        // Here because a hotkey belongs to a window handle, and this is the
        // first moment the widget has one. The widget rather than the notepad,
        // because the notepad may never have been opened.
        _screenshotHotkey = new GlobalHotkey(this, id: 1);
        _screenshotHotkey.Pressed += () => _ = TakeScreenshotAsync();

        _overlayHotkey = new GlobalHotkey(this, id: 2);
        _overlayHotkey.Pressed += ToggleFpsOverlay;

        RegisterHotkeys();
    }

    /// <summary>
    /// Keeps the widget from taking focus when it is clicked.
    ///
    /// Two reasons. Clicking a heading on an unfocused window would otherwise
    /// spend the first click on activating it - press once, nothing happens,
    /// press again, it works. And a widget that floats over a game must never
    /// pull focus out of that game just because it was clicked.
    /// </summary>
    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Not handled: the window's own processing of it must still run.
        if (msg == WM_DEVICECHANGE)
        {
            NoteDeviceChange(wParam, lParam);
            return IntPtr.Zero;
        }

        if (msg != WM_MOUSEACTIVATE)
            return IntPtr.Zero;

        handled = true;
        return new IntPtr(MA_NOACTIVATE);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Started with Windows, the window can be made while the screen is
        // still at boot resolution; the re-fit after the names arrive then
        // picks up the real limit - see RefreshSizeLimit.
        RefreshSizeLimit();
        RestorePosition();

        // Opening LibreHardwareMonitor loads a kernel driver and enumerates
        // hardware, which takes a few hundred ms. Off the UI thread so the
        // widget is on screen immediately.
        var hub = await Task.Run(() => new SensorHub(_settings.PreferredGpu, _settings.SensorIntervalMs));
        _hub = hub;

        // Name the hardware the readings actually come from, which for the GPU
        // is the card PickGpu settled on - not whatever Windows lists first.
        if (_header is not null)
        {
            _header.SetHardware(hub.CpuName, hub.GpuName);

            // The window already sized itself to the metric rows while these
            // names were still a placeholder, and SizeToContent does not revisit
            // that on its own - a long card name would hang past the border.
            // Toggling it forces one more measure pass.
            SizeToContent = SizeToContent.Manual;
            UpdateLayout();
            SizeToContent = SizeToContent.WidthAndHeight;
            UpdateLayout();
            RestorePosition();   // re-clamp in case it just grew off the screen edge
        }

        if (hub.StartupError is not null)
            _baseTooltip = "Temperatures unavailable\nRun DeskMon as administrator.\n\n" + hub.StartupError;

        _alerts = new AlertWatcher(_settings);

        _timer.Start();
        OnTick(this, EventArgs.Empty);   // don't wait a full interval for data

        // A minute in, so starting with Windows doesn't wait on the network,
        // then once a day for a PC that is never switched off.
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(24);
            await CheckForUpdatesAsync();
        };
        _updateTimer.Interval = TimeSpan.FromMinutes(1);
        _updateTimer.Start();

        // The achievements once at start, a little after it, so starting with
        // Windows isn't slowed by reading every log. The very first run takes
        // in what the history already earned quietly - see Achievements.Book.Take.
        var achievementsAtStart = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        achievementsAtStart.Tick += (_, _) =>
        {
            achievementsAtStart.Stop();
            CheckAchievements(celebrate: true);
        };
        achievementsAtStart.Start();

        _updateCheckApplied = _settings.CheckForUpdates ? _settings.UpdateRepository.Trim() : string.Empty;
        _updateSoon.Tick += async (_, _) =>
        {
            _updateSoon.Stop();
            await CheckForUpdatesAsync();
        };

        // After the first tick, not before: the PresentMon search walks
        // folders, and the readings shouldn't wait on a tooltip.
        //
        // Checked once at startup: installing either program means restarting
        // DeskMon anyway for it to be picked up, so a stale answer can't linger.
        var missing = await Task.Run(() => Prerequisites.Check(_settings));
        _missingNote = Prerequisites.Describe(missing);
        UpdateTooltip();

        if (!_settings.ToolsOffered)
            OfferTools(missing);
    }

    private ToolsPrompt? _toolsPrompt;

    /// <summary>
    /// Offers to install what is missing - at the first start, and from the
    /// versions window. Nothing is shown with nothing missing, and a second
    /// asking brings the one that is open forward rather than opening another,
    /// which could then run winget twice at once.
    /// </summary>
    private void OfferTools(IReadOnlyList<Prerequisites.Missing> missing)
    {
        if (_toolsPrompt is not null)
        {
            _toolsPrompt.Activate();
            return;
        }
        if (missing.Count == 0)
            return;

        var prompt = new ToolsPrompt(_theme, _settings, missing,
            canRestart: () => !_inGame,   // restarting would cut the game's session short
            restart: RestartForSettings,
            answered: () =>
            {
                _settings.ToolsOffered = true;
                _settings.Save();
            });
        prompt.Closed += (_, _) => _toolsPrompt = null;
        _toolsPrompt = prompt;
        prompt.Show();
    }

    /// <summary>
    /// The whole polling policy lives here:
    ///   visible      -> read sensors every IntervalMs
    ///   fullscreen   -> hide, read nothing, just re-check every HiddenCheckMs
    ///   locked/asleep-> do nothing at all
    /// </summary>
    private async void OnTick(object? sender, EventArgs e)
    {
        if (_paused || _hub is null)
            return;

        // Named for the freeze log - see Activity. These talk to other
        // programs' windows and processes, and a freeze on the UI thread
        // would be in one of them or in drawing the readings below.
        using (Activity.Begin("UI tick: keeping the windows on top"))
        {
            // A second line of defence behind the guard's own watching: should the
            // flag ever go without a message saying so, it is back within a tick.
            _topmost?.Check();

            // And the flag kept is not the whole of it: another program's topmost
            // window - a borderless game, Task Manager - covers this one as soon as
            // it is clicked. Put back above it, here and for the other windows.
            _topmost?.KeepAbove();
            foreach (var window in PanelWindows())
                window.KeepAbove();
        }

        using (Activity.Begin("UI tick: looking for a game"))
        {
            UpdateGameState();
            UpdateGameTitle();   // the playtime moves on while the game runs
            CheckpointSession();

            // PresentMon stopped by itself mid-game: started again, with the
            // dead run's frames harvested first - Start forgets them. Nothing
            // else would restart it, as TrackGame only starts it for a new game.
            if (_inGame && _fps.NeedsRestart)
            {
                HarvestFrames();
                _fps.Start(_gamePid, _settings.PresentMonPath, LoadingLockFor(_sessionGame), MenuAboveFor(_sessionGame));
            }

            // Its reason in the tooltip as it changes - it can change off the
            // UI thread, where nothing would otherwise say so.
            if (_fps.Error != _fpsErrorShown)
            {
                _fpsErrorShown = _fps.Error;
                UpdateTooltip();
            }
        }

        // Pinging only while there is a game to be lagging; Run is a no-op
        // while nothing changes, so this can be said every tick.
        _ping.Run(_inGame ? _settings.PingHost : null);

        // The router found each time a game starts: a laptop may be on another
        // network than last time. Off this thread, as listing adapters is slow.
        bool pinging = _inGame && !string.IsNullOrWhiteSpace(_settings.PingHost);
        if (pinging && !_routerAsked)
        {
            _routerAsked = true;
            FindRouter();
        }
        else if (!pinging)
        {
            _routerAsked = false;
            _routerHost = null;
        }
        _router.Run(_routerHost);

        // Before the early return below, so "vanish during a game" still logs
        // what was busy. Only the session's own game: an overlay in front
        // isn't the game to look beside.
        _busyWatch.Run(_inGame && _gamePid == _sessionPid ? _sessionPid : 0);

        // Opt-in old behaviour: vanish completely during a game instead of
        // acting as an overlay.
        if (_settings.PauseWhenFullscreen && _inGame)
        {
            if (!_hidden)
            {
                _hidden = true;
                Hide();
                _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(500, _settings.HiddenCheckMs));
            }
            return;
        }

        // Both re-baselines below take a CPU-time sample, and so does a read.
        // The two share one set of counters with no lock of their own, so a
        // prime overlapping a read still in flight would hand that read - or
        // the next one - a delta measured against the wrong sample: a CPU
        // figure that is simply wrong for one tick. Waiting a tick costs
        // nothing.
        if (_reading && (_hidden || _needsPrime))
            return;

        if (_hidden)
        {
            _hidden = false;
            if (!_userHidden)   // a game ending must not undo "hide the widget"
                Show();
            _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, _settings.IntervalMs));

            // CPU load is a delta between two samples. Without this the first
            // value after a game would be the average over the whole session.
            var resumed = _hub;
            _needsPrime = false;   // this is that re-baseline
            await PrimeAsync(resumed);
            return;
        }

        // Same delta, same problem, different cause: nothing sampled the CPU-time
        // counters while the session was locked or the machine asleep, so the
        // first reading afterwards would be the average over all of it.
        if (_needsPrime)
        {
            _needsPrime = false;
            var resuming = _hub;
            await PrimeAsync(resuming);
            return;
        }

        // While a game runs, back off to the slower interval - and while the
        // widget is hidden from the tray too: nothing is drawn then, but the
        // readings still feed the alerts and the session's peaks, which used
        // to stop entirely - no temperature alert for someone playing with
        // only the FPS overlay up, and a session log missing its worst figures.
        double wantedInterval = _inGame || _userHidden
            ? Math.Max(250, _settings.GameIntervalMs)
            : Math.Max(100, _settings.IntervalMs);
        if (Math.Abs(_timer.Interval.TotalMilliseconds - wantedInterval) > 1)
            _timer.Interval = TimeSpan.FromMilliseconds(wantedInterval);

        if (_reading)
            return;   // a slow read must not queue up more reads behind it

        _reading = true;
        try
        {
            var hub = _hub;

            // The program lists behind RAM and SWAP are the costly part of a
            // read that nothing else uses; kept fresh only while one is open.
            hub.MemoryListsShown = !_userHidden
                && _rows.Exists(row => row.IsExpanded && row.Key is "Usage/RAM" or "Usage/SWAP");

            var snapshot = await Task.Run(hub.Read);

            // Named for the freeze log - see Activity. Everything from here to
            // the end of the tick runs on the UI thread.
            using (Activity.Begin("UI tick: drawing the readings"))
            {
                AddSessionEnergy(snapshot);

                // FPS is measured by a separate process, not by SensorHub. One read
                // for all three figures, so the average and the lows describe the
                // same frames.
                if (_inGame)
                {
                    var frames = _fps.Current;
                    snapshot.Fps = frames.Fps;
                    snapshot.FpsOnePercentLow = frames.OnePercentLow;
                    snapshot.FpsPointOnePercentLow = frames.PointOnePercentLow;
                    snapshot.Latency = frames.Latency;

                    // Read like the rest of the card, but shown only now - see
                    // SensorSnapshot.GameGpuLoad.
                    snapshot.GameGpuLoad = snapshot.GpuLoad;
                    snapshot.Ping = _ping.Latest;

                    // So a first start's shader compile counts as loading -
                    // see FrameStats' "Compiling shaders".
                    FrameStats.CompilingNow = FrameStats.LooksLikeCompiling(snapshot.CpuLoad, snapshot.GpuLoad);
                }

                // The session over time, for the history's timeline. The frame
                // rate only from the session's own game, as HarvestFrames takes
                // it - an overlay in front isn't the game - and flagged while
                // its loading screen is still being left out, so the chart can
                // shade what the figures don't count.
                if (_sessionPid != 0 && _timeline is not null)
                {
                    bool ours = _inGame && _gamePid == _sessionPid;
                    bool settled = ours && _fps.SessionSettled;

                    // What held it back this moment - only once the loading
                    // screen is over, which would read as "other" for minutes.
                    var limit = settled
                        ? Bottleneck.Judge(snapshot.Fps, PerformanceScore.TargetFor(_sessionGame),
                                           snapshot.GpuLoad, snapshot.CpuCoreMax, snapshot.CpuLoad)
                        : null;
                    var now = DateTime.Now;
                    _bottleneck?.Add(now, limit);

                    _timeline.Sample(now, ours ? snapshot.Fps : null, ours ? snapshot.FpsOnePercentLow : null,
                                     snapshot.CpuTemp, snapshot.GpuTemp, ours && !settled, _ping.Latest, limit,
                                     _router.Latest, _busyWatch.Latest, snapshot.CpuLoad, snapshot.GpuLoad);

                    // Each new ping once - see _lagSeen. Only with a router
                    // answering at all: with none found there is nothing to
                    // compare, and every lost ping would read as the router's.
                    long pingsSent = _ping.Totals.Sent;
                    if (pingsSent != _lagSeen)
                    {
                        _lagSeen = pingsSent;
                        if (ours && _router.Totals.Sent > _routerAtStart.Sent)
                            _lag?.Add(_ping.Latest, _router.Latest);
                    }
                }

                if (!_detailsBuilt)
                    BuildDetailRows(snapshot);

                foreach (var row in _rows)
                    row.Apply(snapshot);

                if (_detailsBuilt && _rows.Exists(row => row.DetailsChanged))
                    RebuildDetailRows(snapshot);

                KeepColumnsInside();

                if (_alerts is not null)
                    foreach (string alert in _alerts.Check(snapshot))
                        Alert(alert);
            }

            if (!_trimmed)
            {
                _trimmed = true;
                TrimMemory();   // hand back everything JIT and startup needed
                KeepResident(); // after it, so the floor is the warm set, not startup's
            }

            bool diskBusy = NoteDiskLoad(snapshot);

            // A young-object GC every half minute. .NET sizes that generation
            // from the CPU's L3 cache - 96 MB on a 7800X3D - and left to
            // itself held about 50 MB for a widget that makes 100 KB of
            // garbage a second and keeps 12 MB, collecting every few minutes.
            // Collected this often it stays at a few MB, for about 0.1 ms each.
            // The setting meant for it (GCgen0size) is only read from an
            // environment variable, not from the app's own config, and a
            // user-wide variable would change every .NET program.
            //
            // Not on a busy disk: it stops every thread, UI included, and with
            // a game installing one took 22 s instead of 0.1 ms. It only saves
            // a few MB, so it waits until the disk is calm again.
            if (!diskBusy && DateTime.UtcNow - _lastYoungCollect >= YoungCollectEvery)
            {
                _lastYoungCollect = DateTime.UtcNow;
                using (Activity.Begin("UI tick: young-object collection"))
                    GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            }
        }
        catch (Exception ex)
        {
            // This is async void: let out, a read or a draw that threw went to
            // the crash handler and counted towards a restart. One bad tick
            // should cost that tick; the next one tries again. Logged once
            // per kind of error, as one that repeats would do so every tick.
            string what = ex.GetType().Name + ": " + ex.Message;
            if (what != _tickError)
            {
                _tickError = what;
                App.Log("reading the sensors", ex);
            }
        }
        finally
        {
            _reading = false;
        }
    }

    /// <summary>The last error a tick logged, so one that repeats every tick is written once - see OnTick.</summary>
    private string? _tickError;

    /// <summary>When the strip may next be re-fitted - see <see cref="KeepColumnsInside"/>.</summary>
    private DateTime _nextColumnFit;

    /// <summary>
    /// The strip's needed and actual width at the last remake, and how many
    /// remakes in a row found them the same - so KeepColumnsInside can stop
    /// trying what a remake can't fix.
    /// </summary>
    private (double Needed, double Actual) _lastRemakeWidths = (double.NaN, double.NaN);
    private int _remakesAtSameWidths;

    /// <summary>Enough for a remake that settles over a pass or two; past it, it isn't going to.</summary>
    private const int MaxRemakesAtSameWidths = 3;

    /// <summary>
    /// Side by side, the window opens narrow and grows over the next layout
    /// passes, as the columns settle on their widths. When the last of those
    /// was missed, as could happen while Windows was starting, the strip
    /// stayed narrow with its last column cut off - the GAME section gone -
    /// until the next fold or game redrew it. So each tick checks, and does
    /// what a fold does.
    ///
    /// Held to once in ten seconds: a strip wider than every screen together
    /// can never fit, and must not redraw the whole list on each tick.
    ///
    /// Also when a row is squeezed inside a column that does fit - see
    /// RowSqueezed. Both are put right by remaking the rows rather than only
    /// re-fitting, since a re-fit reuses the stale widths behind the second.
    /// </summary>
    private void KeepColumnsInside()
    {
        if (_sectionsPanel is not { Columns: true } panel || !IsVisible)
            return;

        // The hold first: RowSqueezed walks every row's parts, and checked
        // ahead of it that walk ran on every tick, in games too, for an
        // answer used once in ten seconds.
        if (DateTime.UtcNow < _nextColumnFit)
            return;

        double right = panel.TranslatePoint(new Point(panel.NeededWidth, 0), this).X;
        if (right <= ActualWidth + 1 && !RowSqueezed(panel))
            return;

        _nextColumnFit = DateTime.UtcNow + TimeSpan.FromSeconds(10);

        // Given up after a few remakes that changed nothing: a strip wider
        // than every screen together, or a row a remake can't widen, used to
        // have every row's template rebuilt every ten seconds for the whole
        // run, to no effect. Any change of either width - a fold, a layout,
        // a display or DPI re-fit - counts as new and gets its tries again.
        var widths = (panel.NeededWidth, ActualWidth);
        if (widths == _lastRemakeWidths)
        {
            if (_remakesAtSameWidths >= MaxRemakesAtSameWidths)
                return;
            _remakesAtSameWidths++;
        }
        else
        {
            _lastRemakeWidths = widths;
            _remakesAtSameWidths = 1;
        }

        // A strip that still doesn't fit after its rows were remade was most
        // likely held to a size limit from when the screen was smaller - see
        // RefreshSizeLimit. Remaking alone never got past it.
        RefreshSizeLimit();
        RemakeRows();
    }

    /// <summary>
    /// True when a metric row's value and bar got less room than they asked
    /// for: the row was laid out from a stale, too-small width, and shows its
    /// label alone. Nothing about the window gives that away - it is sized to
    /// the same stale widths - so the parts of the row are compared instead.
    /// Metric rows only: a heading may trim a long game name on purpose.
    /// </summary>
    private static bool RowSqueezed(SectionsPanel panel)
    {
        // Through the visual tree: the panel is an items host, whose Children
        // belong to the list rather than to code poking at it.
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(panel); i++)
        {
            if (VisualTreeHelper.GetChild(panel, i) is not UIElement child
                || child.Visibility != Visibility.Visible
                || child is not FrameworkElement { DataContext: MetricRow }
                || VisualTreeHelper.GetChildrenCount(child) == 0
                || VisualTreeHelper.GetChild(child, 0) is not System.Windows.Controls.Grid strip)
                continue;

            // Without the part's own margin: DesiredSize has it and RenderSize
            // doesn't, so the throttle flag's 4 px margin read as squeezed
            // whenever the flag was up, and the rows were remade every ten
            // seconds of a hot game. Only the outward part of a margin - a
            // negative one, as the hover strip's, makes nothing squeezed.
            foreach (UIElement part in strip.Children)
            {
                if (part.Visibility != Visibility.Visible)
                    continue;
                var margin = (part as FrameworkElement)?.Margin ?? default;
                double asked = part.DesiredSize.Width - Math.Max(0, margin.Left) - Math.Max(0, margin.Right);
                if (part.RenderSize.Width + 1 < asked)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Takes a fresh CPU-time baseline, marked as a read in flight. Without
    /// the mark, the next tick could start a read while this was still on the
    /// worker - the two share NativeStats' counters, which have no lock, and
    /// that overlap is the wrong CPU figure the checks in OnTick exist to stop.
    /// </summary>
    private async Task PrimeAsync(SensorHub hub)
    {
        _reading = true;
        try
        {
            await Task.Run(hub.Prime);
        }
        finally
        {
            _reading = false;
        }
    }

    /// <summary>
    /// Slots in the detail rows for every expandable metric, once the first
    /// snapshot has shown which sensors this machine has. Runs once.
    ///
    /// It cannot be done in BuildRows: the sensor library is opened after the
    /// window is already up, so when the rows are built nothing yet knows
    /// whether this chip reports two temperatures or a dozen.
    /// </summary>
    private void BuildDetailRows(SensorSnapshot snapshot)
    {
        _detailsBuilt = true;

        // Walked backwards so that inserting never shifts an index still to come.
        for (int i = _allItems.Count - 1; i >= 0; i--)
        {
            var entry = _allItems[i];
            if (entry.Item is not MetricRow row || !row.HasDetails)
                continue;

            var details = row.BuildDetails(snapshot);

            // Inserted back to front at the same spot, which lands them in order.
            for (int d = details.Count - 1; d >= 0; d--)
                _allItems.Insert(i + 1, entry with { Item = details[d], DetailOf = row });
        }

        // Now that every row that could ever be drawn exists, the widest
        // possible layout can be measured. This also redraws, so a row left
        // unfolded in settings.json appears.
        LockPanelWidth();
    }

    /// <summary>
    /// Swaps in new detail rows for every list whose length has changed for a
    /// while - see <see cref="MetricRow.DetailsChanged"/>. Rare: a drive
    /// plugged in or taken out.
    ///
    /// Only DetailRow entries are taken out: rows folded under a metric hang
    /// on it the same way (DetailOf), and they are not part of its list.
    /// </summary>
    private void RebuildDetailRows(SensorSnapshot snapshot)
    {
        foreach (var row in _rows.Where(r => r.DetailsChanged).ToList())
        {
            _allItems.RemoveAll(entry => entry.Item is DetailRow && entry.DetailOf == row);

            int at = _allItems.FindIndex(entry => entry.Item == row);
            if (at < 0)
            {
                row.RebuildDetails(snapshot);   // not drawn - clears the flag all the same
                continue;
            }

            var entryOfRow = _allItems[at];
            var details = row.RebuildDetails(snapshot);
            for (int d = details.Count - 1; d >= 0; d--)
                _allItems.Insert(at + 1, entryOfRow with { Item = details[d], DetailOf = row });
        }

        // Measured again, as at startup: a longer drive name can widen the
        // panel. Side by side, the width follows the columns anyway.
        if (Horizontal)
            RefreshVisibleItems();
        else
            RelockWidth();
    }

    /// <summary>
    /// Collects what startup (JIT, XAML parsing, hardware enumeration) left
    /// behind and gives the freed heap back. Deliberately only done at startup
    /// and when a game takes over, never on the polling path.
    ///
    /// The working set is no longer emptied as well (EmptyWorkingSet). That
    /// pushed every page DeskMon had - its own code included - out to Windows'
    /// spare list, and while WinRAR unpacked or an installer ran, their file
    /// cache took that memory over. The next time DeskMon ran a piece of
    /// itself - painting the tray menu - it had to read it back from a disk
    /// buried in their work and antivirus scans, and froze for tens of seconds,
    /// so stuck that even a memory dump couldn't pause it. Windows trims an
    /// idle process's pages by itself when memory is actually short; doing it
    /// ahead of time only made the widget the first thing to go.
    /// </summary>
    private static void TrimMemory()
    {
        // Named for the freeze log - see Activity: a full blocking collection
        // on the UI thread.
        using var step = Activity.Begin("trimming memory");
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        catch { /* purely an optimisation */ }
    }

    /// <summary>
    /// Floors DeskMon's working set at what it uses once warm, so Windows
    /// can't page the widget out on its own. Leaving it to Windows (see
    /// TrimMemory) still froze it for 82 s during an antivirus scan: an idle
    /// widget's pages are the first Windows takes back while a scan fills the
    /// file cache, and reading them back from a disk the scan has saturated
    /// takes seconds a page. The memory is in use anyway; this only stops it
    /// going. Clamped, so a bloated moment can't pin hundreds of MB for good.
    /// </summary>
    /// <remarks>
    /// A fixed floor. It was the working set at the first tick, up to 256 MB -
    /// but that is still the startup peak, as TrimMemory frees the heap and not
    /// the pages, and the widget was seen holding 268 MB it could never give
    /// to a game short of RAM. The tick's own pages are the recently used ones,
    /// which are what a floor keeps, so it need only be as big as they are.
    ///
    /// With <paramref name="whole"/>, all of what is in memory now, up to the
    /// old 256 MB, for as long as the disk is busy: a game installing brought
    /// the widget from 200 MB down to exactly this floor, and the pages under
    /// a GC or a repaint aren't the tick's. It is only for a while, so the
    /// reason for the small floor doesn't apply.
    /// </remarks>
    private static void KeepResident(bool whole = false)
    {
        try
        {
            const long floor = 96L << 20;
            const long wholeLimit = 256L << 20;
            long minimum = whole ? Math.Clamp(Environment.WorkingSet, floor, wholeLimit) : floor;

            // The maximum stays soft (MAX_DISABLE), so the widget can still
            // grow past the floor - opening the sessions window, say.
            if (!SetProcessWorkingSetSizeEx(GetCurrentProcess(), (nint)minimum, (nint)(floor * 4),
                                            QuotaLimitsHardWsMinEnable | QuotaLimitsHardWsMaxDisable))
                App.Log("keeping the widget in memory", $"SetProcessWorkingSetSizeEx failed (error {Marshal.GetLastWin32Error()}).");
        }
        catch (Exception ex)
        {
            App.Log("keeping the widget in memory", ex);
        }
    }

    /// <summary>
    /// Whether the disks are working hard, and what follows from it. Any part
    /// of DeskMon no longer in memory then comes back through a queue behind
    /// the installer's writes - a browser in use keeps its pages warm, an idle
    /// widget doesn't - so this is when it must hold on to what it has.
    /// </summary>
    private bool NoteDiskLoad(SensorSnapshot snapshot)
    {
        var now = DateTime.UtcNow;
        if ((snapshot.DiskRead ?? 0) + (snapshot.DiskWrite ?? 0) >= DiskBusyMbPerSecond)
            _diskBusyAt = now;

        bool busy = now - _diskBusyAt < DiskBusyHold;
        FreezeWatchdog.DiskBusy = busy;

        // Only on a change: this is every tick, and the floor is a kernel call.
        if (busy != _diskBusy)
        {
            _diskBusy = busy;
            KeepResident(whole: busy);
        }
        return busy;
    }

    private const uint QuotaLimitsHardWsMinEnable = 0x1;
    private const uint QuotaLimitsHardWsMaxDisable = 0x8;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr process, nint minimum, nint maximum, uint flags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    /// <summary>
    /// The frame rate <paramref name="game"/>'s loading screens are locked at,
    /// if one is set - see AppSettings.GameLoadingFps. By the session's name,
    /// as the per-game FPS target is, since both are set from the sessions window.
    /// </summary>
    private double? LoadingLockFor(string? game)
        => game is not null && _settings.GameLoadingFps.TryGetValue(game, out double fps) ? fps : null;

    /// <summary>
    /// Three times <paramref name="game"/>'s FPS target - its own, or Settings'
    /// - above which a second is a menu, left out of the session's figures; see
    /// FrameStats' "Menus left out". From the target, so a game aimed at a
    /// high frame rate keeps its fast play.
    /// </summary>
    private static double MenuAboveFor(string? game) => 3 * PerformanceScore.TargetFor(game);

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
        VersionText.Foreground = lit ? _theme.Section : _theme.Header;
        VersionText.FontSize = Math.Max(8, _settings.FontSize - 2.5);
        // An outline at rest so it looks like a button, the accent when lit.
        VersionChip.BorderBrush = lit ? _theme.Accent : _theme.Separator;
        VersionChip.Background = lit ? _theme.AccentAt(0x40) : Brushes.Transparent;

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

    // --- Position ---------------------------------------------------------

    private void RestorePosition()
    {
        // The saved place is the one from before this drag: a tick re-fitting
        // the widget under the mouse would pull it back there.
        if (_draggingWidget)
            return;

        // Default spot: top-right of the primary work area.
        var work = SystemParameters.WorkArea;
        double left = _settings.Left ?? work.Right - ActualWidth - 24;
        double top = _settings.Top ?? work.Top + 24;

        // A monitor may have been unplugged since the position was saved.
        double minLeft = SystemParameters.VirtualScreenLeft;
        double minTop = SystemParameters.VirtualScreenTop;
        double maxLeft = minLeft + SystemParameters.VirtualScreenWidth - ActualWidth;
        double maxTop = minTop + SystemParameters.VirtualScreenHeight - ActualHeight;

        Left = maxLeft > minLeft ? Math.Clamp(left, minLeft, maxLeft) : minLeft;
        Top = maxTop > minTop ? Math.Clamp(top, minTop, maxTop) : minTop;
    }

    /// <summary>
    /// The whole panel is the drag handle, and the section headings are also
    /// buttons, so the two have to be told apart.
    ///
    /// A heading never moves the widget. Pressing one starts watching the
    /// mouse instead: let go where you pressed and it was a click, which folds
    /// the section; move it up or down first and it was a drag, which moves
    /// the section - see <see cref="Panel_MouseMove"/>. That can be told apart
    /// here, unlike for the widget itself, because the mouse is followed by
    /// hand rather than by DragMove, which nudges the window by a pixel or two
    /// even when the cursor holds still. Headings are thin strips and the rest
    /// of the panel still drags the widget.
    /// </summary>
    private void Panel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindSection(e.OriginalSource) is { } heading)
        {
            _pressedSection = heading;
            _pressedAt = e.GetPosition(Panel);

            // So the move and the release still come here when the mouse
            // leaves the heading - or the widget - on the way.
            Panel.CaptureMouse();
            e.Handled = true;
            return;
        }

        // Same bargain as a heading, for the same reason: a row that unfolds a
        // list cannot also be a drag handle. Only rows that actually have a
        // list are affected - every other row still drags.
        if (FindExpandable(e.OriginalSource) is { } expandable)
        {
            ToggleMetric(expandable);
            e.Handled = true;
            return;
        }

        if (_settings.Locked)
            return;

        _draggingWidget = true;
        try
        {
            DragMove();   // blocks until the button is released
        }
        catch (InvalidOperationException)
        {
            return;       // button was already up; nothing moved
        }
        finally
        {
            _draggingWidget = false;
        }

        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Save();
    }

    // --- Moving a section by its heading ----------------------------------

    /// <summary>The heading pressed and not yet let go of; null otherwise.</summary>
    private SectionRow? _pressedSection;

    /// <summary>Where it was pressed, in the panel's coordinates.</summary>
    private Point _pressedAt;

    /// <summary>The press has moved far enough to be a drag rather than a click.</summary>
    private bool _draggingSection;

    /// <summary>The widget itself is being dragged - see RestorePosition.</summary>
    private bool _draggingWidget;

    /// <summary>
    /// Moves the pressed section as the mouse goes - live, so the panel itself
    /// shows where it will land, rather than drawing a line to aim at.
    ///
    /// Only once the mouse has moved Windows' drag distance from where it was
    /// pressed: a hand never holds perfectly still, and a click that wobbled
    /// by a pixel must still fold the section, not move it nowhere.
    /// </summary>
    private void Panel_MouseMove(object sender, MouseEventArgs e)
    {
        if (_pressedSection is not { } moving || e.LeftButton != MouseButtonState.Pressed)
            return;

        if (!_draggingSection)
        {
            var at = e.GetPosition(Panel);
            if (Math.Abs(at.Y - _pressedAt.Y) < SystemParameters.MinimumVerticalDragDistance
                && Math.Abs(at.X - _pressedAt.X) < SystemParameters.MinimumHorizontalDragDistance)
                return;

            _draggingSection = true;
            moving.IsDragging = true;
            Mouse.OverrideCursor = Horizontal ? Cursors.SizeWE : Cursors.SizeNS;

            // The frame and the dimming follow the layout rather than the
            // mouse: a move rebuilds the rows, and only after the next layout
            // pass are they where they will be drawn.
            ShowDragFrame();
            RowsHost.LayoutUpdated += RowsHost_LayoutUpdatedWhileDragging;
        }

        // Across when the sections are side by side, down when stacked.
        var position = e.GetPosition(RowsHost);
        DragSectionTo(moving, Horizontal ? position.X : position.Y);
    }

    /// <summary>A click folds the section; the end of a drag keeps the order it was left in.</summary>
    private void Panel_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pressedSection is not { } section)
            return;

        bool dragged = _draggingSection;
        EndSectionDrag();

        if (!dragged)
            ToggleSection(section);

        e.Handled = true;
    }

    /// <summary>
    /// The capture can be taken away without a release - another window
    /// popping up, Alt+Tab. The section stays where it was dragged to.
    /// </summary>
    private void Panel_LostMouseCapture(object sender, MouseEventArgs e) => EndSectionDrag();

    /// <summary>
    /// Stops following the mouse, and saves the order if it changed. Clears
    /// the state before letting go of the capture, since letting go raises
    /// LostMouseCapture, which comes straight back here.
    /// </summary>
    private void EndSectionDrag()
    {
        // LostMouseCapture bubbles, so every toolbar button letting go of the
        // mouse after a click comes through here too - with nothing to end.
        if (_pressedSection is not { } section)
            return;

        bool dragged = _draggingSection;

        _pressedSection = null;
        _draggingSection = false;

        section.IsDragging = false;

        if (dragged)
        {
            Mouse.OverrideCursor = null;   // only ever set by a drag

            // Unhooked first, so clearing the dimming below - a redraw - isn't
            // answered by dimming them all over again.
            RowsHost.LayoutUpdated -= RowsHost_LayoutUpdatedWhileDragging;
            _dragFrame?.Show(null);
            foreach (var item in _visibleItems)
                if (RowsHost.ItemContainerGenerator.ContainerFromItem(item) is UIElement box)
                    box.ClearValue(OpacityProperty);
        }

        if (Panel.IsMouseCaptured)
            Panel.ReleaseMouseCapture();

        if (dragged)
            _settings.Save();   // SectionOrder, once - not on every step of the drag
    }

    /// <summary>
    /// Puts the dragged section where the mouse is: after every other section
    /// whose middle is above the mouse, before the rest.
    ///
    /// Measured against the middles rather than the edges, and with the
    /// dragged section itself left out, so a short section dragged past a tall
    /// one doesn't swap back and forth: once it has moved, the mouse has to go
    /// back past the other one's middle - its new middle - to move it again.
    /// </summary>
    /// <param name="at">Where the mouse is along the way the sections run: down when stacked, across when side by side.</param>
    private void DragSectionTo(SectionRow moving, double at)
    {
        var sections = VisibleSectionBounds();
        int current = sections.FindIndex(s => s.Section == moving);
        if (current < 0)
            return;

        var others = sections.Where(s => s.Section != moving).ToList();
        int index = others.Count(s => (s.Start + s.End) / 2 < at);

        SectionRow? before = index < others.Count ? others[index].Section : null;
        SectionRow? nowBefore = current + 1 < sections.Count ? sections[current + 1].Section : null;

        if (before != nowBefore)
            MoveSection(moving, before);
    }

    /// <summary>The frame around the dragged section; made on the first drag.</summary>
    private DragFrame? _dragFrame;

    /// <summary>
    /// How strongly the other sections show while one is dragged. Faded rather
    /// than hidden, so the order they are in - what the drop is aimed between -
    /// can still be read.
    /// </summary>
    private const double DimmedWhileDragging = 0.45;

    /// <summary>
    /// After every layout pass of the drag: the rows have been rebuilt in
    /// their new order, so the frame and the dimming are put on them again.
    /// </summary>
    private void RowsHost_LayoutUpdatedWhileDragging(object? sender, EventArgs e) => ShowDragFrame();

    /// <summary>
    /// Frames the dragged section, heading and rows together, and fades every
    /// other row. Both are set again each time rather than kept up to date: a
    /// move clears and refills the panel's list, which throws away the old
    /// containers and with them any opacity set on them.
    ///
    /// Only sets what differs. This runs from LayoutUpdated, and redrawing
    /// the frame causes another layout pass - drawing it unchanged would come
    /// straight back here, for ever.
    /// </summary>
    private void ShowDragFrame()
    {
        if (!_draggingSection || _pressedSection is not { } moving)
            return;

        // The hardware names above the first heading belong to no section, so
        // they fade with the others.
        SectionRow? owner = null;
        foreach (var item in _visibleItems)
        {
            if (item is SectionRow section)
                owner = section;

            if (RowsHost.ItemContainerGenerator.ContainerFromItem(item) is not UIElement box)
                continue;

            double wanted = owner == moving ? 1.0 : DimmedWhileDragging;
            if (box.Opacity != wanted)
                box.Opacity = wanted;
        }

        if (_dragFrame is null)
        {
            // No adorner layer means nowhere to draw it; the lifted heading
            // and the dimming still show which section is moving.
            if (System.Windows.Documents.AdornerLayer.GetAdornerLayer(RowsHost) is not { } layer)
                return;

            _dragFrame = new DragFrame(RowsHost);
            layer.Add(_dragFrame);
        }

        var bounds = VisibleSectionBounds().Find(s => s.Section == moving);
        if (bounds.Section is null)
        {
            _dragFrame.Show(null);
            return;
        }

        // Stacked, the full width plus the heading hover strip's overhang
        // (-5 left, -4 right) so the frame lines up with it; side by side,
        // the column's full height. A little room around the rows either way.
        _dragFrame.Show(Horizontal
            ? new Rect(bounds.Start - 4, -3, bounds.End - bounds.Start + 8, RowsHost.ActualHeight + 6)
            : new Rect(-5, bounds.Start - 1, RowsHost.ActualWidth + 9, bounds.End - bounds.Start + 3));
    }

    /// <summary>
    /// Each section on screen with the stretch of the panel it covers, along
    /// the way the sections run: stacked, from the top of its heading to the
    /// bottom of its last visible row; side by side, its column's left and
    /// right edges. In the order drawn.
    /// </summary>
    private List<(SectionRow Section, double Start, double End)> VisibleSectionBounds()
    {
        var bounds = new List<(SectionRow Section, double Start, double End)>();
        bool across = Horizontal;

        foreach (var item in _visibleItems)
        {
            if (RowsHost.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement box)
                continue;

            var corner = box.TranslatePoint(new Point(0, 0), RowsHost);
            double start = across ? corner.X : corner.Y;
            double end = start + (across ? box.ActualWidth : box.ActualHeight);

            // A row belongs to the section above it; side by side every row
            // is as wide as its column, so taking the furthest edge is the same.
            if (item is SectionRow section)
                bounds.Add((section, start, end));
            else if (bounds.Count > 0)
                bounds[^1] = (bounds[^1].Section, bounds[^1].Start, Math.Max(bounds[^1].End, end));
        }

        return bounds;
    }

    /// <summary>
    /// Moves a section, with all its rows, to just before <paramref name="before"/>
    /// - or to the end with null - and redraws. The order is written into the
    /// settings here but saved when the drag ends.
    ///
    /// Works on the whole list, not just what is on screen: a game section
    /// hidden while no game runs keeps its place relative to the others.
    /// </summary>
    private void MoveSection(SectionRow moving, SectionRow? before)
    {
        // The list as groups: each heading with every row that hangs off it,
        // detail rows included. The hardware names belong to no section and
        // stay on top.
        var loose = new List<PanelItem>();
        var groups = new List<List<PanelItem>>();

        foreach (var entry in _allItems)
        {
            if (entry.Item is SectionRow)
                groups.Add(new List<PanelItem> { entry });
            else if (entry.Section is { } owner && groups.Find(g => g[0].Item == owner) is { } group)
                group.Add(entry);
            else
                loose.Add(entry);
        }

        int from = groups.FindIndex(g => g[0].Item == moving);
        if (from < 0)
            return;

        var moved = groups[from];
        groups.RemoveAt(from);

        int to = before is null ? groups.Count : groups.FindIndex(g => g[0].Item == before);
        groups.Insert(to < 0 ? groups.Count : to, moved);

        _allItems.Clear();
        _allItems.AddRange(loose);
        foreach (var group in groups)
            _allItems.AddRange(group);

        _settings.SectionOrder = groups.Select(g => ((SectionRow)g[0].Item).Key).ToList();

        RefreshVisibleItems();
    }

    /// <summary>Walks up from whatever was clicked to the section it belongs to.</summary>
    private static SectionRow? FindSection(object? source)
    {
        for (var element = source as DependencyObject; element is not null;
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is FrameworkElement { DataContext: SectionRow section })
                return section;
        }

        return null;
    }

    /// <summary>
    /// Walks up from whatever was clicked to a metric row that has a list to
    /// unfold. A row without one is not found, so it keeps dragging the widget.
    /// </summary>
    private static MetricRow? FindExpandable(object? source)
    {
        for (var element = source as DependencyObject; element is not null;
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is FrameworkElement { DataContext: MetricRow { CanExpand: true } row })
                return row;
        }

        return null;
    }

    private void ToggleSection(SectionRow section)
    {
        section.IsCollapsed = !section.IsCollapsed;

        // Into whichever layout is showing: folding a section mid-game folds
        // it in the game's layout, and leaves the desktop's as it was.
        var collapsed = CollapsedNow;
        collapsed.RemoveAll(key => string.Equals(key, section.Key, StringComparison.OrdinalIgnoreCase));

        if (section.IsCollapsed)
            collapsed.Add(section.Key);

        _settings.Save();
        RefreshVisibleItems();
    }

    /// <summary>
    /// The folded sections of the layout in use: the game's while one runs and
    /// GameLayout is on, the desktop's otherwise.
    /// </summary>
    private List<string> CollapsedNow
        => _inGame && _settings.GameLayout ? _settings.CollapsedSectionsInGame : _settings.CollapsedSections;

    /// <summary>
    /// Folds and unfolds the sections to match the layout in use - called as a
    /// game starts and ends, so the widget turns compact for the game and back
    /// for the desktop by itself.
    /// </summary>
    private void ApplyLayout()
    {
        var collapsed = CollapsedNow;

        foreach (var entry in _allItems)
            if (entry.Item is SectionRow section)
                section.IsCollapsed = collapsed.Contains(section.Key, StringComparer.OrdinalIgnoreCase);

        // Always, not only when a fold changed: which sections are shown at
        // all differs between the two layouts too (HiddenSections).
        RefreshVisibleItems();
    }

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
        row.IsExpanded = !row.IsExpanded;

        _settings.ExpandedMetrics.RemoveAll(
            key => string.Equals(key, row.Key, StringComparison.OrdinalIgnoreCase));

        if (row.IsExpanded)
            _settings.ExpandedMetrics.Add(row.Key);

        _settings.Save();
        RefreshVisibleItems();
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
                _achievementResults = results;
                ShowAchievementCount();

                // On screen, the window plays the new ones itself - they are
                // not seen yet - so no card for them as well.
                if (_achievementsWindow is { IsVisible: true } window)
                    window.Fill(results, book);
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
        Panel.BorderBrush = _theme.Border;
        _theme.Dress(Panel);
        _backdrop.Strength = _settings.WidgetBackdrop;
        UpdateDrift();   // a strength of 0 or back from it
        ApplyMeasuring();
        ApplyVersionStyle();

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
            _notes?.ShowMessage("Screenshot failed: " + ex.Message);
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

    // --- Rebuild from the source ------------------------------------------------

    /// <summary>
    /// Build.ps1 in the folder above the program's - E:\Nicke\Program\Build.ps1
    /// for app\DeskMon.exe - or null when DeveloperRebuild is off or there is
    /// no such script, which is everywhere but the machine DeskMon is written on.
    /// </summary>
    private string? BuildScript()
    {
        if (!_settings.DeveloperRebuild)
            return null;

        try
        {
            string script = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "Build.ps1"));
            return System.IO.File.Exists(script) ? script : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Hands straight over to Build.ps1, which checks that the source compiles,
    /// then closes DeskMon properly, publishes over app\ and starts it again.
    ///
    /// The compile check used to run here first, hidden, with the window only
    /// opening after it - up to 15 s of nothing on screen when the compiler
    /// had gone idle. Build.ps1 now does it in view, still before it closes
    /// DeskMon, so a typo in the source still leaves the widget running.
    ///
    /// No UAC prompt: DeskMon runs elevated, so the script it starts does too,
    /// and its own re-launch as administrator is skipped.
    /// </summary>
    private void ToolRebuild_Click(object sender, RoutedEventArgs e)
    {
        if (BuildScript() is not { } script)
            return;

        try
        {
            // A window of its own, so the build can be watched - it closes
            // when Build.ps1 is done and DeskMon is back, and stays open on a
            // failure so the errors can be read.
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = true,
                WorkingDirectory = System.IO.Path.GetDirectoryName(script)!,
            };
            start.Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"";
            Process.Start(start);
        }
        catch (Exception ex)
        {
            App.Log("rebuild", ex);
            _tray?.Notify("DeskMon build failed", ex.Message, warning: true);
        }
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e)
    {
        PrepareForShutdown();
        Application.Current.Shutdown();
    }

    /// <summary>
    /// The notes window refuses to close so it can be reused, so it has to be
    /// told that this time the app really is going away.
    /// </summary>
    private void PrepareForShutdown()
    {
        // First, while the notes window can still take it - see SaveTypedSessionNote.
        SaveTypedSessionNote();
        _notePrompt?.Close();

        if (_notes is not null)
        {
            _notes.SaveForExit();
            _notes.AllowClose();
        }

        _pictures?.AllowClose();
        _hardware?.AllowClose();
        _versions?.AllowClose();
        _sessionsWindow?.AllowClose();
        _settingsWindow?.AllowClose();
        _achievementsWindow?.AllowClose();
        _toast?.Close();
        _overlay?.AllowClose();
    }

    // --- Idle handling ----------------------------------------------------

    // Why nobody can see the screen, each on its own: with one flag, waking a
    // PC that locks on sleep cleared the pause with the lock screen still up.
    // Only the UI thread touches these - see UpdatePaused.
    private bool _locked, _disconnected, _asleep;

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock: UpdatePaused(() => _locked = true); break;
            case SessionSwitchReason.SessionUnlock: UpdatePaused(() => _locked = false); break;
            case SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect:
                UpdatePaused(() => _disconnected = true);
                break;
            case SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect:
                UpdatePaused(() => _disconnected = false);
                break;
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) UpdatePaused(() => _asleep = true);
        if (e.Mode == PowerModes.Resume) UpdatePaused(() => _asleep = false);
    }

    /// <summary>
    /// Stops or restarts polling after <paramref name="change"/>. Pausing also
    /// marks the CPU-time baseline stale, because nothing samples those
    /// counters while paused - see the prime in <see cref="OnTick"/>.
    /// </summary>
    private void UpdatePaused(Action change)
    {
        // All of it through the dispatcher: SystemEvents may call from a
        // thread of its own, and the flags are read by the tick on the UI
        // thread with no barrier - as is the drift's clock.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            change();

            bool paused = _locked || _disconnected || _asleep;
            if (paused)
            {
                _needsPrime = true;

                // Stopped here because the tick stops with the pause, and
                // these timers only hear from it: they went on pinging and
                // sampling all through a locked PC. The next tick starts them.
                _ping.Run(null);
                _router.Run(null);
                _busyWatch.Run(0);
            }

            _paused = paused;
            UpdateDrift();
        }));
    }

    /// <summary>
    /// The background moves only while someone can see it move. Every step
    /// redraws the whole see-through widget, and it went on stepping ten
    /// times a second while the widget was hidden from the tray, or the PC
    /// was locked or asleep - as well as over a game, where it already stopped.
    /// Nor with the picture set to 0: every step redrew nothing to see.
    /// </summary>
    private void UpdateDrift()
        => _backdrop.Drifting = !_inGame && !_userHidden && !_paused && _settings.WidgetBackdrop > 0;

    private void OnClosed(object? sender, EventArgs e)
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;   // static event: would keep the closed window alive
        _closed = true;   // a sensor reopen still under way disposes what it opened - see ReopenSensorsAsync
        _timer.Stop();
        _relayout.Stop();
        _displayRefit.Stop();
        _gpuSettle.Stop();
        if (_adapterNotifications != IntPtr.Zero)
        {
            UnregisterDeviceNotification(_adapterNotifications);
            _adapterNotifications = IntPtr.Zero;
        }
        _overlayTimer.Stop();
        _clockTimer.Stop();
        _heldNotes.Stop();

        if (!_restarting)
        {
            _settings.Left = Left;
            _settings.Top = Top;
            _settings.Save();
        }

        StopTrackingGame(refresh: false);   // also kills the PresentMon child process

        // A session normally ends when the game does, so one still open here is
        // one DeskMon is walking out on - quitting the widget, or reloading
        // settings, mid-game. It is written anyway, because this is the only
        // chance to write it at all and losing the evening would be worse, but
        // the line says so: nothing measured it after this point.
        FinishSession("cut short, DeskMon closed");

        // For a close that didn't come through PrepareForShutdown - Windows
        // logging off. A no-op when it did.
        SaveTypedSessionNote();
        _notePrompt?.Close();

        if (_notes is not null)
        {
            _notes.SaveForExit();
            _notes.AllowClose();
            _notes.Close();
        }

        if (_pictures is not null)
        {
            _pictures.AllowClose();
            _pictures.Close();
        }

        if (_hardware is not null)
        {
            _hardware.AllowClose();
            _hardware.Close();
        }

        if (_versions is not null)
        {
            _versions.AllowClose();
            _versions.Close();
        }

        if (_achievementsWindow is not null)
        {
            _achievementsWindow.AllowClose();
            _achievementsWindow.Close();
        }
        _toast?.Close();

        if (_sessionsWindow is not null)
        {
            _sessionsWindow.AllowClose();
            _sessionsWindow.Close();
        }

        // Last of the windows: closing it flushes any edit still waiting on its
        // save timer, and that write must not race the one below.
        if (_settingsWindow is not null)
        {
            _settingsWindow.AllowClose();
            _settingsWindow.Close();
        }

        if (_overlay is not null)
        {
            _overlay.AllowClose();
            _overlay.Close();
        }

        _screenshotHotkey?.Dispose();   // give the key combinations back to Windows
        _overlayHotkey?.Dispose();
        _tray?.Dispose();   // otherwise the icon lingers in the tray
        _fps.Dispose();
        _ping.Dispose();
        _router.Dispose();
        _busyWatch.Dispose();
        _updateTimer.Stop();
        _updateSoon.Stop();
        _hub?.Dispose();
    }

    private static FontFamily SafeFont(string name)
    {
        try { return new FontFamily(name); }
        catch { return new FontFamily("Consolas"); }
    }

    /// <summary>
    /// The text size, kept to what WPF takes. 0, a negative or NaN made
    /// setting FontSize throw - and in the constructor, before the tray icon
    /// existed, that left DeskMon running with no window, holding the
    /// single-instance lock, so no later start could show one either.
    /// </summary>
    private double SafeFontSize()
        => double.IsFinite(_settings.FontSize) ? Math.Clamp(_settings.FontSize, 6, 48) : 13;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;

    // For RefreshSizeLimit: the message WPF learns the window's size limits
    // from, and the screen metrics Windows itself fills it with.
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int SM_CXMINTRACK = 34;
    private const int SM_CYMINTRACK = 35;
    private const int SM_CXMAXTRACK = 59;
    private const int SM_CYMAXTRACK = 60;
    private const int SM_CXMAXIMIZED = 61;
    private const int SM_CYMAXIMIZED = 62;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT Reserved;
        public POINT MaxSize;
        public POINT MaxPosition;
        public POINT MinTrackSize;
        public POINT MaxTrackSize;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref MINMAXINFO lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);
}
