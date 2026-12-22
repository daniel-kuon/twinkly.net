using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.Core;
using LightShow.Twinkly;

namespace LightShow.App.ViewModels;

/// <summary>One registry device on the devices screen. Every change is saved at once.</summary>
public sealed partial class DeviceItemViewModel : ObservableObject
{
    private readonly DevicesViewModel _owner;

    internal DeviceItemViewModel(DevicesViewModel owner, DeviceInfo info, string status)
    {
        _owner = owner;
        Info = info;
        Status = status;
    }

    public DeviceInfo Info { get; private set; }

    internal void Set(DeviceInfo info)
    {
        Info = info;
        OnPropertyChanged(string.Empty); // every property reads from Info
    }

    /// <summary>Setting an empty name changes nothing.</summary>
    public string Name
    {
        get => Info.Name;
        set
        {
            string n = (value ?? "").Trim();
            if (n.Length > 0 && n != Info.Name) _owner.Put(Info with { Name = n });
            OnPropertyChanged(); // also after a refused name, so the text box shows the kept one again
        }
    }

    /// <summary>Setting something that is not a host name or IP address changes nothing.</summary>
    public string Address
    {
        get => Info.Address;
        set
        {
            string a = (value ?? "").Trim();
            if (a != Info.Address && DevicesViewModel.IsAddress(a)) _owner.ChangeAddress(this, a);
            OnPropertyChanged();
        }
    }

    /// <summary>Always send real-time frames (on), or use the solid-color path for uniform frames (off).</summary>
    public bool FramesOnly
    {
        get => Info.Output == OutputMode.FramesOnly;
        set => _owner.Put(Info with { Output = value ? OutputMode.FramesOnly : OutputMode.Auto });
    }

    public string Summary => $"{Info.PixelCount} LEDs · {Info.Format.ToString().ToUpperInvariant()} · {Info.Address}";

    public string TimingText => Info.Timing is not { } t
        ? "Not measured: frames are sent without a limit. Run the frame-rate test."
        : $"{t.BaseMs:0.#} ms per frame + {t.PerChangedLedMs:0.###} ms per changed LED" +
          (t.FrameMs(Info.PixelCount) > 0 ? $" (about {1000 / t.FrameMs(Info.PixelCount):0.#} fps when every LED changes)" : "") +
          (t.SolidColorMs > 0 ? $"; solid color {t.SolidColorMs:0.#} ms (about {1000 / t.SolidColorMs:0.#} fps)" : "");

    /// <summary>"Connected", "Not connected" or why it could not be reached.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsConnected))] public partial string Status { get; internal set; }
    public bool IsConnected => Status == "Connected";

    /// <summary>The controller's firmware version (at most 20 characters, one line), once it was connected and if its driver knows it.</summary>
    [ObservableProperty] public partial string? Firmware { get; private set; }
    /// <summary>One line (at most 120 characters) when the driver does not know this firmware: frames or movies may not arrive.</summary>
    [ObservableProperty] public partial string? FirmwareNote { get; private set; }

    /// <summary>The device answered: shows that and what it says about itself. The firmware string comes from the
    /// network, so only a short piece of it is shown, on one line.</summary>
    internal void Connected(ILightDevice device)
    {
        Firmware = device.Firmware is { } f ? NetText.OneLine(f, 20) : null;
        FirmwareNote = device.FirmwareNote is { } n ? NetText.OneLine(n, 120) : null;
        Status = "Connected";
    }

    /// <summary>Something is talking to the device; device calls must not overlap.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(IdentifyCommand), nameof(TestColorsCommand), nameof(TestCommand), nameof(RemoveCommand))]
    public partial bool IsBusy { get; internal set; }

    private bool IsFree => !IsBusy;

    [RelayCommand(CanExecute = nameof(IsFree))] private Task ConnectAsync() => _owner.ConnectAsync(this);
    [RelayCommand(CanExecute = nameof(IsFree))] private Task IdentifyAsync() => _owner.IdentifyAsync(this);
    [RelayCommand(CanExecute = nameof(IsFree))] private Task TestColorsAsync() => _owner.TestColorsAsync(this);
    [RelayCommand(CanExecute = nameof(IsFree))] private Task TestAsync() => _owner.OpenTestAsync(this);
    [RelayCommand(CanExecute = nameof(IsFree))] private Task RemoveAsync() => _owner.RemoveAsync(this);
}

