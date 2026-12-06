using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using LibreHardwareMonitor.Hardware;

namespace DeskMon.Sensors;

/// <summary>
/// The single place that talks to hardware. Opened once at startup and polled
/// from a background thread; call <see cref="Read"/> to get a snapshot.
///
/// Two deliberate choices keep this cheap enough to leave running during a game:
///  - Only the CPU and GPU are enabled. Motherboard, storage, memory and PSU
///    polling are the expensive ones (SMBus and SMART reads that can stall for
///    milliseconds) and nothing here needs them.
///  - Sensors are looked up by name exactly once, at startup, and then held as
///    references. IHardware.Sensors hands out a fresh array on every call, so
///    searching by name each tick allocated a few dozen arrays per second for
///    no reason.
/// </summary>
public sealed class SensorHub : IDisposable
{
    private readonly NativeStats _native = new();
    private readonly MemoryUsers _memoryUsers = new();
    private readonly DiskStats _disk = new();
    private readonly NetworkStats _network = new();
    private readonly ThrottleWatch _throttle = new();
    private readonly Computer _computer;
    private readonly List<IHardware> _polled = new();

    /// <summary>What each of <see cref="_polled"/> is called in the freeze log - see Activity.</summary>
    private readonly List<string> _polledNames = new();

    /// <summary>
    /// Held while the hardware is being touched. Reads run on a worker thread
    /// and Dispose runs on the UI thread as the app exits, so without this
    /// closing the library could pull the hardware out from under a read that
    /// was still in flight.
    /// </summary>
    private readonly object _gate = new();

    /// <summary>The disk counters' own <see cref="_gate"/> - see Read.</summary>
    private readonly object _diskGate = new();
    private bool _diskClosed;

    /// <summary>How long hardware-library values are reused. See <see cref="RefreshHardware"/>.</summary>
    private readonly TimeSpan _hardwareEvery;

    private volatile HardwareValues _hardware = new();
    private DateTime _hardwareReadAt = DateTime.MinValue;

    // Resolved once in the constructor; null means "this machine doesn't report it".
    private ISensor? _cpuTemp;
    private ISensor? _cpuPower;
    /// <summary>The busiest core's load - see SensorSnapshot.CpuCoreMax.</summary>
    private ISensor? _cpuCoreMax;
    private ISensor[] _cpuClocks = Array.Empty<ISensor>();
    private ISensor? _gpuTemp;
    private ISensor? _gpuLoad;
    private ISensor? _gpuMemoryLoad;
    private ISensor? _gpuPower;

    // Every temperature each device reports, for the expandable rows. Resolved
    // once with the rest, so unfolding a row costs nothing per tick.
    private ISensor[] _cpuTemps = Array.Empty<ISensor>();
    private ISensor[] _gpuTemps = Array.Empty<ISensor>();

    private bool _opened;

    /// <summary>
    /// Whether the programs under RAM or SWAP are on screen, so they are kept
    /// up to date - see MemoryUsers. Set by the widget on the UI thread before
    /// each read; volatile, since the read runs on a worker.
    /// </summary>
    public bool MemoryListsShown
    {
        get => _memoryListsShown;
        set => _memoryListsShown = value;
    }

    private volatile bool _memoryListsShown = true;

    /// <summary>
    /// The graphics card is left alone while this is set - a display adapter
    /// went away or came back, which is what a driver update looks like from
    /// here. The handles this hub holds belong to the driver being replaced:
    /// the NVML call that reads the card's power died in it on 2026-11-04,
    /// taking DeskMon with it. The GPU reads n/a meanwhile; the widget opens a
    /// new hub on the new driver once things settle. Set on the UI thread,
    /// read on the worker - hence volatile.
    /// </summary>
    public bool GpuPaused
    {
        get => _gpuPaused;
        set => _gpuPaused = value;
    }

    private volatile bool _gpuPaused;

    /// <summary>Set when the hardware library failed to start, for the tooltip.</summary>
    public string? StartupError { get; private set; }

    /// <summary>Name of the CPU being measured, e.g. "AMD Ryzen 7 7800X3D".</summary>
    public string? CpuName { get; private set; }

