using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskMon.Hardware;
using DeskMon.Sensors;
using DeskMon.Ui;

namespace DeskMon;

/// <summary>
/// What the machine is made of, as opposed to what it is doing. Gathered
/// again each time the window is opened, so a driver installed since the
/// last look (and NVIDIA's answer about it) is not left stale until a restart.
///
/// One row per item - the CPU, the card, a drive - with its main check as a
/// word or two at the right, the smaller ones as short words in its grey
/// detail line, and a tinted note under it only when something is wrong. It
/// used to give every check a full green sentence of its own, which made a
/// healthy PC the longest and hardest to read.
/// </summary>
public partial class HardwareWindow : PanelWindow
{
    private readonly AppSettings _settings;
    private readonly UiTheme _theme;
    private readonly List<InfoRow> _rows = new();

    private bool _allowClose;

    /// <summary>
    /// Bumped by every load. Closing and reopening while NVIDIA is still being
    /// asked starts a second load; without this the first one could finish
    /// last and put its older rows back over the newer ones.
    /// </summary>
    private int _loadGeneration;
    private string? _cpuName, _gpuName;

    public HardwareWindow(AppSettings settings, UiTheme theme)
    {
        _settings = settings;
        _theme = theme;

        InitializeComponent();
        new Banner(Panel, height: 210).Show(Notes.GameArt.Motif.Chip);
        ApplyTheme();
        // The rows keep the colours they were made with; they are made again
        // each time the window opens.
        _theme.Changed += ApplyTheme;
        // The height too, now that the window keeps one size rather than
        // fitting its rows - as the other windows remember theirs.
        RestorePlacement(_settings.HardwareLeft, _settings.HardwareTop,
                         _settings.HardwareWidth, _settings.HardwareHeight);

        Topmost = _settings.NotesAlwaysOnTop;
        DimDuringGames(_settings, () => _settings.HardwareOpacity);
        Rows.ItemsSource = _rows;

        // A row with something to do on it - the stability count's "start
        // counting from now" - gets its own menu. Handled here, once, rather
        // than in the row template, since only those rows ever have one.
        Rows.MouseRightButtonUp += Rows_MouseRightButtonUp;

        Closing += OnClosing;

        // The rows put out before it hides: Windows shows the last frame again
        // the instant it reopens, which would flash the old rows up before
        // the loading screen. Blank instead, and the spinner comes in from there.
        // The spinner stopped too: closed mid-load, it would turn on behind a
        // hidden window until the load ended, or for good if WMI hangs.
        Hiding += () =>
        {
            StopDots();
            RowsScroller.Visibility = Visibility.Hidden;
        };

        // Reopened within the hide's short wait, it was never hidden, so no
        // fresh load comes (see MainWindow.ShowHardwareAsync): the rows back as they
        // were, or the window would stay blank. A real open puts the loading
        // screen up straight after this, before anything is drawn.
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && Loading.Visibility != Visibility.Visible)
                RowsScroller.Visibility = Visibility.Visible;
        };

        LocationChanged += (_, _) =>
        {
            FitToScreen();   // dragged lower down the screen: shorter, and the rows scroll
            QueuePlacementSave();
        };
        SizeChanged += (_, _) => QueuePlacementSave();
        SourceInitialized += (_, _) => FitToScreen();
    }

    /// <summary>
    /// Caps the window at the bottom of the screen it is on, so it grows to
    /// fit its rows only as far as there is room and the rest scrolls.
    ///
    /// The screen it is on, not the main one: on a second monitor of another
    /// size, the main screen's height would be the wrong limit. Its work area,
    /// so the taskbar isn't covered. Converted from pixels, which is what
    /// Windows measures screens in, to the units WPF lays out in.
    /// </summary>
    private void FitToScreen()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || PresentationSource.FromVisual(this)?.CompositionTarget is not { } target)
            return;

        var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        double bottom = target.TransformFromDevice.Transform(new Point(0, area.Bottom)).Y;

        // A small gap above the edge, so the rounded corners and border show.
        MaxHeight = Math.Max(MinHeight, bottom - Top - 8);
    }

    /// <summary>
    /// Fills the window. The sensor library already knows the CPU and the exact
    /// graphics card the temperatures come from, so those are passed in rather
    /// than looked up again. The rest is collected off the UI thread, because
    /// the memory query goes through WMI.
    /// </summary>
    /// <summary>
    /// <see cref="LoadCoreAsync"/> with nothing let out. Its callers start it
    /// and move on (the stability line's menu, the widget's toggle), so an
    /// error in drawing the rows went nowhere until a garbage collection
    /// happened to report it as an "unobserved task" - long after, if at all.
    /// </summary>
    /// <param name="askWindowsUpdate">Windows Update asked online now, for someone who pressed Refresh all to find out - see WindowsAsync.</param>
    public async Task LoadAsync(string? cpuName, string? gpuName, bool askWindowsUpdate = false)
    {
        // The number LoadCoreAsync is about to give this load.
        int generation = _loadGeneration + 1;
        try
        {
            await LoadCoreAsync(cpuName, gpuName, askWindowsUpdate);
        }
        catch (Exception ex)
        {
            App.Log("showing the hardware", ex);

            // A fault after the rows were drawn left them hidden behind the
            // spinner until the window was opened again. Taken down here -
            // unless a newer load has the loading screen up for itself.
            if (generation == _loadGeneration && Loading.Visibility == Visibility.Visible)
                ShowLoading(false);
        }
    }

    private async Task LoadCoreAsync(string? cpuName, string? gpuName, bool askWindowsUpdate)
    {
        int generation = ++_loadGeneration;

        // The loading screen every time, not last time's rows: those are a
        // reading from the past, and the window keeps its size either way.
        ShowLoading(true);

        // Kept for "start counting from now", which fills the window again.
        _cpuName = cpuName;
        _gpuName = gpuName;

        LoadingText.Text = "Reading hardware…";

        // Windows Update first, before the hardware is read: it needs nothing
        // from it, and it is by far the slowest answer (5 s or more when it
        // hasn't been asked in a while). Started here, it runs while the rest
        // is read instead of after it.
        var windowsTask = _settings.CheckDriverOnline ? UpdateCheck.WindowsAsync(askWindowsUpdate) : null;

        SystemInfo info;
        IReadOnlyList<Prerequisites.Missing> missing;
        try
        {
            // Side by side: neither needs the other, so the wait is the slower one's.
            var infoTask = Task.Run(() => SystemInfo.Collect(cpuName, gpuName, _settings.StabilityCountedFrom));
            var missingTask = Task.Run(() => Prerequisites.Check(_settings));
            info = await infoTask;
            missing = await missingTask;
        }
        catch (Exception ex)
        {
            // A WMI fault or the like: said in place of the rows. Left to
            // throw, the loading screen stayed up for good with nothing to
            // say why - the only way out was closing the window.
            App.Log("reading the hardware", ex);
            if (generation != _loadGeneration)
                return;
            _rows.Clear();
            _rows.Add(NoteRow(new SystemInfo.Check($"Couldn't read the hardware: {ex.Message}", SystemInfo.Condition.Bad),
                              underItem: false, copy: true));
            Rows.Items.Refresh();
            ShowLoading(false);
            return;
        }
        if (generation != _loadGeneration)
            return;

        _rows.Clear();

        // --- Summary -------------------------------------------------------
        // The whole machine in three lines and one verdict, above the groups:
        // the window was a long list that had to be read to the end to know
        // whether anything in it was wrong. Its verdict is counted from the
        // rows below (see RefreshSummary), so it can't disagree with them.
        string? memorySize = info.MemoryTotal?.Split(" in ")[0];
        var (osShort, _) = SplitFirst(info.OperatingSystem);
        _summaryTitle = Environment.MachineName;
        _summarySpec = Words(ShortChip(info.Cpu), ShortChip(info.Gpu), memorySize is null ? null : $"{memorySize} RAM");
        _summaryOs = Words(osShort, info.UpSince is null ? null : $"up since {info.UpSince}");
        _rows.Add(new InfoRow(RowKind.Summary, _theme, _settings));

        // --- Processor & graphics ------------------------------------------
        AddGroup("PROCESSOR & GRAPHICS", GroupIcons.Chip);

        // The hardware-error count is the CPU's status - the one check that
        // says whether it is stable; the power plan and Intel's microcode
        // fix go into the detail line. A separate brand list per kind of
        // row: the motherboard string can name a chipset vendor ("AMD B650")
        // that is not who made the board.
        var cpuMain = info.CpuChecks.FirstOrDefault(IsErrorCount);
        var cpuRest = info.CpuChecks.Where(c => c != cpuMain).ToList();
        AddItem(Item("CPU", ShortChip(info.Cpu), info.Cpu, BrandLogos.ForChip(info.Cpu),
                     detail: Words(info.CpuDetail, cpuRest.Select(c => c.ShortText)),
                     full: Lines(info.CpuDetail, cpuRest.Select(c => c.Text)))
                    .WithStatus(cpuMain),
                info.CpuChecks);

        // The driver verdict is the card's status. NVIDIA's (or AMD's)
        // answer comes in afterwards, so the row says "Checking…" until then:
        // a slow network must not hold up the rest of the window. Without a
        // driver version there is nothing to compare, so no asking.
        string? driverMaker = info.Gpu is null || info.GpuDriverVersion is null ? null
            : UpdateCheck.IsNvidia(info.Gpu) ? "NVIDIA"
            : UpdateCheck.IsCurrentRadeon(info.Gpu) ? "AMD"
            : null;
        bool askDriver = _settings.CheckDriverOnline && driverMaker is not null;

        // Only with the online check on: off, nothing was going to be
        // asked, and "blocked" would be beside the point.
        var driverOffline = askDriver ? null
            : _settings.CheckDriverOnline && info.Gpu is not null && UpdateCheck.BlockedMaker(info.Gpu) is { } blockedGpu
            ? UpdateCheck.Blocked("Driver", blockedGpu, info.GpuDriverDate)
            : UpdateCheck.Age("Driver", info.GpuDriverDate);

        var gpu = Item("GPU", ShortChip(info.Gpu), info.Gpu, BrandLogos.ForChip(info.Gpu),
                       detail: Words(info.GpuDetail, info.GpuLink?.ShortText),
                       full: Lines(info.GpuDetail, info.GpuLink?.Text));
        gpu = askDriver ? gpu.WithStatus(Checking($"Checking {driverMaker} for a newer driver…"))
                        : gpu.WithStatus(ToCheck(driverOffline));
        AddItem(gpu, new[] { info.GpuLink, ToCheck(driverOffline) });
        var driverItem = askDriver ? gpu : null;

        // Each screen (or matching set of screens) with its refresh rate as
        // the status - the one setting that is commonly left wrong.
        bool firstDisplay = true;
        foreach (var display in info.Displays)
        {
            var (name, rest) = SplitFirst(display.Text);
            AddItem(Item(firstDisplay ? "Display" : string.Empty, name, null, BrandLogos.ForDisplay(display.Text),
                         detail: rest, full: Lines(rest))
                        .WithStatus(display.Refresh),
                    new[] { display.Refresh });
            firstDisplay = false;
        }

        // --- Memory & storage ----------------------------------------------
        AddGroup("MEMORY & STORAGE", GroupIcons.Storage);
        AddMemory(info);

        // A drive's health is its status: the one line in this window that
        // can mean "back up now".
        bool firstDrive = true;
        foreach (var drive in info.Drives)
        {
            var (name, rest) = SplitFirst(drive.Text);
            var health = DriveStatus(drive);
            AddItem(Item(firstDrive ? "Storage" : string.Empty, name, null, BrandLogos.ForStorage(drive.Text),
                         detail: Words(rest, HealthExtras(drive.Health)),
                         full: Lines(rest, drive.Space),
                         usage: drive.SpaceUsed, usageText: drive.Space)
                        .WithStatus(health),
                    new[] { health });
            firstDrive = false;
        }

        // --- Board & Windows -----------------------------------------------
        AddGroup("BOARD & WINDOWS", GroupIcons.Board);

        // The board by its product alone when its maker's logo is there to
        // say who made it - "ASUSTeK COMPUTER INC." before every name was
        // the longest part of the row. The BIOS rides along in the detail.
        var boardLogo = BrandLogos.ForBoard(info.Motherboard);
        string? boardName = boardLogo is not null && info.BoardProduct is not null ? info.BoardProduct : info.Motherboard;
        string? biosWords = info.BiosVersion is null ? info.Bios
            : info.BiosDate is { } biosDate ? $"BIOS {info.BiosVersion}  ·  {biosDate:yyyy-MM-dd}"
            : $"BIOS {info.BiosVersion}";

        // The system's name only when it says something the board doesn't: a
        // laptop's or a prebuilt's model. A shop's own name ("Inet_AB") or the
        // board's product again is noise - kept for Copy all the same.
        bool showSystem = info.SystemModel is { } system
                          && !system.Contains('_')
                          && (info.BoardProduct is null || !system.Contains(info.BoardProduct, StringComparison.OrdinalIgnoreCase));

        // ASUS's answer the same way as NVIDIA's: "Checking…" now, the
        // verdict when it comes. Other board makers can't be asked - see UpdateCheck.
        bool askBios = _settings.CheckDriverOnline && info.BoardVendor is not null && info.BoardProduct is not null
                       && info.BiosVersion is not null && UpdateCheck.IsAsus(info.BoardVendor);
        var biosOffline = askBios ? null
            : _settings.CheckDriverOnline && info.BoardVendor is not null && UpdateCheck.BlockedMaker(info.BoardVendor) is { } blockedBoard
            ? UpdateCheck.Blocked("BIOS", blockedBoard, info.BiosDate)
            : UpdateCheck.Age("BIOS", info.BiosDate);

        var board = Item("Board", boardName, info.Motherboard, boardLogo,
                         detail: Words(biosWords),
                         full: Lines(info.Bios is null ? null : $"BIOS {info.Bios}", showSystem ? null : info.SystemModel is { } hidden ? $"System {hidden}" : null));
        board = askBios ? board.WithStatus(Checking("Checking ASUS for a newer BIOS…"))
                        : board.WithStatus(ToCheck(biosOffline));
        AddItem(board, new[] { ToCheck(biosOffline) });
        var biosItem = askBios ? board : null;

        if (showSystem)
            AddItem(Item("System", info.SystemModel, null, BrandLogos.ForBoard(info.SystemModel), detail: null, full: Lines()),
                    Array.Empty<SystemInfo.Check>());

        // The chipset software under the board it drives, checked the way the
        // GPU driver is: AMD asked online, Intel judged by age since its site
        // turns DeskMon away. Without the maker's package there is no row -
        // Windows' own chipset drivers have no version to compare.
        bool askChipset = _settings.CheckDriverOnline && info.ChipsetVersion is not null
                          && info.ChipsetName!.StartsWith("AMD", StringComparison.OrdinalIgnoreCase);
        InfoRow? chipsetItem = null;
        if (info.ChipsetName is not null)
        {
            var chipsetOffline = askChipset ? null
                : _settings.CheckDriverOnline && UpdateCheck.BlockedMaker(info.ChipsetName) is { } blockedChipset
                ? UpdateCheck.Blocked("Chipset driver", blockedChipset, info.ChipsetDate)
                : UpdateCheck.Age("Chipset driver", info.ChipsetDate);

            var chipset = Item("Chipset", info.ChipsetName, null, BrandLogos.ForChip(info.ChipsetName),
                               detail: Words(info.ChipsetVersion, info.ChipsetDate is { } installed ? $"installed {installed:yyyy-MM-dd}" : null),
                               full: Lines(info.ChipsetVersion is null ? null : $"Version {info.ChipsetVersion}",
                                           info.ChipsetDate is { } on ? $"Installed {on:yyyy-MM-dd}" : null));
            chipset = askChipset ? chipset.WithStatus(Checking("Checking AMD for a newer chipset driver…"))
                                 : chipset.WithStatus(ToCheck(chipsetOffline));
            AddItem(chipset, new[] { ToCheck(chipsetOffline) });
            chipsetItem = askChipset ? chipset : null;
        }

        // Windows Update's answer is its status, asked behind the same
        // setting - it asks Microsoft's servers. The crash count goes into
        // the detail while it is clean, and becomes a note when it isn't;
        // both the row and the note keep the right-click menu.
        var (osName, osRest) = SplitFirst(info.OperatingSystem);
        var stability = info.Stability;
        bool stabilityNote = stability is { Level: >= SystemInfo.Condition.Warning };
        var windows = Item("Windows", osName, info.OperatingSystem, osName is null ? null : BrandLogos.Windows,
                           detail: Words(osRest, info.UpSince is null ? null : $"up since {info.UpSince}",
                                         stability is not null && !stabilityNote ? stability.ShortText : null),
                           full: Lines(info.UpSince is null ? null : $"Up since {info.UpSince}", stability?.Text));
        windows = (windowsTask is not null ? windows.WithStatus(Checking("Asking Windows Update for waiting updates…")) : windows)
                  .WithStabilityMenu(stability is not null);
        _rows.Add(windows);
        if (stabilityNote)
            _rows.Add(NoteRow(stability!, underItem: true).WithStabilityMenu(true));
        var windowsItem = windowsTask is not null ? windows : null;

        // --- Gaming --------------------------------------------------------
        // Windows settings that change how games run, and the two that
        // decide whether some start at all: a two-column list of ticks, so
        // they read as a checklist rather than as facts about Windows.
        if (info.GamingChecks.Count > 0)
        {
            AddGroup("GAMING", GroupIcons.Gaming);
            _rows.Add(TogglesRow(info.GamingChecks, info.AntiCheat));
            foreach (var check in info.GamingChecks.Where(c => c.Level >= SystemInfo.Condition.Warning))
                _rows.Add(NoteRow(check, underItem: true));
        }

        // --- Network -------------------------------------------------------
        // The link check of each adapter in use replaces its speed in the
        // detail ("linked at 1 Gbit/s" says the same and more). The ping
        // test is the first connected adapter's status, filled in when it is
        // done, behind the same setting: it sends pings out to the internet.
        // A disconnected adapter is greyed: listed, but plainly not in use.
        string pingHost = string.IsNullOrWhiteSpace(_settings.PingHost) ? NetworkCheck.DefaultHost : _settings.PingHost.Trim();
        InfoRow? pingItem = null;
        bool firstAdapter = true;
        int link = 0;
        foreach (var adapter in info.NetworkAdapters)
        {
            // Inside the loop, so a PC with no adapter found gets no empty heading.
            if (firstAdapter)
                AddGroup("NETWORK", GroupIcons.Network);

            var (name, rest) = SplitFirst(adapter.Description);
            var linkCheck = adapter.Connected && link < info.NetworkChecks.Count ? info.NetworkChecks[link++] : null;
            bool pingHere = adapter.Connected && pingItem is null && _settings.CheckDriverOnline;

            var row = Item(firstAdapter ? "Network" : string.Empty, name, null, BrandLogos.ForNetwork(adapter.Description),
                           detail: linkCheck?.ShortText ?? rest,
                           full: Lines(rest, linkCheck?.Text),
                           dim: !adapter.Connected);
            row = pingHere ? row.WithStatus(Checking($"Measuring ping to {pingHost}…")) : row.WithStatus(linkCheck);
            AddItem(row, new[] { linkCheck });
            if (pingHere)
                pingItem = row;
            firstAdapter = false;
        }

        // How far the usual game-server regions are, under the ping test and
        // behind the same setting - see NetworkCheck.Regions. Only with a
        // connection to test: without one every row would say "No answer".
        _regionRows.Clear();
        if (pingItem is not null)
        {
            bool firstRegion = true;
            foreach (var (region, _) in NetworkCheck.Regions)
            {
                // Not counted in the summary: a far region coming out slow is
                // geography, not something wrong with this PC.
                var row = Item(firstRegion ? "Regions" : string.Empty, region, null, null, detail: null, full: new List<string>(),
                               about: "Where game servers are often hosted, and how far away this one is", counted: false)
                          .WithStatus(Checking($"Measuring the way to {region}…"));
                AddItem(row, Array.Empty<SystemInfo.Check>());
                _regionRows.Add(row);
                firstRegion = false;
            }
        }

        // Here because this is the window people open to ask "what does this
        // machine have" - and on a fresh install, what it lacks is the part
        // that explains the n/a on the widget. As warning notes so it can't
        // be read as one more fact about the hardware. Copy picks these up
        // too, which is handy when asking someone for help.
        if (missing.Count > 0)
        {
            AddGroup("NEEDS INSTALLING", GroupIcons.Install, warning: true);
            foreach (var item in missing)
                _rows.Add(NoteRow(new SystemInfo.Check($"{item.Name} - {item.Effect}. Install: {item.Install}", SystemInfo.Condition.Warning),
                                  underItem: false, copy: true));
        }

        MarkGroupEnds();
        RefreshSummary();
        Rows.Items.Refresh();
        RowsScroller.ScrollToTop();

        // Both started before either is awaited, so the two run side by side
        // and the wait is the slower one's, not the two added together.
        var driverTask = driverItem is null ? null
            : driverMaker == "AMD" ? UpdateCheck.AmdDriverAsync(info.GpuDriverVersion, info.GpuDriverDate)
            : UpdateCheck.NvidiaDriverAsync(info.Gpu!, info.GpuDriverVersion, info.GpuDriverDate);
        var biosTask = biosItem is null ? null
            : UpdateCheck.AsusBiosAsync(info.BoardProduct!, info.BiosVersion, info.BiosDate);
        var chipsetTask = chipsetItem is null ? null
            : UpdateCheck.AmdChipsetAsync(info.ChipsetVersion, info.ChipsetDate);
        var pingTask = pingItem is null ? null : NetworkCheck.PingAsync(pingHost);
        var regionsTask = _regionRows.Count == 0 ? null : NetworkCheck.RegionsAsync();

        // Shown as they come, apart from the update answers below: awaited
        // after them, a test of a second or two sat on "Measuring…" for as
        // long as Windows Update took to answer.
        var networkShown = ShowNetworkAsync(pingItem, pingTask, regionsTask, generation);

        // The loading screen stays up until the online checks are in too, so
        // the window opens on every answer rather than on "Checking…" rows
        // that change under the reader. Capped, though: a slow network or a
        // Windows Update that takes its time leaves the rest unread for no
        // reason, so after MaxLoadingWait the rows show and the late answers
        // fill in as before. Not the ping test: it measures for a while, and
        // its row filling in late reads as a measurement still running.
        var pending = new List<Task>();
        if (driverTask is not null) pending.Add(driverTask);
        if (biosTask is not null) pending.Add(biosTask);
        if (chipsetTask is not null) pending.Add(chipsetTask);
        if (windowsTask is not null) pending.Add(windowsTask);

        bool allInTime = true;
        if (pending.Count > 0)
        {
            LoadingText.Text = "Checking for updates…";
            var all = Task.WhenAll(pending);
            allInTime = await Task.WhenAny(all, Task.Delay(MaxLoadingWait)) == all;
            if (generation != _loadGeneration)
                return;
        }
        if (!allInTime)
            ShowLoading(false);

        if (driverTask is not null)
            SetStatus(driverItem!, ToCheck(await driverTask), generation);
        if (biosTask is not null)
            SetStatus(biosItem!, ToCheck(await biosTask), generation);
        if (chipsetTask is not null)
            SetStatus(chipsetItem!, ToCheck(await chipsetTask), generation);
        // Last: it is the slowest of these by far.
        if (windowsTask is not null)
            SetStatus(windowsItem!, ToCheck(await windowsTask), generation);

        // Every update answer already in its row, so the rows appear finished
        // - all but the ping, which fills in after.
        if (allInTime && generation == _loadGeneration)
            ShowLoading(false);

        await networkShown;
    }

    /// <summary>The ping test's and the regions' answers into their rows, on the UI thread, whatever else is still being waited for.</summary>
    private async Task ShowNetworkAsync(InfoRow? pingItem, Task<SystemInfo.Check>? pingTask,
                                        Task<IReadOnlyList<SystemInfo.Check>>? regionsTask, int generation)
    {
        if (pingTask is not null)
            SetStatus(pingItem!, await pingTask, generation, pingAgain: true);
        if (regionsTask is not null)
            ShowRegions(await regionsTask, generation);
    }

    /// <summary>The region rows, in NetworkCheck.Regions' order, as they now stand - SetStatus swaps in a copy.</summary>
    private readonly List<InfoRow> _regionRows = new();

    private void ShowRegions(IReadOnlyList<SystemInfo.Check> checks, int generation)
    {
        for (int i = 0; i < _regionRows.Count && i < checks.Count; i++)
            if (SetStatus(_regionRows[i], checks[i], generation, redraw: false) is { } done)
            {
                // Coloured by distance here, in the window alone, after
                // SetStatus: given to SetStatus as a warning or problem, a far
                // region would get a note and count against the PC in the
                // summary - and 110 ms to another continent is the ocean, not
                // a fault (see NetworkCheck.RegionAsync).
                var shown = RegionColour(checks[i]) is { } colour ? done.WithStatus(colour, colourGood: true) : done;
                if (shown != done && _rows.IndexOf(done) is var at and >= 0)
                    _rows[at] = shown;
                _regionRows[i] = shown;
            }
        RedrawRows(generation);
    }

    /// <summary>
    /// A region's time as green, yellow or red: under 50 ms plays well in any
    /// game, up to 100 ms is fine for most but felt in shooters, and past it
    /// the lag is plain. Null for "No answer", which stays grey.
    /// </summary>
    private static SystemInfo.Check? RegionColour(SystemInfo.Check check)
    {
        var ms = Regex.Match(check.ShortText, @"^(\d+) ms$");
        if (!ms.Success)
            return null;

        int time = int.Parse(ms.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var level = time < 50 ? SystemInfo.Condition.Good
                  : time < 100 ? SystemInfo.Condition.Warning
                  : SystemInfo.Condition.Bad;
        return check with { Level = level };
    }

    /// <summary>The rows drawn again after a batch of SetStatus - all at once, as each redraw rebuilds the whole list.</summary>
    private void RedrawRows(int generation)
    {
        if (generation == _loadGeneration)
            Rows.Items.Refresh();
    }

    /// <summary>
    /// The memory as one row: the total, what it is made of, its speed and
    /// the smaller checks, with the error count as its status - it was a
    /// "Memory" row, a "Modules" row and four sentences. A mixed set of
    /// sticks keeps a row per kind under it, since there the kinds are the
    /// news; a matched kit (the usual) needs only the one.
    /// </summary>
    private void AddMemory(SystemInfo info)
    {
        string? total = info.MemoryTotal?.Split(" in ")[0];
        var main = info.MemoryChecks.FirstOrDefault(IsErrorCount);
        var rest = info.MemoryChecks.Where(c => c != main).ToList();
        var checkWords = rest.Select(c => c.ShortText);
        var checkLines = rest.Select(c => c.Text);

        if (info.MemoryModules.Count <= 1)
        {
            string? module = info.MemoryModules.FirstOrDefault();
            var (countSize, speed) = ParseModule(module);
            string? name = total is null ? countSize
                         : countSize is null ? total
                         : $"{total}  ·  {countSize}";

            // The maker in words as on the CPU and GPU rows - most makers have
            // no logo here, so the row could leave out who made it altogether.
            // Not on a mixed set: its stick rows below already start with it.
            if (name is not null && info.MemoryMaker is { } maker)
                name = $"{maker} {name}";

            AddItem(Item("Memory", name, info.MemoryTotal, BrandLogos.ForMemory(module),
                         detail: Words(speed, checkWords),
                         full: Lines(module, checkLines, info.MemoryInUse),
                         usage: info.MemoryUsed, usageText: info.MemoryInUse)
                        .WithStatus(main),
                    info.MemoryChecks);
            return;
        }

        AddItem(Item("Memory", total, info.MemoryTotal, null,
                     detail: Words(checkWords), full: Lines(checkLines, info.MemoryInUse),
                     usage: info.MemoryUsed, usageText: info.MemoryInUse)
                    .WithStatus(main),
                info.MemoryChecks);
        foreach (string module in info.MemoryModules)
        {
            var (name, moduleRest) = SplitFirst(module);
            AddItem(Item(string.Empty, name, null, BrandLogos.ForMemory(module), detail: moduleRest, full: Lines(moduleRest)),
                    Array.Empty<SystemInfo.Check>());
        }
    }

    /// <summary>
    /// The ping test's button: measures again into the same row, without
    /// reading the whole window again - a fresh look at the connection
    /// shouldn't mean waiting on WMI and the update checks too. The host is
    /// read from the settings now, so one changed since the window opened is
    /// the one pinged.
    /// </summary>
    private async void PingAgain_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not InfoRow done)
            return;

        int generation = _loadGeneration;
        string host = string.IsNullOrWhiteSpace(_settings.PingHost) ? NetworkCheck.DefaultHost : _settings.PingHost.Trim();

        // Back to "measuring", with no button, so a second click can't start
        // a second test while the first is still running.
        var measuring = SetStatus(done, Checking($"Measuring ping to {host}…"), generation);
        if (measuring is null)
            return;

        // The regions again too, side by side with the ping: a fresh look
        // at the connection is a fresh look at all of it.
        for (int i = 0; i < _regionRows.Count; i++)
            if (SetStatus(_regionRows[i], Checking($"Measuring the way to {NetworkCheck.Regions[i].Name}…"), generation, redraw: false) is { } waiting)
                _regionRows[i] = waiting;
        RedrawRows(generation);
        var regionsTask = _regionRows.Count == 0 ? null : NetworkCheck.RegionsAsync();

        try
        {
            var ping = await NetworkCheck.PingAsync(host);
            SetStatus(measuring, ping, generation, pingAgain: true);
            if (regionsTask is not null)
                ShowRegions(await regionsTask, generation);
        }
        catch (Exception ex)
        {
            // async void: let out, this would take the program down. The
            // button comes back so the test can be tried again.
            App.Log("pinging again", ex);
            SetStatus(measuring, new SystemInfo.Check("Ping test failed", SystemInfo.Condition.Unknown, "Failed"), generation, pingAgain: true);
        }
    }

    /// <summary>
    /// The longest the loading screen waits on the online checks - see
    /// LoadAsync. Short: the driver and BIOS answers come in well under it,
    /// and waiting out a slow Windows Update (15 s, as it was) made the whole
    /// window feel slow for one line that can just as well fill in late.
    /// </summary>
    private static readonly TimeSpan MaxLoadingWait = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Puts a late answer - an update verdict, the ping - into its row's
    /// status, and a note under the row when it is bad news. A note from an
    /// earlier answer goes first, or pinging again would stack them up.
    /// Returns the row as it now stands, or null when a newer load has
    /// rebuilt the rows (IndexOf would miss anyway; checked so the intent
    /// doesn't hang on that coincidence).
    /// </summary>
    /// <param name="redraw">False in a batch, whose caller draws once at the end - see RedrawRows.</param>
    private InfoRow? SetStatus(InfoRow item, SystemInfo.Check? status, int generation, bool pingAgain = false, bool redraw = true)
    {
        if (generation != _loadGeneration)
            return null;
        int at = _rows.IndexOf(item);
        if (at < 0)
            return null;

        if (item.AttachedNote is { } old && _rows.IndexOf(old) is var oldAt and >= 0)
            _rows.RemoveAt(oldAt);

        var done = item.WithStatus(status, pingAgain);
        _rows[at] = done;
        if (status is { Level: >= SystemInfo.Condition.Warning })
        {
            var note = NoteRow(status, underItem: true);
            _rows.Insert(at + 1, note);
            done.AttachedNote = note;
        }

        // A note put in or taken out moves where a group ends - and an
        // answer coming in can change the summary's verdict.
        MarkGroupEnds();
        RefreshSummary();
        if (redraw)
            Rows.Items.Refresh();
        return done;
    }

    /// <summary>
    /// An item row, and a note under it for each of its checks that is a
    /// warning or worse. The note carries the full sentence: there the
    /// advice in it ("update the BIOS", "back it up now") is the point,
    /// where for a healthy check the short word at the right says enough.
    /// </summary>
    private void AddItem(InfoRow item, IEnumerable<SystemInfo.Check?> checks)
    {
        _rows.Add(item);
        foreach (var check in checks)
            if (check is { Level: >= SystemInfo.Condition.Warning })
                _rows.Add(NoteRow(check, underItem: true));
    }

    /// <summary>
    /// Drops the grey rule under the last item of each group: the next
    /// group's accent line follows right after it, and the two lines on top
    /// of each other read as a double border. Worked out over the whole list
    /// rather than when a row is added, since a late answer's note can land
    /// after an item and change which row ends its group.
    /// </summary>
    private void MarkGroupEnds()
    {
        // Each row also takes its group's warning flag, so the whole card of
        // the "needs installing" group is tinted, not only its heading - and
        // a row moved by a late note still lands in the right card.
        bool warning = false;
        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].Kind == RowKind.Heading)
                warning = _rows[i].IsWarningGroup;
            _rows[i].CardWarning = warning;
            _rows[i].LastInGroup = i + 1 == _rows.Count || _rows[i + 1].Kind == RowKind.Heading;
        }
    }

    /// <summary>Starts a group of rows under a heading - see InfoRow.Heading.</summary>
    private void AddGroup(string heading, Geometry icon, bool warning = false)
        => _rows.Add(InfoRow.Heading(heading, icon, _theme, _settings, warning));

    // The summary card's three lines, kept from the load so RefreshSummary
    // can rebuild the card when only its verdict changes.
    private string? _summaryTitle, _summarySpec, _summaryOs;

    /// <summary>
    /// The summary card again, its verdict counted from the rows as they now
    /// stand. Counted from the notes rather than the items' own statuses:
    /// every warning or problem in the window gets a note, but not every one
    /// is its item's status (the CPU's power plan sits in its detail line),
    /// and counting statuses called a PC with a yellow note "All good".
    /// A new row each time, as the rows are static once built - see InfoRow.
    /// </summary>
    private void RefreshSummary()
    {
        if (_rows.Count == 0 || _rows[0].Kind != RowKind.Summary)
            return;

        int good = 0, pending = 0;
        var warnings = new List<string>();
        var problems = new List<string>();
        foreach (var row in _rows)
        {
            switch (row.Kind)
            {
                case RowKind.Item when row.Counted && row.IsPending:
                    pending++;
                    break;
                case RowKind.Item when row.Counted && row.StatusLevel == SystemInfo.Condition.Good:
                    good++;
                    break;
                case RowKind.Toggles:
                    good += row.Toggles.Count(t => t.Level == SystemInfo.Condition.Good);
                    break;
                case RowKind.Note when row.StatusLevel == SystemInfo.Condition.Bad:
                    problems.Add(row.Name);
                    break;
                case RowKind.Note when row.StatusLevel == SystemInfo.Condition.Warning:
                    warnings.Add(row.Name);
                    break;
            }
        }

        // The worst news first: one problem outweighs any number of warnings.
        // "Checking…" only while nothing bad is known yet - a problem already
        // found won't be undone by an update answer still on its way.
        var verdict = problems.Count > 0
                ? new SystemInfo.Check("Problems found", SystemInfo.Condition.Bad, problems.Count == 1 ? "1 problem" : $"{problems.Count} problems")
            : warnings.Count > 0
                ? new SystemInfo.Check("Worth a look", SystemInfo.Condition.Warning, $"{warnings.Count} to check")
            : pending > 0
                ? new SystemInfo.Check("Still checking", SystemInfo.Condition.Unknown, "Checking…")
                : new SystemInfo.Check("Nothing wrong found", SystemInfo.Condition.Good, "All good");

        var counts = new List<string> { $"{good} passed" };
        if (warnings.Count > 0) counts.Add($"{warnings.Count} to check");
        if (problems.Count > 0) counts.Add(problems.Count == 1 ? "1 problem" : $"{problems.Count} problems");
        if (pending > 0) counts.Add($"{pending} still checking");

        _rows[0] = new InfoRow(RowKind.Summary, _theme, _settings)
        {
            Caption = "THIS PC",
            Name = _summaryTitle ?? "This PC",
            FullName = _summaryTitle ?? "This PC",
            SummarySpec = _summarySpec,
            SummaryOs = _summaryOs,
            Detail = string.Join(Separator, counts),
            // The pill's card lists what the verdict is made of, so the reader
            // knows which rows to scroll to without reading them all.
            FullLines = problems.Concat(warnings).ToList(),
        }.WithStatus(verdict);
    }

    /// <summary>
    /// One item. <paramref name="name"/> is what the row shows; <paramref name="fullName"/>,
    /// when it was shortened for the row, is what Copy and the tooltip give,
    /// with <paramref name="full"/> - the long forms of the detail and checks.
    /// </summary>
    private InfoRow Item(string label, string? name, string? fullName, BrandLogos.Logo? logo,
                         string? detail, List<string> full, bool dim = false, string? about = null,
                         double? usage = null, string? usageText = null, bool counted = true)
    {
        // A second screen or drive leaves its label empty, as the first says
        // it for the eye - its card still has to say what it is.
        if (label.Length > 0)
            _caption = label.ToUpperInvariant();

        return new(RowKind.Item, _theme, _settings)
        {
            Label = label,
            Caption = _caption,
            About = about,
            Name = name ?? "unknown",
            FullName = fullName ?? name ?? "unknown",
            NameBrush = name is null || dim ? _theme.Unavailable : _theme.NotesText,
            Detail = detail,
            FullLines = full,
            LogoShape = logo?.Shape,
            LogoFill = logo is null ? null : logo.Fill ?? _theme.NotesText,
            UsageFraction = usage,
            UsageText = usageText,
            Counted = counted,
        };
    }

    /// <summary>The label of the last row that had one - see Item.</summary>
    private string? _caption;

    /// <summary>
    /// A tinted note with the full sentence - under an item it is about, or
    /// on its own (the missing prerequisites, a failed read). <paramref name="copy"/>
    /// for the ones on their own: a note under an item is already in that
    /// item's lines for Copy.
    /// </summary>
    private InfoRow NoteRow(SystemInfo.Check check, bool underItem, bool copy = false)
        => new InfoRow(RowKind.Note, _theme, _settings)
        {
            Name = check.Text,
            CopyText = copy ? check.Text : null,
            NoteIndent = underItem,
        }.WithStatus(check);

    /// <summary>
    /// The gaming checks as tiles, two to a line, each with its full sentence
    /// as the tooltip - under a header that says how many are set for gaming,
    /// a bar with one segment per check, and whether anti-cheat will start.
    /// The anti-cheat verdict rides as the row's status, so its badge gets
    /// the same colours and card as every other status in the window.
    /// </summary>
    private InfoRow TogglesRow(IReadOnlyList<SystemInfo.Check> checks, SystemInfo.Check? antiCheat)
    {
        var toggles = checks.Select(c => new Toggle(c, _theme)).ToList();
        int ready = checks.Count(c => c.Level == SystemInfo.Condition.Good);
        return new InfoRow(RowKind.Toggles, _theme, _settings)
        {
            Caption = "GAMING",
            Name = "Anti-cheat",
            FullName = "Anti-cheat",
            Detail = $"{ready} of {checks.Count} set for gaming",
            LogoShape = BrandLogos.Gaming.Shape,
            LogoFill = _theme.Label,
            Toggles = toggles,
        }.WithStatus(antiCheat);
    }

    /// <summary>A "Checking…" status, with what is being asked as its tooltip.</summary>
    private static SystemInfo.Check Checking(string what)
        => new(what, SystemInfo.Condition.Unknown, what.StartsWith("Measuring", StringComparison.Ordinal) ? "Measuring…" : "Checking…");

    /// <summary>An update verdict in the checks' terms, so one row type and one colour rule serve both.</summary>
    private static SystemInfo.Check? ToCheck(UpdateCheck.Verdict? verdict)
        => verdict is null ? null
         : new SystemInfo.Check(verdict.Text, verdict.Level switch
         {
             UpdateCheck.Freshness.Current => SystemInfo.Condition.Good,
             UpdateCheck.Freshness.Aging => SystemInfo.Condition.Warning,
             UpdateCheck.Freshness.Old => SystemInfo.Condition.Bad,
             _ => SystemInfo.Condition.Unknown,
         }, verdict.ShortText);

    /// <summary>
    /// A drive's health as a check for its status. The health line starts
    /// with the verdict ("Healthy", "Warning - back it up"), which becomes
    /// the word at the right; the wear and temperature after it go into the
    /// detail - see HealthExtras.
    /// </summary>
    private static SystemInfo.Check? DriveStatus(SystemInfo.Drive drive)
        => drive.Health is null ? null
         : new SystemInfo.Check(drive.Health, drive.Level, drive.Level switch
         {
             SystemInfo.Condition.Good => "Healthy",
             SystemInfo.Condition.Warning => "Check it",
             SystemInfo.Condition.Bad => "Back up now",
             _ => "No data",
         });

    private static IEnumerable<string> HealthExtras(string? health)
    {
        if (health is null)
            return Array.Empty<string>();
        var parts = health.Split(Separator);
        bool verdictFirst = parts[0].StartsWith("Healthy", StringComparison.Ordinal)
                            || parts[0].StartsWith("Warning", StringComparison.Ordinal)
                            || parts[0].StartsWith("Unhealthy", StringComparison.Ordinal);
        return verdictFirst ? parts.Skip(1) : parts;
    }

    /// <summary>"Errors" checks are an item's status where it has one - the CPU's and the memory's.</summary>
    private static bool IsErrorCount(SystemInfo.Check check)
        => check.ShortText.Contains("error", StringComparison.OrdinalIgnoreCase);

    /// <summary>The separator SystemInfo joins its parts with.</summary>
    private const string Separator = "  ·  ";

    /// <summary>"2 × Acer XV272 X  ·  1920 × 1080  ·  240 Hz" to its name and the rest, for the name and the detail line.</summary>
    private static (string? Head, string? Tail) SplitFirst(string? text)
    {
        if (text is null)
            return (null, null);
        int at = text.IndexOf(Separator, StringComparison.Ordinal);
        return at < 0 ? (text, null) : (text[..at], text[(at + Separator.Length)..]);
    }

    /// <summary>
    /// One memory line's "2 × 16 GB" and "6000 MT/s", picked out by their
    /// units - the maker and part number are left for the tooltip and Copy,
    /// since the logo says who made it and the part number is long.
    /// </summary>
    private static (string? CountSize, string? Speed) ParseModule(string? module)
    {
        if (module is null)
            return (null, null);
        var parts = module.Split(Separator);
        var count = Regex.Match(parts[0], @"^(\d+) × ");
        string? size = parts.FirstOrDefault(p => p.EndsWith(" GB", StringComparison.Ordinal));
        string? speed = parts.FirstOrDefault(p => p.EndsWith("MT/s", StringComparison.Ordinal));
        return (size is null ? null : count.Success ? $"{count.Groups[1].Value} × {size}" : size, speed);
    }

    /// <summary>
    /// A chip's name without the marketing around it: "AMD Ryzen 7 7800X3D
    /// 8-Core Processor" to "AMD Ryzen 7 7800X3D", "NVIDIA GeForce RTX 4070
    /// SUPER" to "NVIDIA RTX 4070 SUPER". The maker stays in the words: a
    /// small logo alone didn't make it clear at a glance, and a chip with no
    /// logo had nothing saying who made it. A name that leaves the maker out
    /// gets it added, so every card reads the same. The full name stays for
    /// the tooltip and Copy.
    /// </summary>
    private static string? ShortChip(string? name)
    {
        if (name is null)
            return null;
        string s = Regex.Replace(name, @"\((R|TM)\)|®|™", string.Empty, RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+(\d+-Core\s+)?Processor\b.*$|\s+CPU\s*@.*$|\s+with Radeon Graphics.*$", string.Empty, RegexOptions.IgnoreCase);
        s = s.Trim();
        s = Regex.Replace(s, @"^(?:NVIDIA\s+)?GeForce\s+", "NVIDIA ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^(?:AMD\s+)?Radeon\s+(?=RX)", "AMD ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^Radeon\b", "AMD Radeon", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s{2,}", " ").Trim();
        return s.Length > 0 ? s : name;
    }

    /// <summary>The detail line: the parts that are there, joined the way SystemInfo joins its own.</summary>
    private static string? Words(params object?[] parts)
    {
        var words = Flatten(parts).ToList();
        return words.Count > 0 ? string.Join(Separator, words) : null;
    }

    /// <summary>The long forms for Copy and the tooltip, one per line.</summary>
    private static List<string> Lines(params object?[] parts) => Flatten(parts).ToList();

    private static IEnumerable<string> Flatten(object?[] parts)
    {
        foreach (var part in parts)
        {
            if (part is string text)
            {
                if (text.Length > 0)
                    yield return text;
            }
            else if (part is IEnumerable<string> many)
            {
                foreach (var item in many)
                    if (item.Length > 0)
                        yield return item;
            }
        }
    }

    /// <summary>
    /// Right-click on the Windows row or the shutdown note: count crashes and
    /// shutdowns from now on - or from 30 days back again, once a start has
    /// been set. For shutdowns that were the power button rather than a
    /// fault, which Windows logs no differently.
    /// </summary>
    private void Rows_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not InfoRow { HasStabilityMenu: true })
            return;

        e.Handled = true;

        var menu = new System.Windows.Controls.ContextMenu { Style = (Style)FindResource("DarkContextMenu") };

        var fromNow = new System.Windows.Controls.MenuItem { Header = "Start counting from now" };
        fromNow.Click += (_, _) => SetStabilityStart(DateTime.Now);
        menu.Items.Add(fromNow);

        if (_settings.StabilityCountedFrom is not null)
        {
            var month = new System.Windows.Controls.MenuItem { Header = "Count the last 30 days again" };
            month.Click += (_, _) => SetStabilityStart(null);
            menu.Items.Add(month);
        }

        menu.IsOpen = true;
    }

    private void SetStabilityStart(DateTime? from)
    {
        _settings.StabilityCountedFrom = from;
        _settings.Save();
        _ = LoadAsync(_cpuName, _gpuName);
    }

    /// <summary>
    /// The loading screen in place of the rows, or the rows fading in in its
    /// place. The ring only spins while it is up: this window can be open
    /// over a game, and an animation left running behind the rows would cost
    /// a redraw every frame for nothing.
    /// </summary>
    private void ShowLoading(bool on)
    {
        Loading.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        RowsScroller.Visibility = on ? Visibility.Hidden : Visibility.Visible;

        if (on)
        {
            // The ring turns at an even pace; the chip's core breathes slower
            // and out of step with it, so the two don't read as one blink.
            LoadingSpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1100))
                {
                    RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
                });
            LoadingCore.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(700))
                {
                    AutoReverse = true,
                    RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
                });
        }
        else
        {
            StopDots();
        }

        if (!on)
            RowsScroller.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250)));
    }

    /// <summary>The loading animation still, the loading screen left as it is - for a window going away mid-load.</summary>
    private void StopDots()
    {
        LoadingSpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
        LoadingCore.BeginAnimation(OpacityProperty, null);
    }

    // --- Chrome -----------------------------------------------------------

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => HandleHeaderMouseDown(e);

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// The whole window read again without closing it. LoadAsync's generation
    /// count sees to a click while a load is still running: the newer one wins.
    /// </summary>
    private void Refresh_Click(object sender, RoutedEventArgs e)
        => _ = LoadAsync(_cpuName, _gpuName, askWindowsUpdate: true);

    /// <summary>
    /// Handy when posting a spec somewhere or filing a support ticket. The
    /// full text, not the window's short forms: whoever reads it later has
    /// no tooltip to hover, and "No errors" alone doesn't say of what.
    /// </summary>
    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var text = new StringBuilder();
        foreach (var row in _rows)
        {
            switch (row.Kind)
            {
                // The verdict first, as in the window - whoever reads a pasted
                // spec wants to know at once whether something is wrong.
                case RowKind.Summary:
                    text.AppendLine($"{row.Name}  -  {row.StatusText}");
                    if (row.Detail is not null)
                        text.AppendLine(row.Detail);
                    break;

                // A heading as a blank line and the heading alone, so the
                // pasted text keeps the same groups as the window.
                case RowKind.Heading:
                    if (text.Length > 0)
                        text.AppendLine();
                    text.AppendLine(row.Name);
                    break;

                case RowKind.Item:
                    text.AppendLine($"{row.Label,-14}{row.FullName}");
                    foreach (string line in row.FullLines.Append(row.StatusFull ?? string.Empty).Where(l => l.Length > 0))
                        text.AppendLine($"{string.Empty,-14}{line}");
                    break;

                case RowKind.Toggles:
                    // The header's two answers first, as the window shows them.
                    text.AppendLine($"{string.Empty,-14}{row.Detail}");
                    if (row.StatusFull is not null)
                        text.AppendLine($"{string.Empty,-14}{row.StatusFull}");
                    foreach (var toggle in row.Toggles)
                        text.AppendLine($"{string.Empty,-14}{toggle.Full}");
                    break;

                case RowKind.Note when row.CopyText is not null:
                    text.AppendLine($"{string.Empty,-14}{row.CopyText}");
                    break;
            }
        }

        try
        {
            Clipboard.SetText(text.ToString());
        }
        catch
        {
            // Another process can hold the clipboard open; not worth a dialog.
        }
    }

    /// <summary>Hidden rather than closed, so it can be shown again later.</summary>
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        SavePlacementNow();   // whatever a drag left pending goes down with it

        if (_allowClose)
            return;

        e.Cancel = true;
        HideSmoothly();   // banner put out on screen first - see PanelWindow
    }

    public void AllowClose() => _allowClose = true;

    public void ShowAndFocus()
    {
        if (!IsOpen)
            Show();

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Topmost = _settings.NotesAlwaysOnTop;
        Activate();
    }

    /// <summary>Where PanelWindow's delayed placement save lands - see PanelWindow.SavePlacementNow.</summary>
    protected override void StorePlacement(double left, double top, double width, double height)
    {
        _settings.HardwareLeft = left;
        _settings.HardwareTop = top;
        _settings.HardwareWidth = width;
        _settings.HardwareHeight = height;
        _settings.Save();
    }

    private void ApplyTheme()
    {
        Panel.Background = _theme.NotesBackground;
        Panel.BorderBrush = _theme.Border;
        _theme.Dress(Panel);
        HeaderRule.Background = _theme.Separator;

        // The moving parts - the arc and the chip's core - in the accent, the
        // still outline in the label colour, so the eye goes to the motion.
        LoadingTrack.Stroke = _theme.Separator;
        LoadingArc.Stroke = _theme.Accent;
        LoadingPins.Stroke = _theme.Label;
        LoadingBody.Stroke = _theme.Label;
        LoadingCore.Fill = _theme.Accent;
        LoadingText.Foreground = _theme.Label;

        TitleText.Foreground = _theme.Section;
        TitleText.FontSize = Math.Max(9, UiTheme.PanelFontSize - 1);
        FontSize = UiTheme.PanelFontSize;
        FontFamily = _theme.PanelFont;
    }

    // --- Rows ---------------------------------------------------------------

    private enum RowKind { Summary, Heading, Item, Note, Toggles }

    /// <summary>
    /// The small icons by the group headings, drawn as strokes on a 12 px
    /// square like the status marks, so they stay crisp at any font size and
    /// take the theme's colour. Frozen: every load shares them.
    /// </summary>
    private static class GroupIcons
    {
        public static readonly Geometry Chip = Make("M3,3 H9 V9 H3 Z M5,1 V3 M7,1 V3 M5,9 V11 M7,9 V11 M1,5 H3 M1,7 H3 M9,5 H11 M9,7 H11");
        public static readonly Geometry Storage = Make("M2,3 A4,1.5 0 1 0 10,3 A4,1.5 0 1 0 2,3 M2,3 V9 A4,1.5 0 0 0 10,9 V3 M2,6 A4,1.5 0 0 0 10,6");
        public static readonly Geometry Board = Make("M1.5,2 H10.5 V10 H1.5 Z M1.5,4.5 H10.5 M3,3.2 H3.1 M4.5,3.2 H4.6");
        public static readonly Geometry Gaming = Make("M3.5,3.5 H8.5 A2.5,2.5 0 0 1 10.5,8.5 L9.5,9.5 L7.5,8 H4.5 L2.5,9.5 L1.5,8.5 A2.5,2.5 0 0 1 3.5,3.5 Z M3,6 H5 M4,5 V7 M8,5.6 V5.7 M8,6.8 V6.9");
        public static readonly Geometry Network = Make("M1,6 A5,5 0 0 1 11,6 A5,5 0 0 1 1,6 M1,6 H11 M6,1 A2.5,5 0 0 0 6,11 A2.5,5 0 0 0 6,1");
        public static readonly Geometry Install = Make("M6,1.5 V7.5 M3.5,5 L6,7.5 L8.5,5 M2,10 H10");

        private static Geometry Make(string data)
        {
            var geometry = Geometry.Parse(data);
            geometry.Freeze();
            return geometry;
        }
    }

    /// <summary>
    /// The mark beside a status: a tick, "!", a cross or a dash, on a faint
    /// disc of the same colour. Drawn as strokes on a 12 px square so they
    /// stay crisp at any font size; frozen, since every row shares them.
    /// </summary>
    private static class StatusMarks
    {
        public static readonly Geometry Good = Make("M3.4,6.3 L5.2,8.1 L8.7,4.2");
        public static readonly Geometry Warning = Make("M6,3.2 V6.6 M6,8.7 V8.8");
        public static readonly Geometry Bad = Make("M4.2,4.2 L7.8,7.8 M7.8,4.2 L4.2,7.8");
        public static readonly Geometry Unknown = Make("M4,6 H8");

        private static Geometry Make(string data)
        {
            var geometry = Geometry.Parse(data);
            geometry.Freeze();
            return geometry;
        }

        public static Geometry For(SystemInfo.Condition level) => level switch
        {
            SystemInfo.Condition.Good => Good,
            SystemInfo.Condition.Warning => Warning,
            SystemInfo.Condition.Bad => Bad,
            _ => Unknown,
        };
    }

    /// <summary>The theme's green, yellow or red for a level - the same colours as the widget's bars, so they mean one thing.</summary>
    private static Brush LevelBrush(UiTheme theme, SystemInfo.Condition level) => level switch
    {
        SystemInfo.Condition.Good => theme.Normal,
        SystemInfo.Condition.Warning => theme.Warn,
        SystemInfo.Condition.Bad => theme.Crit,
        _ => theme.Label,
    };

    /// <summary>A see-through copy of a level's colour, for the disc behind a mark and a note's background.</summary>
    private static Brush Tint(Brush brush, byte alpha)
    {
        var color = (brush as SolidColorBrush)?.Color ?? Colors.Gray;
        var tint = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        tint.Freeze();
        return tint;
    }

    /// <summary>One gaming check as a tick and a word or two.</summary>
    private sealed class Toggle
    {
        public Toggle(SystemInfo.Check check, UiTheme theme)
        {
            Text = check.ShortText;
            Full = check.Text;
            Level = check.Level;
            Effect = check.Effect;

            // The tile in its level's colour, faint, only when it needs a
            // look - a wall of green tiles would make the one yellow one
            // harder to find, not easier.
            TileBackground = check.Level >= SystemInfo.Condition.Warning
                ? Tint(LevelBrush(theme, check.Level), 0x1A)
                : theme.Shade(0x0A);
            TileBorder = check.Level >= SystemInfo.Condition.Warning
                ? Tint(LevelBrush(theme, check.Level), 0x55)
                : theme.Shade(0x14);
            EffectBrush = theme.Label;
            Mark = StatusMarks.For(check.Level);
            MarkBrush = LevelBrush(theme, check.Level);

            // A card like the rows', the short word as its title - the
            // sentence alone came out as a bare line of text. How it stands
            // first, then what the setting is, dimmer as a card's later lines are.
            Tip = InfoTip.Later(theme, "GAMING", check.ShortText, check.About is null ? check.Text : $"{check.Text}\n{check.About}");
            MarkTint = Tint(MarkBrush, 0x33);
            TextBrush = check.Level >= SystemInfo.Condition.Warning ? MarkBrush : theme.NotesText;
        }

        public string Text { get; }
        public string Full { get; }

        /// <summary>For the summary's count of passed checks, and the header's segment bar.</summary>
        public SystemInfo.Condition Level { get; }

        /// <summary>What it does for a game, in the tile's second line.</summary>
        public string? Effect { get; }
        public Visibility EffectVisibility => Effect is null ? Visibility.Collapsed : Visibility.Visible;
        public Brush EffectBrush { get; }
        public double EffectFontSize => Math.Max(8, UiTheme.PanelFontSize - 1.5);
        public Brush TileBackground { get; }
        public Brush TileBorder { get; }

        /// <summary>The header bar's segment: the level's colour, or a faint grey for a setting with no right answer.</summary>
        public Brush SegmentBrush => Level == SystemInfo.Condition.Unknown ? MarkTint : MarkBrush;
        public object Tip { get; }
        public Geometry Mark { get; }
        public Brush MarkBrush { get; }
        public Brush MarkTint { get; }
        public Brush TextBrush { get; }
    }

    /// <summary>
    /// One row of the window: a heading, an item, a note or the gaming ticks.
    /// One class with a kind rather than four, because one ItemsControl
    /// template shows them all - each part of it collapsed unless the kind
    /// is its own. Static once built: a late answer replaces the row with a
    /// changed copy (WithStatus) rather than notifying.
    /// </summary>
    private sealed class InfoRow
    {
        private readonly UiTheme _theme;

        public InfoRow(RowKind kind, UiTheme theme, AppSettings settings)
        {
            _theme = theme;
            Kind = kind;
            LabelWidth = settings.HardwareLabelWidth;
            LabelBrush = theme.Label;
            DetailBrush = theme.Label;
            NameBrush = theme.NotesText;
            RuleBrush = theme.Separator;
            RowMargin = new Thickness(0);
        }

        /// <summary>
        /// A group's heading. Space above it, except for the first, which the
        /// window's own header rule already separates from the title. In the
        /// section colour like the widget's headings - or the warning colour,
        /// for the group that lists what is missing.
        /// </summary>
        public static InfoRow Heading(string text, Geometry icon, UiTheme theme, AppSettings settings, bool warning = false)
            => new(RowKind.Heading, theme, settings)
            {
                Name = text,
                HeadingIcon = icon,
                IsWarningGroup = warning,
                LabelBrush = warning ? theme.Warn : theme.Section,
                // The gap goes between the cards now, so a little less than
                // when the heading's line alone kept the groups apart.
                RowMargin = new Thickness(0, 10, 0, 0),
            };

        public RowKind Kind { get; }

        public Visibility SummaryVisibility => Kind == RowKind.Summary ? Visibility.Visible : Visibility.Collapsed;
        public Visibility HeadingVisibility => Kind == RowKind.Heading ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ItemVisibility => Kind == RowKind.Item ? Visibility.Visible : Visibility.Collapsed;
        public Visibility NoteVisibility => Kind == RowKind.Note ? Visibility.Visible : Visibility.Collapsed;
        public Visibility TogglesVisibility => Kind == RowKind.Toggles ? Visibility.Visible : Visibility.Collapsed;

        public Thickness RowMargin { get; init; }
        public Brush RuleBrush { get; }

        /// <summary>No rule under the last row of a group - see MarkGroupEnds.</summary>
        public bool LastInGroup { get; set; }
        public Thickness RuleThickness => new(0, 0, 0, LastInGroup ? 0 : 1);

        // --- The group cards ----------------------------------------------
        // Each group as one rounded card. The list is flat, one row after
        // another, so there is no element to draw a card round a group: each
        // row draws its own slice of it instead - the heading the top with
        // its rounded corners, the last row the bottom, the rows between only
        // the sides - and the slices meet edge to edge into one card.

        /// <summary>Set on the "needs installing" heading; MarkGroupEnds hands it on to its rows as CardWarning.</summary>
        public bool IsWarningGroup { get; init; }
        public bool CardWarning { get; set; }

        /// <summary>The heading's icon, in a small accent tile before its name.</summary>
        public Geometry? HeadingIcon { get; init; }
        public Brush HeadingIconTile => CardWarning ? Tint(_theme.Warn, 0x2E) : _theme.AccentAt(0x2E);
        public Brush HeadingIconBrush => CardWarning ? _theme.Warn : _theme.Accent;

        // Faint enough that the rows' own rules and the notes' tints still
        // read on top; the summary a step stronger and in the accent, as the
        // one card that speaks for the whole window.
        public Brush CardBackground => Kind == RowKind.Summary ? _theme.AccentAt(0x14)
                                     : CardWarning ? Tint(_theme.Warn, 0x10)
                                     : _theme.Shade(0x08);
        public Brush CardBorderBrush => Kind == RowKind.Summary ? _theme.AccentAt(0x4D)
                                      : CardWarning ? Tint(_theme.Warn, 0x40)
                                      : _theme.Shade(0x14);

        private bool CardTop => Kind is RowKind.Heading or RowKind.Summary;
        private bool CardBottom => LastInGroup || Kind == RowKind.Summary;
        private const double CardRadius = 8;

        public CornerRadius CardCorners => new(CardTop ? CardRadius : 0, CardTop ? CardRadius : 0,
                                               CardBottom ? CardRadius : 0, CardBottom ? CardRadius : 0);
        public Thickness CardBorder => new(1, CardTop ? 1 : 0, 1, CardBottom ? 1 : 0);
        public Thickness CardPadding => Kind switch
        {
            RowKind.Summary => new Thickness(12, 10, 12, 10),
            RowKind.Heading => new Thickness(10, 8, 10, 3),
            _ => new Thickness(10, 0, 10, LastInGroup ? 6 : 0),
        };

        // --- The summary card ---------------------------------------------
        // Name is the PC's name, Detail the counts line, the status the
        // verdict pill - see RefreshSummary.
        public string? SummarySpec { get; init; }
        public string? SummaryOs { get; init; }
        public double SummaryTitleSize => UiTheme.PanelFontSize + 3;
        public Brush SummaryText => _theme.NotesText;
        public Brush SummaryBadge => _theme.AccentAt(0x26);
        public Brush SummaryIcon => _theme.Accent;

        /// <summary>The chip, as on the loading screen and the banner - this window's own motif.</summary>
        public Geometry SummaryIconShape => GroupIcons.Chip;

        // --- Usage bar ----------------------------------------------------
        // How full a drive or the RAM is, under its detail line. A snapshot
        // from when the window opened, as everything else here is.

        public double? UsageFraction { get; init; }
        public string? UsageText { get; init; }
        public Visibility UsageVisibility => UsageFraction is null ? Visibility.Collapsed : Visibility.Visible;

        // Two star columns, filled and empty: the bar keeps its proportion at
        // any window width without code measuring it.
        public GridLength UsageFill => new(Math.Clamp(UsageFraction ?? 0, 0.001, 1), GridUnitType.Star);
        public GridLength UsageRest => new(Math.Clamp(1 - (UsageFraction ?? 0), 0.001, 1), GridUnitType.Star);
        public Brush UsageTrack => _theme.BarTrack;

        /// <summary>The accent while there is room, then the widget's warning and critical colours, so a full drive stands out like a full bar there.</summary>
        public Brush UsageBrush => UsageFraction switch
        {
            >= 0.9 => _theme.Crit,
            >= 0.8 => _theme.Warn,
            _ => _theme.Accent,
        };

        /// <summary>False for rows the summary should not count - the far-away regions.</summary>
        public bool Counted { get; init; } = true;

        /// <summary>A step under the rows' size, like the widget's section headings.</summary>
        public double HeadingFontSize => Math.Max(8, UiTheme.PanelFontSize - 1.5);

        /// <summary>The detail line a step smaller than the name, so the name is what the eye finds first.</summary>
        public double DetailFontSize => Math.Max(8, UiTheme.PanelFontSize - 1);

        public string Label { get; init; } = string.Empty;
        public Brush LabelBrush { get; init; }
        public double LabelWidth { get; }

        public string Name { get; init; } = string.Empty;
        public string FullName { get; init; } = string.Empty;
        public Brush NameBrush { get; init; }

        public string? Detail { get; init; }
        public Brush DetailBrush { get; }
        public Visibility DetailVisibility => Detail is null ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>The long forms of the detail and checks, for Copy and the tooltip.</summary>
        public List<string> FullLines { get; init; } = new();

        /// <summary>The kind of row in capitals over the card's title - see Item.</summary>
        public string? Caption { get; init; }

        /// <summary>A line saying what the row is, for those with next to nothing else to say. The tooltip's alone: Copy is for facts.</summary>
        public string? About { get; init; }

        /// <summary>
        /// The row as one card, the same for every row and on both sides of it:
        /// the name, each fact on a line of its own, and the status in its
        /// colour. As plain text a card came out by what the text happened to
        /// look like - a full one for some rows, a lone sentence for others.
        /// </summary>
        public object ToolTip
        {
            get
            {
                var lines = new List<string>();
                if (About is not null)
                    lines.Add(About);
                lines.AddRange(FullLines.SelectMany(l => l.Split(Separator)));
                if (StatusFull is not null && StatusFull != StatusText)
                    lines.Add(StatusFull);

                return InfoTip.Later(_theme, Caption, FullName,
                    lines.Count > 0 ? string.Join("\n", lines) : null,
                    StatusText is null ? null : new[] { new InfoTip.Fact("Status", StatusText, StatusBrush) },
                    HasStabilityMenu ? new[] { "Right-click to choose when crashes and shutdowns are counted from" } : null);
            }
        }

        public Geometry? LogoShape { get; init; }
        public Brush? LogoFill { get; init; }

        // Tied to the panel font, so a bigger font in Settings brings bigger
        // logos instead of leaving them small next to the text.
        public double LogoHeight => Math.Round(UiTheme.PanelFontSize * 1.1);

        /// <summary>
        /// One width for the logo column on every row, so the names all start
        /// in one line whether their logo is a square mark, a wide wordmark
        /// or missing - a wordmark fits itself in by coming out shorter.
        /// </summary>
        public double LogoColumnWidth => LogoHeight * 2.6;

        /// <summary>
        /// Where the names start, for the parts that line up with them - a
        /// note under an item, the gaming ticks: the label column, the logo
        /// column and the gap after it.
        /// </summary>
        public double NameIndent => LabelWidth + LogoColumnWidth + LogoGap;
        public Thickness TogglesMargin => new(LogoColumnWidth + LogoGap, 0, 0, 0);

        /// <summary>
        /// The space between the logo and the name. One value for the item rows
        /// and for everything that lines up with the names, so widening it
        /// can't leave the notes and ticks a few pixels off.
        /// </summary>
        private const double LogoGap = 12;
        public Thickness LogoMargin => new(0, 0, LogoGap, 0);

        // The status at the right: a mark and a word or two.
        public string? StatusText { get; private set; }
        public string? StatusFull { get; private set; }
        public Geometry StatusMark { get; private set; } = StatusMarks.Unknown;
        public Brush? StatusBrush { get; private set; }
        public Brush? StatusTint { get; private set; }
        public Brush? StatusTextBrush { get; private set; }
        public Visibility StatusVisibility => StatusText is null ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>For the summary's counts - see RefreshSummary.</summary>
        public SystemInfo.Condition StatusLevel { get; private set; }

        /// <summary>Still waiting on an answer: the words Checking makes.</summary>
        public bool IsPending => StatusText is "Checking…" or "Measuring…";

        /// <summary>The ping-again button, on the ping test's row once it has an answer - see SetStatus.</summary>
        public Visibility RetryVisibility { get; private set; } = Visibility.Collapsed;

        /// <summary>A note's background: its level's colour, faint.</summary>
        public Brush? NoteTint { get; private set; }

        /// <summary>Under an item, a note lines up with the names rather than the labels; on its own it takes the full width.</summary>
        public bool NoteIndent { get; init; }
        public Thickness NoteMargin => new(NoteIndent ? NameIndent : 0, 2, 0, 4);

        /// <summary>What Copy gives for a note on its own; null for one under an item, which Copy already has.</summary>
        public string? CopyText { get; init; }

        /// <summary>The note a late answer put under this row, taken out again when the next answer comes - see SetStatus.</summary>
        public InfoRow? AttachedNote { get; set; }

        public bool HasStabilityMenu { get; private set; }

        public List<Toggle> Toggles { get; init; } = new();

        /// <summary>
        /// A copy with this status - or none. The word in the text colour
        /// while all is well and in the level's colour when it isn't, so a
        /// problem stands out without every green word shouting.
        /// </summary>
        /// <param name="colourGood">The word green too when all is well - for the regions, where the three colours side by side are the point.</param>
        public InfoRow WithStatus(SystemInfo.Check? status, bool pingAgain = false, bool colourGood = false)
        {
            var copy = (InfoRow)MemberwiseClone();
            copy.AttachedNote = null;
            copy.RetryVisibility = pingAgain ? Visibility.Visible : Visibility.Collapsed;
            if (status is null)
            {
                copy.StatusText = copy.StatusFull = null;
                copy.StatusLevel = SystemInfo.Condition.Unknown;
                return copy;
            }

            var brush = LevelBrush(_theme, status.Level);
            copy.StatusLevel = status.Level;
            copy.StatusText = status.ShortText;
            copy.StatusFull = status.Text;
            copy.StatusMark = StatusMarks.For(status.Level);
            copy.StatusBrush = brush;
            copy.StatusTint = Tint(brush, 0x33);
            copy.NoteTint = Tint(brush, 0x22);
            copy.StatusTextBrush = status.Level >= SystemInfo.Condition.Warning || (colourGood && status.Level == SystemInfo.Condition.Good) ? brush
                                 : status.Level == SystemInfo.Condition.Good ? _theme.NotesText
                                 : _theme.Label;
            return copy;
        }

        /// <summary>A copy that opens the "start counting from now" menu on right-click.</summary>
        public InfoRow WithStabilityMenu(bool on)
        {
            var copy = (InfoRow)MemberwiseClone();
            copy.HasStabilityMenu = on;
            return copy;
        }
    }
}