/// <summary>The devices screen: the registry of known controllers, finding new ones, and the frame-rate test.
/// Nothing here lights a device except Identify, Test colors and the frame-rate test's Start.</summary>
public sealed partial class DevicesViewModel : PageViewModel
{
    private static readonly TimeSpan DiscoveryTime = TimeSpan.FromSeconds(3), Blink = TimeSpan.FromMilliseconds(300);
    private const int Blinks = 3, ReconnectTries = 3;

    private readonly Workspace _workspace;
    private readonly DeviceSession _session;
    private readonly IDeviceDiscovery _discovery;
    private readonly TimeProvider _time;
    private DeviceRegistry _registry = new();
    private CancellationTokenSource _identify = new(); // cancelled when the screen is left: ends Identify, Test colors and opening the frame-rate test, also one still waiting for the lights or the device
    private Task _identifying = Task.CompletedTask;    // every Identify, Test colors and opening of the frame-rate test that has not ended yet
    private IDisposable? _testLease; // the session's hardware lease, held while the frame-rate test is open
    private int _leases;             // hardware leases this screen holds itself (Identify, Test colors, the frame-rate test)

    public DevicesViewModel(Workspace workspace, DeviceSession session, IDeviceDiscovery discovery, TimeProvider? time = null) : base("Devices", "Setup")
    {
        _workspace = workspace;
        _session = session;
        _discovery = discovery;
        _time = time ?? TimeProvider.System;
        Entered();
    }

    public ObservableCollection<DeviceItemViewModel> Items { get; } = [];

    /// <summary>How long Test colors shows each color. Stay below a second: the device gets each color as one frame,
    /// and a controller falls out of real-time mode when no frame follows for longer.</summary>
    public TimeSpan ColorHold { get; init; } = TimeSpan.FromSeconds(0.7);

    [ObservableProperty] public partial DeviceItemViewModel? Selected { get; set; }
    /// <summary>What went wrong last, or null.</summary>
    [ObservableProperty] public partial string? Notice { get; private set; }
    /// <summary>Progress and outcome of the search.</summary>
    [ObservableProperty] public partial string? Status { get; private set; }
    /// <summary>IP address or host name for <see cref="AddCommand"/>.</summary>
    [ObservableProperty] public partial string NewAddress { get; set; } = "";

    /// <summary>The open frame-rate test; while it is open it replaces the list.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsListShown))] public partial FrameRateTestViewModel? Test { get; private set; }
    public bool IsListShown => Test == null;

    /// <summary>The saved device list could not be read and is still there: nothing may be saved over it, so devices
    /// cannot be added or changed until <see cref="RetryCommand"/> reads it.</summary>
    [ObservableProperty] public partial bool IsReadOnly { get; private set; }

    /// <summary>Reads the device list again after it could not be read.</summary>
    [RelayCommand]
    private void Retry() => Entered();

    /// <summary>Reads the registry again (another screen may have changed it).</summary>
    public override void Entered()
    {
        string? selected = Selected?.Info.Id;
        try
        {
            _registry = _workspace.LoadRegistry();
            if (IsReadOnly) Notice = null;
            IsReadOnly = false;
        }
        catch (InvalidDataException e) when (FileVersion.IsNewer(e))
        {
            // Not damaged: it stays where it is, and nothing is saved over it.
            _registry = new DeviceRegistry();
            IsReadOnly = true;
            Notice = "devices.json is from a newer LightShow: the device list cannot be changed here.";
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _registry = new DeviceRegistry();
            IsReadOnly = true;
            Notice = NetText.OneLine($"The device list could not be read. {e.Message}", 120, "…");
            // A damaged file is moved aside, so the next change can save a new devices.json without losing it.
            if (e is InvalidDataException)
                try
                {
                    File.Move(_workspace.DevicesPath, _workspace.DevicesPath + ".bad", overwrite: true);
                    Notice += " The unreadable file was kept as devices.json.bad.";
                    IsReadOnly = false;
                }
                catch (Exception x) when (x is IOException or UnauthorizedAccessException) { /* stays read-only */ }
            if (IsReadOnly) Notice += " Devices cannot be added or changed until it can be read; press Retry.";
        }

        Items.Clear();
        foreach (var d in _registry.Devices)
        {
            var item = new DeviceItemViewModel(this, d, "Not connected");
            if (_session.Find(d.Id) is { } device) item.Connected(device);
            Items.Add(item);
        }
        Selected = Items.FirstOrDefault(i => i.Info.Id == selected);
    }