    /// <summary>
    /// Name of the graphics card being measured. This is the card the
    /// temperature actually comes from, not just the first one Windows lists.
    /// </summary>
    public string? GpuName { get; private set; }

    /// <param name="preferredGpu">"auto", "nvidia", "amd" or "intel".</param>
    /// <param name="hardwareIntervalMs">
    /// How long to reuse the hardware library's values before asking it again.
    /// Zero or less asks every time, which is what this used to do - see
    /// <see cref="RefreshHardware"/> for what that costs.
    /// </param>
    /// <param name="allHardware">
    /// Only for --list-sensors: also enumerate motherboard, memory, storage,
    /// network, fan controllers and PSU so every available sensor shows up.
    /// Never used while the widget is running - those are the slow ones.
    /// </param>
    public SensorHub(string preferredGpu = "auto", int hardwareIntervalMs = 0, bool allHardware = false)
    {
        _hardwareEvery = hardwareIntervalMs > 0
            ? TimeSpan.FromMilliseconds(hardwareIntervalMs)
            : TimeSpan.Zero;

        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = allHardware,
            IsMotherboardEnabled = allHardware,
            IsStorageEnabled = allHardware,
            IsNetworkEnabled = allHardware,
            IsControllerEnabled = allHardware,
            IsPsuEnabled = allHardware,
            IsBatteryEnabled = allHardware,
        };

        try
        {
            // Loads the sensor driver and walks the hardware - the first call
            // of all into a driver, so named for the freeze log like the reads.
            using (Activity.Begin("opening the sensor library"))
            {
                _computer.Open();
                _opened = true;
                ResolveSensors(preferredGpu);
            }

            // Not for --list-sensors, which is there to show every sensor.
            if (!allHardware)
                SkipNvidiaPcieTraffic();
        }
        catch (Exception ex)
        {
            // Almost always "driver could not be loaded", i.e. not elevated.
            // Load/RAM/swap still work, so carry on with temperatures as n/a.
            StartupError = ex.Message;
        }

