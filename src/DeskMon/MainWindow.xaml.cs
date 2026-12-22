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

    /// <summary>The inner line and corner brackets over the widget's border; see Ui/WidgetEdge.</summary>
    private readonly Ui.WidgetEdge _edge;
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

        // After the backdrop, which has just wrapped the content in a Grid of
        // layers: the edge goes on top of both, so the picture can't cover it.
        _edge = new Ui.WidgetEdge(Panel, _theme);
        if (Panel.Child is System.Windows.Controls.Grid layers)
            layers.Children.Add(_edge);

        Panel.Background = _theme.Background;
        // Shaded from the theme's border colour, lit along the top - see WidgetEdge.Outline.
        Panel.BorderBrush = Ui.WidgetEdge.Outline(_theme.Border);
        _theme.Dress(Panel);
        ApplyOpacity();
        Topmost = _settings.AlwaysOnTop;
        FontSize = SafeFontSize();
        FontFamily = SafeFont(_settings.FontFamily);

        // The menu's ticks are set as it opens - see WidgetMenu_Opened.
        Panel.ToolTip = _baseTooltip;

        // The number alone on the chip: "(Developer mode)" after it made the
        // chip three times as wide and the toolbar crowded. Developer mode is
        // said in the chip's card instead, and on the BUILD button below -
        // the one thing that mode adds - so a widget that runs the source
        // tree as administrator is still never mistaken for a normal install.
        VersionText.Text = "v" + Changelog.Current;
        VersionChip.ToolTip = _settings.DeveloperRebuild
            ? $"DeskMon {Changelog.Current} - Developer mode\nClick to see what changed."
            : $"DeskMon {Changelog.Current}\nClick to see what changed.";
        ApplyVersionStyle();
        ApplyToolbarTheme();   // once here, then only on a settings change

        _clockTimer.Tick += (_, _) => UpdateClock();
        UpdateClock();
        _clockTimer.Start();

        // Only for working on DeskMon itself - see AppSettings.DeveloperRebuild.
        if (BuildScript() is { } script)
        {
            ToolRebuild.Visibility = Visibility.Visible;
            ToolRebuild.ToolTip = $"Developer mode\nRebuild DeskMon from the source and restart it\n{script}";
        }

        BuildRows();
        RowsHost.ItemsSource = _visibleItems;

        // After BuildRows, so the strip can find the rows it copies. Not
        // saved again: this is only putting back what settings.json says.
        if (_settings.CompactMode)
            SetCompact(true, save: false);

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
        // A lambda, as SetCompact's save flag has no place in the event.
        _tray.SetCompact += on => SetCompact(on);
        _tray.IsCompact = () => _compact;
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
    /// <param name="keepSize">
    /// Lays the rows out again without re-fitting the window - for a section
    /// dragged to a new place, which changes the order but never the size.
    /// The re-fit costs up to a fifth of a second; once per swap, it made the
    /// columns stall mid-drag.
    /// </param>
    private void RefreshVisibleItems(bool refit = false, bool keepSize = false)
    {
        // Remembered so ApplySettings can tell whether the list needs redoing.
        _visibilityApplied = VisibilitySettings();

        var wanted = new List<object>(_allItems.Count);
        var spares = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var folded = new HashSet<object>(ReferenceEqualityComparer.Instance);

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
                // Here, as the rows actually leave or return, rather than on
                // the click: a fold reaches this after its rows have faded.
                section.SetFoldedMark(section.IsCollapsed);
                isFirstSection = false;
                wanted.Add(section);   // headings always stay, so a folded
                continue;              // section can be unfolded again
            }

            // Kept in the list, hidden and taking no room, rather than taken
            // out: the rows share their label and peak widths across the
            // panel, and removing a section's rows moved every other row -
            // see SectionsPanel.IsFoldedAway. Side by side, the column still
            // narrows to its heading, eased there - see AnimateNextWidthChange.
            if (entry.Section is { IsCollapsed: true })
            {
                folded.Add(entry.Item);
                wanted.Add(entry.Item);
                continue;
            }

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

        // Folded rows stop announcing changes, and come back with a full
        // refresh - before the list changes below, so an unfolded row is
        // already up to date when it is shown. Every row, every time: a row
        // leaving a folded section any other way (a layout without that
        // section, a game ending) must not stay quiet.
        SetQuiet(folded);

        // By reference, as _spareItems is: two rows can be equal in every value.
        bool same = wanted.Count == _visibleItems.Count && _spareItems.SetEquals(spares)
                    && _foldedItems.SetEquals(folded);
        for (int i = 0; same && i < wanted.Count; i++)
            same = ReferenceEquals(wanted[i], _visibleItems[i]);

        if (!same)
        {
            // Changed in place - only the rows that come or go - rather than
            // cleared and refilled. A refill remade every row's template,
            // the headings' too, so a heading's fold arrow was drawn fresh
            // in its new direction and never got to turn; it also made the
            // whole panel again for one section's rows.
            var keep = new HashSet<object>(wanted, ReferenceEqualityComparer.Instance);
            for (int i = _visibleItems.Count - 1; i >= 0; i--)
                if (!keep.Contains(_visibleItems[i]))
                    _visibleItems.RemoveAt(i);

            for (int i = 0; i < wanted.Count; i++)
            {
                if (i < _visibleItems.Count && ReferenceEquals(_visibleItems[i], wanted[i]))
                    continue;

                // Further down already (a section dragged past another) is
                // moved up; not in the list yet is put in.
                int at = -1;
                for (int j = i + 1; j < _visibleItems.Count; j++)
                    if (ReferenceEquals(_visibleItems[j], wanted[i])) { at = j; break; }

                if (at >= 0)
                    _visibleItems.Move(at, i);
                else
                    _visibleItems.Insert(i, wanted[i]);
            }

            _spareItems.Clear();
            _spareItems.UnionWith(spares);
            _foldedItems.Clear();
            _foldedItems.UnionWith(folded);

            // A row can turn spare or folded away or back without the list itself changing
            // - side by side, folding keeps the rows as spares - and the panel
            // only re-measures by itself for a change to its children.
            _sectionsPanel?.InvalidateMeasure();

            // The headings are measured afresh too. A folded heading shows its
            // N/A, and once unfolded the template inside measured smaller
            // again, but the container round it kept the folded height - WPF
            // never passed the change up - so the rows came back under a gap
            // the size of the N/A. A handful of headings, so it costs nothing.
            foreach (var item in wanted)
                if (item is SectionRow
                    && RowsHost.ItemContainerGenerator.ContainerFromItem(item) is UIElement heading)
                    heading.InvalidateMeasure();
        }

        // Laid out at once either way: a drag reads the new places straight
        // after, to see whether to swap again.
        if (keepSize && !refit)
        {
            if (!same)
                RowsHost.UpdateLayout();
        }
        else if (!same || refit)
            ResizeToContent();
    }

    /// <summary>
    /// Folded rows in the list only to hold their column's width - see
    /// <see cref="SectionsPanel.IsSpare"/>. Compared by reference: two rows
    /// can be equal in every value they show.
    /// </summary>
    private readonly HashSet<object> _spareItems = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The rows of folded sections, in the list but hidden and taking no
    /// room - see <see cref="SectionsPanel.IsFoldedAway"/>. By reference, as above.
    /// </summary>
    private readonly HashSet<object> _foldedItems = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Quiets the rows in <paramref name="quiet"/> and wakes every other one -
    /// see MetricRow.SetQuiet. Only the rows whose state changes do anything.
    /// In compact mode every row stays quiet, whatever the list: none is on
    /// screen, and a refresh while compact (a game starting) must not wake
    /// them - see SetCompact.
    /// </summary>
    private void SetQuiet(HashSet<object> quiet)
    {
        foreach (var entry in _allItems)
        {
            bool hush = _compact || quiet.Contains(entry.Item);
            if (entry.Item is MetricRow metric)
                metric.SetQuiet(hush);
            else if (entry.Item is DetailRow detail)
                detail.SetQuiet(hush);
        }
    }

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
        // Compact too: with the sections hidden the measure below would pin
        // the full widget to the strip's width, and it would come back
        // clipped. Leaving compact mode measures it then - see SetCompact.
        if (Horizontal || _compact)
        {
            RefreshVisibleItems(refit: true);
            return;
        }

        // Draw everything, including what is folded away and the game-only
        // rows, purely to find out how wide the worst case is.
        // The folded set too: rows in it are measured as taking no width,
        // which is the opposite of what this measure is for.
        _visibleItems.Clear();
        _foldedItems.Clear();
        // Woken too: a quiet row still shows what it had when it was folded -
        // nothing at all for a section folded since start - and would be
        // measured narrower than it will be once opened.
        SetQuiet(_foldedItems);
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

    /// <summary>
    /// Draws the widget's right edge <paramref name="offset"/> from where it
    /// is laid out, while the columns slide after a fold - see
    /// SectionsPanel.EdgeMoved. The frame is clipped to it, with the same
    /// rounded corners, and the clock moves with it. Drawing only: re-fitting
    /// the window on every frame costs a fifth of a second a time. 0 puts the
    /// frame and the clock back.
    /// </summary>
    /// <param name="stripWidth">
    /// The width the strip of sections is arranged at. The frame's own width
    /// is not used: this is called from inside the layout pass, where the
    /// frame still has its old width until its children are arranged - and
    /// the pass that shrinks the window drew the clock a whole slide too far
    /// left, over the buttons, when worked out from it.
    /// </param>
    private void ShowEdge(double offset, double stripWidth)
    {
        double chrome = Panel.Padding.Left + Panel.Padding.Right
                        + Panel.BorderThickness.Left + Panel.BorderThickness.Right;
        double laidOut = stripWidth + chrome;

        // Never narrower than the toolbar needs. The offset follows the strip
        // of sections, but with two or three folded the strip is narrower than
        // the buttons and the clock together, and the window stops there - the
        // clock moved by the strip's offset slid in over the buttons.
        var toolbar = (FrameworkElement)ToolbarRight.Parent;
        double width = Math.Max(toolbar.DesiredSize.Width + chrome, laidOut + offset);

        if (Math.Abs(offset) < 0.5 || width >= laidOut - 0.5)
        {
            // Back where it is laid out, or held at the toolbar's width.
            if (Panel.Clip is not null)
                Panel.Clip = null;
            _edgeShift.X = 0;
            return;
        }

        // Tall enough for any height the window has in this pass; the corners
        // at the bottom are the frame's own. The frame's own radius too, the
        // CornerRadius setting: a fixed 10 changed the right-hand corners'
        // shape for the length of every slide on any other setting.
        double corner = Panel.CornerRadius.TopRight;
        Panel.Clip = new RectangleGeometry(new Rect(0, 0, width, Math.Max(Panel.ActualHeight, Panel.DesiredSize.Height)), corner, corner);

        if (ToolbarRight.RenderTransform != _edgeShift)
            ToolbarRight.RenderTransform = _edgeShift;
        _edgeShift.X = width - laidOut;
    }

    /// <summary>The clock's shift while the right edge slides - see ShowEdge.</summary>
    private readonly TranslateTransform _edgeShift = new();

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
        {
            _sectionsPanel.IsSpare = item => item is not null && _spareItems.Contains(item);
            _sectionsPanel.IsFoldedAway = item => item is not null && _foldedItems.Contains(item);
            // Re-fitted once the columns have slid home: the strip lets go of
            // its held width then, and the position check (a wider strip must
            // stay on screen) only runs in ResizeToContent. The edge is put
            // back after, with the window already at its new size, so the
            // clock doesn't jump back for a frame first.
            // Unhooked first: Loaded comes again whenever the panel is put
            // back in the tree, and each extra hook would add another full
            // re-fit to every slide.
            _sectionsPanel.WidthsSettled -= SectionsPanel_WidthsSettled;
            _sectionsPanel.WidthsSettled += SectionsPanel_WidthsSettled;
            _sectionsPanel.EdgeMoved -= ShowEdge;
            _sectionsPanel.EdgeMoved += ShowEdge;
        }
        ApplyLayoutMode();
    }

    /// <summary>
    /// A named handler rather than a lambda, so SectionsPanel_Loaded can unhook it.
    ///
    /// Not mid-drag: each swap's slide ending re-fitted the window there and
    /// then, a fifth of a second the next swap's slide stalled behind. Done
    /// once instead, when the section is let go - see EndSectionDrag.
    /// </summary>
    private void SectionsPanel_WidthsSettled(object? sender, EventArgs e)
    {
        if (_draggingSection)
        {
            _refitAfterDrag = true;
            return;
        }
        _refitAfterDrag = false;   // this is the re-fit the drag held back, if one was
        ResizeToContent();
    }

    /// <summary>A re-fit put off until the section being dragged is let go.</summary>
    private bool _refitAfterDrag;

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
            // Not in compact mode: a list left unfolded is hidden with the
            // rest, and was still read every tick. The first tick after
            // leaving reads it again, as after unfolding.
            hub.MemoryListsShown = !_userHidden && !_compact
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

                    // The overlay's CPU and GPU from this read rather than a
                    // read of its own - see FpsOverlayWindow.SetLoads.
                    _overlay?.SetLoads(snapshot.CpuLoad, snapshot.GpuLoad);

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

                // After the rows, as the strip copies what they now show.
                UpdateCompact();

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
        // Not while compact: the columns are hidden, but NeededWidth still
        // holds the full strip's width, far past the compact window - so this
        // took them for not fitting and remade the rows every 10 s. Leaving
        // compact mode re-fits them anyway (SetCompact).
        if (_compact)
            return;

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