    /// <summary>Leaving the screen ends a running test, Identify or Test colors: output stops and the device goes off.</summary>
    public override async Task LeaveAsync()
    {
        var stop = _identify;
        _identify = new CancellationTokenSource(); // for the next visit
        stop.Cancel();
        await _identifying; // never faults; when it ends the devices are off (or do not answer)
        await CloseTestAsync();
    }

    [RelayCommand]
    private async Task CloseTestAsync()
    {
        if (Test is not { } test) return;
        await test.StopAsync(); // never throws
        Test = null;
        Release(ref _testLease);
    }

    /// <summary>Searches the network, then reads every device that answered: new ones are added, a known one gets its
    /// new address and keeps its name and settings.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task DiscoverAsync(CancellationToken ct)
    {
        if (IsReadOnly) return; // the notice says why
        if (Busy() is { } busy)
        {
            Notice = busy;
            return;
        }
        Notice = null;
        Status = "Searching the network…";
        var problems = new List<string>();
        int added = 0;
        try
        {
            // Collected first: reading a device takes a moment, and replies must not wait in the socket past the timeout.
            var found = new List<DiscoveredDevice>();
            await foreach (var d in _discovery.DiscoverAsync(DiscoveryTime, ct)) found.Add(d);

            for (int i = 0; i < found.Count; i++)
            {
                if (Busy() is { } taken) // since the search began: the rest is not read
                {
                    problems.Add(taken);
                    break;
                }
                Status = $"Reading device {i + 1} of {found.Count}…";
                try
                {
                    if (await AddAtAsync(found[i].Driver, found[i].Address, ct)) added++;
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    problems.Add(NetText.OneLine($"{found[i].Name} at {found[i].Address} could not be read: {e.Message}", 120, "…"));
                }
            }
            Status = $"{found.Count} found, {added} new.";
        }
        catch (OperationCanceledException)
        {
            Status = "Search cancelled.";
        }
        catch (Exception e)
        {
            Status = null;
            problems.Add(NetText.OneLine($"The search failed: {e.Message}", 120, "…"));
        }

        if (problems.Count > 0) Notice = string.Join(Environment.NewLine, problems);
    }

    /// <summary>Adds the device at <see cref="NewAddress"/> (for networks where the search finds nothing).</summary>
    [RelayCommand]
    private async Task AddAsync()
    {
        string address = NewAddress.Trim();
        if (address.Length == 0 || IsReadOnly) return; // read-only: the notice says why
        if (!IsAddress(address))
        {
            Notice = $"'{address}' is not an IP address or host name.";
            return;
        }
        if (Busy() is { } busy)
        {
            Notice = busy;
            return;
        }

        try
        {
            Notice = null;
            // ponytail: Twinkly is the only driver; add a driver picker next to the address box with the second one.
            await AddAtAsync(TwinklyDiscovery.Driver, address, default);
            NewAddress = "";
        }
        catch (Exception e)
        {
            Notice = NetText.OneLine($"No device could be read at {address}: {e.Message}", 120, "…");
        }
    }

    internal static bool IsAddress(string text) => Uri.CheckHostName(text) != UriHostNameType.Unknown;