        Prime();
    }

    // --- NVIDIA: GPU power without the PCIe traffic ---------------------------
    //
    // LibreHardwareMonitor reads an NVIDIA card's power and its PCIe traffic in
    // one block, run whenever it holds an NVML handle - and the two traffic
    // queries each wait on the driver sampling the bus. Measured on an RTX 4070
    // SUPER: 79 ms per GPU update with them, 21 ms without, and 31 against
    // 22 ms of CPU. DeskMon never shows PCIe traffic, and the library has no
    // switch for it, so the handle is taken from it and the power - the one
    // figure in that block DeskMon uses - is read here through the library's
    // own NVML wrapper with that handle.
    //
    // By reflection into the library's internals, so every step checks it
    // found what it expected: anything different in a later version and
    // nothing is touched - the GPU is read exactly as before.

    // Bound once into delegates rather than called through MethodInfo.Invoke
    // and PropertyInfo.SetValue on each refresh: those took a new argument
    // array and boxed the device and both values every time, for a call made
    // all day.
    private Func<int?>? _readNvmlPower;          // NvmlDeviceGetPowerUsage on the handle taken from the library
    private Action<float?>? _setPowerSensor;     // the library's Sensor is internal; ISensor.Value has no setter

    private void SkipNvidiaPcieTraffic()
    {
        try
        {
            var gpu = _polled.FirstOrDefault(h => h.HardwareType == HardwareType.GpuNvidia);
            if (gpu is null || _gpuPower is not { Name: "GPU Package" } powerSensor)
                return;

            const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var handle = gpu.GetType().GetField("_nvmlDevice", Any | System.Reflection.BindingFlags.Instance);
            var power = gpu.GetType().Assembly.GetType("LibreHardwareMonitor.Interop.NvidiaML")
                ?.GetMethod("NvmlDeviceGetPowerUsage", Any | System.Reflection.BindingFlags.Static);
            var value = powerSensor.GetType().GetProperty("Value", Any | System.Reflection.BindingFlags.Instance);
            if (handle is null || power is null || power.ReturnType != typeof(int?) || value?.SetMethod is null || value.PropertyType != typeof(float?))
                return;

            // A Nullable<NvmlDevice> comes back boxed as the device, or null without one.
            if (handle.GetValue(gpu) is not { } device
                || power.GetParameters() is not [var parameter] || parameter.ParameterType != device.GetType())
                return;

            // Built before the handle is taken: should either fail to bind,
            // the catch below leaves the library reading the card as before.
            // An expression for the call, as its parameter is the library's
            // internal NvmlDevice struct, which no delegate type here can name;
            // the setter binds directly, closed over the sensor.
            var call = System.Linq.Expressions.Expression.Call(
                power, System.Linq.Expressions.Expression.Constant(device, device.GetType()));
            var read = System.Linq.Expressions.Expression.Lambda<Func<int?>>(call).Compile();
            var set = value.SetMethod.CreateDelegate<Action<float?>>(powerSensor);

            handle.SetValue(gpu, null);
            (_readNvmlPower, _setPowerSensor) = (read, set);
        }
        catch
        {
            // Left as it was: slower, but every figure still there.
        }
    }

    /// <summary>The power the library no longer reads itself - see SkipNvidiaPcieTraffic. Under _gate.</summary>
    private void ReadNvidiaPower()
    {
        if (_readNvmlPower is null || _setPowerSensor is null)
            return;

        float? watts = null;   // n/a, like any sensor that stops answering
        try
        {
            // Milliwatts, as the library converts them for its own sensor.
            if (_readNvmlPower() is int milliwatts)
                watts = milliwatts / 1000f;
        }
        catch { }

        try
        {
            _setPowerSensor(watts);
        }
        catch { }
    }

    private void ResolveSensors(string preferredGpu)
    {
        var cpu = _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        var gpu = PickGpu(_computer.Hardware, preferredGpu);

        CpuName = cpu?.Name;
        GpuName = gpu?.Name;

        if (cpu is not null) _polled.Add(cpu);
        if (gpu is not null) _polled.Add(gpu);

        // Made once here, not on every refresh: the read runs every few seconds all day.
        foreach (var device in _polled)
            _polledNames.Add($"{device.HardwareType} sensor update ({device.Name})");

        // A device's sensor list is only populated after its first update.
        foreach (var hardware in _polled)
            hardware.Update();

        // The library keeps a day of every sensor's values by default, and
        // nothing here reads them: megabytes held for no one in a program
        // that runs all day. Each device's sub-devices have sensors too.
        foreach (var hardware in _polled)
            foreach (var part in hardware.SubHardware.Prepend(hardware))
                foreach (var sensor in part.Sensors)
                    sensor.ValuesTimeWindow = TimeSpan.Zero;

        if (cpu is not null)
        {
            // AMD reports "Core (Tctl/Tdie)", Intel reports "CPU Package"; the
            // final fallback is the hottest temperature the chip reports, so an
            // unknown CPU still shows something sensible.
            _cpuTemp = Find(cpu, SensorType.Temperature,
                            "Core (Tctl/Tdie)", "CPU Package", "Package",
                            "Core Average", "Core Max", "CPU Socket")
                       ?? Hottest(cpu);

            _cpuPower = Find(cpu, SensorType.Power, "Package", "CPU Package", "CPU Cores");
            _cpuCoreMax = Find(cpu, SensorType.Load, "CPU Core Max", "Core Max");

            _cpuClocks = Sensors(cpu)
                .Where(s => s.SensorType == SensorType.Clock
                            && s.Name.StartsWith("Core", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            _cpuTemps = Temperatures(cpu);
        }

        if (gpu is not null)
        {
            _gpuTemp = Find(gpu, SensorType.Temperature, "GPU Core", "GPU Package", "Core", "GPU Hot Spot")
                       ?? Hottest(gpu);
            _gpuLoad = Find(gpu, SensorType.Load, "GPU Core", "D3D 3D");
            _gpuMemoryLoad = Find(gpu, SensorType.Load, "GPU Memory", "GPU Memory Used");
            _gpuPower = Find(gpu, SensorType.Power, "GPU Package", "GPU Power", "GPU PPT");

            _gpuTemps = Temperatures(gpu);
        }
    }

    /// <summary>Every temperature sensor a device exposes, in the library's order.</summary>
    private static ISensor[] Temperatures(IHardware hardware)
        => Sensors(hardware).Where(s => s.SensorType == SensorType.Temperature).ToArray();

    /// <summary>
    /// Takes the first CPU-time sample without reporting it. CPU load is a delta
    /// between two samples, so without a baseline the first reading - or the
    /// first one after a long pause - would be meaningless.
    /// </summary>
    public void Prime() => _native.ReadCpuLoad();

    /// <summary>
    /// Takes one reading. Runs on a worker thread - never call from the UI
    /// thread: asking the hardware library for a fresh reading takes tens of
    /// milliseconds, almost all of it inside the graphics driver.
    ///
    /// Load, memory and swap come from Win32 and are read every time, because
    /// they cost microseconds and are the numbers that actually move. The
    /// hardware library's values are reused between refreshes - see
    /// <see cref="RefreshHardware"/> for why that matters.
    /// </summary>
    public SensorSnapshot Read()
    {
        var snapshot = new SensorSnapshot();

        // Each step that calls into Windows or a driver is named for the
        // freeze log - see Activity. A freeze that stopped the whole process
        // pointed at a driver call, and this is where they all are.
        using (Activity.Begin("CPU load and memory read"))
        {
            snapshot.CpuLoad = _native.ReadCpuLoad();
            _native.ReadMemory(snapshot);
        }

        // Windows' own counters, like the two above - none of them touches the
        // hardware library. The lists refresh every few seconds on their own,
        // and name their own step for the freeze log, as the read has its own thread.
        _memoryUsers.Refresh(MemoryListsShown);
        snapshot.TopRamUsers = _memoryUsers.ByRam;
        snapshot.TopCommitUsers = _memoryUsers.ByCommit;

        // Under a lock of its own, which Dispose takes too: closing the PDH
        // query while a read on the worker was inside PdhCollectQueryData
        // could pull it out from under the call. Not _gate - the hardware
        // refresh holds that for up to 75 ms, and the disk has no need to wait.
        lock (_diskGate)
        {
            if (!_diskClosed)
            {
                using (Activity.Begin("disk throughput read"))
                    (snapshot.DiskRead, snapshot.DiskWrite) = _disk.Throughput();
                using (Activity.Begin("disk space read"))
                    _disk.RefreshSpace();
                snapshot.DiskFullest = _disk.Fullest;
                snapshot.Drives = _disk.Drives;
            }
        }

        using (Activity.Begin("network read"))
            (snapshot.NetDown, snapshot.NetUp) = _network.Read();

        if (!_opened)
            return snapshot;

        if (DateTime.UtcNow - _hardwareReadAt >= _hardwareEvery)
            RefreshHardware();

        // Whatever the last refresh found, fresh or not.
        var hardware = _hardware;
        snapshot.CpuTemp = hardware.CpuTemp;
        snapshot.CpuPower = hardware.CpuPower;
        snapshot.CpuClock = hardware.CpuClock;
        snapshot.CpuCoreMax = hardware.CpuCoreMax;
        snapshot.GpuTemp = hardware.GpuTemp;
        snapshot.GpuLoad = hardware.GpuLoad;
        snapshot.GpuMemoryLoad = hardware.GpuMemoryLoad;
        snapshot.GpuPower = hardware.GpuPower;
        snapshot.CpuTemperatures = hardware.CpuTemperatures;
        snapshot.GpuTemperatures = hardware.GpuTemperatures;

        // Here, on the worker, so it sees every tick in order - one watcher,
        // one thread.
        snapshot.CpuThrottledFrom = _throttle.Update(snapshot.CpuLoad, snapshot.CpuTemp, snapshot.CpuClock);

        return snapshot;
    }

    /// <summary>
    /// Asks the hardware library for new values. This is the expensive part of
    /// the program, and the reason it has an interval of its own.
    ///
    /// Measured on this machine: the CPU takes 2.4 ms, and the graphics card
    /// takes <em>75 ms</em> - about 21 ms of CPU with the rest spent blocked
    /// inside NVIDIA's driver, and the thread visits every core on the way,
    /// because per-core registers have to be read from the core that owns them.
    /// None of that is expensive in CPU terms, but talking to the display
    /// driver for 75 ms at a time, next to a game that is also talking to it,
    /// is the one thing here with any real chance of costing a frame.
    ///
    /// Temperatures move over seconds, so there is nothing to gain from asking
    /// every tick. Load and memory, which do move quickly, are not affected -
    /// they come from Win32 and are still read every time.
    /// </summary>
    private void RefreshHardware()
    {
        try
        {
            lock (_gate)
            {
                // Checked again inside the gate: the app may have closed the
                // library while this read was waiting for it.
                if (!_opened)
                    return;

                // Taken once, so one refresh never reads half the card.
                bool gpuPaused = _gpuPaused;

                // One step per device, by name: the CPU's read goes through
                // the sensor driver, the graphics card's through its own
                // driver, and the freeze log has to tell the two apart.
                // The card skipped while its driver is being replaced - see GpuPaused.
                for (int i = 0; i < _polled.Count; i++)
                {
                    if (gpuPaused && IsGpu(_polled[i]))
                        continue;
                    using (Activity.Begin(_polledNames[i]))
                        _polled[i].Update();
                }
                if (!gpuPaused)
                    using (Activity.Begin("NVIDIA power read"))
                        ReadNvidiaPower();

                // While paused, n/a rather than the last figures: those are
                // from before the driver went, and would stand still as though live.
                _hardware = new HardwareValues
                {
                    CpuTemp = _cpuTemp?.Value,
                    CpuPower = _cpuPower?.Value,
                    CpuClock = HighestClock(),
                    CpuCoreMax = _cpuCoreMax?.Value,
                    GpuTemp = gpuPaused ? null : _gpuTemp?.Value,
                    GpuLoad = gpuPaused ? null : _gpuLoad?.Value,
                    GpuMemoryLoad = gpuPaused ? null : _gpuMemoryLoad?.Value,
                    GpuPower = gpuPaused ? null : _gpuPower?.Value,
                    CpuTemperatures = ReadAll(_cpuTemps),
                    GpuTemperatures = gpuPaused ? NamesOnly(_gpuTemps) : ReadAll(_gpuTemps),
                };
            }
        }
        catch (Exception ex)
        {
            StartupError ??= ex.Message;
        }
        finally
        {
            // Even on failure, so a broken sensor cannot turn into a retry
            // every tick.
            _hardwareReadAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// One set of readings from the hardware library, reused until the next
    /// refresh. Replaced wholesale rather than mutated, so a reader on another
    /// thread always sees one consistent set.
    /// </summary>
    private sealed class HardwareValues
    {
        public double? CpuTemp { get; init; }
        public double? CpuPower { get; init; }
        public double? CpuClock { get; init; }
        public double? CpuCoreMax { get; init; }
        public double? GpuTemp { get; init; }
        public double? GpuLoad { get; init; }
        public double? GpuMemoryLoad { get; init; }
        public double? GpuPower { get; init; }
        public IReadOnlyList<SensorReading> CpuTemperatures { get; init; } = Array.Empty<SensorReading>();
        public IReadOnlyList<SensorReading> GpuTemperatures { get; init; } = Array.Empty<SensorReading>();
    }

    /// <summary>
    /// Name and value for a resolved sensor set. The sensors were already read
    /// by the Update above, so this only copies what is there - one small array
    /// per snapshot, and the names are the library's own strings rather than
    /// copies.
    /// </summary>
    private static SensorReading[] ReadAll(ISensor[] sensors)
    {
        if (sensors.Length == 0)
            return Array.Empty<SensorReading>();

        var readings = new SensorReading[sensors.Length];
        for (int i = 0; i < sensors.Length; i++)
            readings[i] = new SensorReading(sensors[i].Name, sensors[i].Value);

        return readings;
    }

    /// <summary>
    /// The list with every value n/a, for a paused card. The names kept, so
    /// the rows under GPU stay put rather than going and coming back - each
    /// change of length re-measures the whole panel.
    /// </summary>
    private static SensorReading[] NamesOnly(ISensor[] sensors)
    {
        if (sensors.Length == 0)
            return Array.Empty<SensorReading>();

        var readings = new SensorReading[sensors.Length];
        for (int i = 0; i < sensors.Length; i++)
            readings[i] = new SensorReading(sensors[i].Name, null);

        return readings;
    }

    private static bool IsGpu(IHardware hardware)
        => hardware.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;

    /// <summary>Fastest core right now - a plain average hides boost behaviour.</summary>
    private double? HighestClock()
    {
        double? best = null;
        foreach (var sensor in _cpuClocks)
            if (sensor.Value is float value && (best is null || value > best))
                best = value;
        return best;
    }

    /// <summary>
    /// Every sensor the library can see, as text. Run "DeskMon.exe --list-sensors"
    /// to dump this to sensors.txt - that's how you find the exact name to use
    /// when adding a metric that isn't in SensorSnapshot yet.
    /// </summary>
    public string DumpSensors()
    {
        var text = new StringBuilder();

        if (StartupError is not null)
            text.AppendLine($"!! sensor library error: {StartupError}").AppendLine();

        foreach (var hardware in _computer.Hardware)
        {
            hardware.Update();
            text.AppendLine($"[{hardware.HardwareType}] {hardware.Name}");

            foreach (var sensor in Sensors(hardware).OrderBy(s => s.SensorType).ThenBy(s => s.Name))
            {
                string value = sensor.Value.HasValue ? sensor.Value.Value.ToString("0.##") : "-";
                text.AppendLine($"    {sensor.SensorType,-12} {sensor.Name,-28} {value}");
            }
            text.AppendLine();
        }

        return text.ToString();
    }

    /// <summary>
    /// Discrete card first - on a desktop Ryzen with integrated graphics the
    /// iGPU shows up too, and its temperature isn't what anyone wants to see.
    /// </summary>
    private static IHardware? PickGpu(IEnumerable<IHardware> hardware, string preferred)
    {
        var gpus = hardware.Where(h => h.HardwareType is HardwareType.GpuNvidia
                                                      or HardwareType.GpuAmd
                                                      or HardwareType.GpuIntel).ToList();
        if (gpus.Count == 0)
            return null;

        var wanted = preferred.ToLowerInvariant() switch
        {
            "nvidia" => HardwareType.GpuNvidia,
            "amd" => HardwareType.GpuAmd,
            "intel" => HardwareType.GpuIntel,
            _ => (HardwareType?)null,
        };

        if (wanted is not null)
            return gpus.FirstOrDefault(g => g.HardwareType == wanted) ?? gpus[0];

        return gpus.FirstOrDefault(g => g.HardwareType == HardwareType.GpuNvidia)
               ?? gpus.FirstOrDefault(g => g.HardwareType == HardwareType.GpuAmd)
               ?? gpus[0];
    }

    /// <summary>First sensor matching one of <paramref name="names"/>, in order.</summary>
    private static ISensor? Find(IHardware hardware, SensorType type, params string[] names)
    {
        foreach (var name in names)
        {
            var match = Sensors(hardware).FirstOrDefault(
                s => s.SensorType == type && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }
        return null;
    }

    private static ISensor? Hottest(IHardware hardware)
        => Sensors(hardware)
            .Where(s => s.SensorType == SensorType.Temperature && s.Value.HasValue)
            .OrderByDescending(s => s.Value!.Value)
            .FirstOrDefault();

    /// <summary>Sensors of the device and of its sub-devices, flattened.</summary>
    private static IEnumerable<ISensor> Sensors(IHardware hardware)
        => hardware.Sensors.Concat(hardware.SubHardware.SelectMany(sub => sub.Sensors));

    public void Dispose()
    {
        // After any read in progress - see Read.
        lock (_diskGate)
        {
            _diskClosed = true;
            _disk.Dispose();
        }

        // Its own lock makes this safe beside a read still in flight - see
        // NativeStats.Dispose. A read after it gets no page file figures.
        _native.Dispose();

        // Waits for an in-flight read to finish first - at most a few
        // milliseconds, and it saves closing the library from underneath one.
        lock (_gate)
        {
            if (!_opened) return;
            try { _computer.Close(); } catch { /* shutting down anyway */ }
            _opened = false;
        }
    }
}