    /// <summary>Why a device cannot be connected, read, moved or removed now, or null: something else holds the hardware
    /// lease (e.g. a bake that goes on after its screen was left), and connecting logs the device in again or closes
    /// it under that. Identify, Test colors and the frame-rate test take the lease themselves instead; while this
    /// screen holds it, its devices are guarded by <see cref="DeviceItemViewModel.IsBusy"/> as before.</summary>
    internal string? Busy() => _leases == 0 && _session.HardwareOwner is { } owner
        ? NetText.OneLine($"'{owner}' is using the lights; try again when it is done.", 120, "…") : null;

    private void Release(ref IDisposable? lease)
    {
        if (lease == null) return;
        lease.Dispose();
        lease = null;
        _leases--;
    }

    /// <summary>True if the device is not to be touched now; its status then says why.</summary>
    private bool Refused(DeviceItemViewModel item)
    {
        if (Busy() is not { } busy) return false;
        item.Status = busy;
        return true;
    }

    /// <summary>Connects to whatever answers at the address and puts it into the registry. True if it was not known.</summary>
    private async Task<bool> AddAtAsync(string driver, string address, CancellationToken ct)
    {
        var device = await _session.ConnectAsync(driver, address, ct: ct);
        // What the device says of itself is the network's word. Its id becomes a key in every file: one that is
        // not a short line of text is no id. Its name is shown in lists and messages: one short line.
        if (device.Id is not { Length: > 0 } id || id != NetText.OneLine(id, 64))
        {
            await _session.DisconnectAsync(device.Id ?? "");
            throw new InvalidDataException("it does not give an id this program can use.");
        }
        var known = _registry.Find(device.Id);
        Selected = Put(known != null
            ? known with { Driver = driver, Address = address, PixelCount = device.PixelCount, Format = device.ColorFormat }
            : new DeviceInfo(device.Id, driver, address, NetText.OneLine(device.Name, 40).Trim() is { Length: > 0 } name ? name : address,
                device.PixelCount, device.ColorFormat));
        Selected.Connected(device);
        return known == null;
    }

    /// <summary>Stores the device in the registry (new or changed), saves, and shows it.</summary>
    internal DeviceItemViewModel Put(DeviceInfo info)
    {
        _registry.AddOrUpdate(info);
        Save();
        var item = Items.FirstOrDefault(i => i.Info.Id == info.Id);
        if (item == null) Items.Add(item = new DeviceItemViewModel(this, info, "Not connected"));
        else item.Set(info);
        return item;
    }

    private void Save()
    {
        if (IsReadOnly) return; // never over a list that could not be read
        try
        {
            _workspace.SaveRegistry(_registry);
            Notice = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Notice = NetText.OneLine($"The device list could not be saved. {e.Message}", 120, "…"); }
    }

    internal void ChangeAddress(DeviceItemViewModel item, string address)
    {
        if (Refused(item)) return; // the old address stays
        Put(item.Info with { Address = address });
        item.Status = "Not connected";
        _ = _session.DisconnectAsync(item.Info.Id); // the connection goes to the old address; closing does not throw
    }

    internal async Task RemoveAsync(DeviceItemViewModel item)
    {
        if (Refused(item)) return;
        _registry.Remove(item.Info.Id);
        Save();
        Items.Remove(item);
        if (Selected == item) Selected = null;
        await _session.DisconnectAsync(item.Info.Id);
    }

    internal Task ConnectAsync(DeviceItemViewModel item) => Refused(item) ? Task.CompletedTask : WithDeviceAsync(item, _ => Task.CompletedTask);

    /// <summary>Blinks the device white a few times so the user sees which one it is, then switches it off.</summary>
    internal Task IdentifyAsync(DeviceItemViewModel item) =>
        ShowAsync(item, "Identify", Enumerable.Range(0, Blinks * 2).Select(i => i % 2 == 0 ? Rgb.White : Rgb.Black), Blink);

    /// <summary>Shows red, green, blue, then white (on RGBW the white channel) for <see cref="ColorHold"/> each, then
    /// switches the device off: which string it is, and whether its colors are right.</summary>
    internal Task TestColorsAsync(DeviceItemViewModel item) =>
        ShowAsync(item, "Test colors", [new Rgb(1, 0, 0), new Rgb(0, 1, 0), new Rgb(0, 0, 1), Rgb.White], ColorHold);

    /// <summary>Lights the whole device in one color after the other, then switches it off. Leaving the screen ends it
    /// (<see cref="LeaveAsync"/> waits until the device is off); one that still waits for the lights then lights nothing.</summary>
    private Task ShowAsync(DeviceItemViewModel item, string owner, IEnumerable<Rgb> colors, TimeSpan hold)
    {
        var stop = _identify.Token; // the visit this press belongs to
        var run = WithDeviceAsync(item, async device =>
        {
            var frame = new Rgb[device.PixelCount];
            try
            {
                foreach (var color in colors)
                {
                    stop.ThrowIfCancellationRequested();
                    Array.Fill(frame, color);
                    await device.SendFrameAsync(frame);
                    await Task.Delay(hold, _time, stop);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally
            {
                await device.SetOffAsync();
            }
        }, owner, ct: stop);
        return Joined(run);
    }

    /// <summary>The run is one <see cref="LeaveAsync"/> waits for.</summary>
    private Task Joined(Task run)
    {
        _identifying = _identifying.IsCompleted ? run : Task.WhenAll(_identifying, run);
        return run;
    }

    /// <summary>Opens the frame-rate test of the device. If the screen is left while the device is still being
    /// reached, no test opens and the lease is given back: nobody would see the test to close it.</summary>
    internal Task OpenTestAsync(DeviceItemViewModel item)
    {
        var visit = _identify.Token; // the visit this press belongs to
        return Joined(WithDeviceAsync(item, device =>
        {
            if (!visit.IsCancellationRequested)
                Test = new FrameRateTestViewModel(device, item.Info, model => Put(item.Info with { Timing = model }), _time,
                    () => _session.ReconnectAsync(item.Info.Id, ReconnectTries));
            return Task.CompletedTask;
        }, owner: "the frame-rate test", keepLease: true, ct: visit)); // held while the test is open: nothing else lights the device meanwhile
    }

    /// <summary>Connects and runs <paramref name="action"/>; failures end up in the item's status. A device that was
    /// connected before is connected again first: its login may have run out or been taken by the Twinkly phone app,
    /// and the device interface has no cheaper question to ask than logging in.</summary>
    /// <param name="owner">For an action that lights the device: the name it holds the session's hardware lease under.</param>
    /// <param name="keepLease">The lease is not given back when the action is done but kept in <see cref="_testLease"/>,
    /// unless <paramref name="ct"/> was cancelled meanwhile.</param>
    /// <param name="ct">Cancelled when the screen is left: ends the wait for the lights and for the device.</param>
    private async Task WithDeviceAsync(DeviceItemViewModel item, Func<ILightDevice, Task> action, string? owner = null, bool keepLease = false,
        CancellationToken ct = default)
    {
        item.IsBusy = true;
        IDisposable? lease = null;
        try
        {
            if (owner != null)
                try
                {
                    lease = await _session.AcquireAsync(owner, ct);
                    _leases++;
                }
                catch (InvalidOperationException e)
                {
                    item.Status = e.Message; // something else is using the lights
                    return;
                }
            bool stale = _session.Find(item.Info.Id) != null;
            item.Status = "Connecting…";
            var device = await _session.ConnectAsync(item.Info.Driver, item.Info.Address, item.Info.Id, ct: ct);
            if (stale) await _session.ReconnectAsync(item.Info.Id, ReconnectTries, ct);
            item.Connected(device);
            if (device.PixelCount != item.Info.PixelCount || device.ColorFormat != item.Info.Format) // e.g. changed in the Twinkly app
                Put(item.Info with { PixelCount = device.PixelCount, Format = device.ColorFormat });
            await action(device);
            if (keepLease && !ct.IsCancellationRequested) (_testLease, lease) = (lease, null);
            if (!IsReadOnly) Notice = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.Status = _session.Find(item.Info.Id) != null ? "Connected" : "Not connected"; // the screen was left; nothing went wrong
        }
        catch (Exception e)
        {
            item.Status = NetText.OneLine($"Not reachable: {e.Message}", 120, "…");
        }
        finally
        {
            Release(ref lease);
            item.IsBusy = false;
        }
    }
}
