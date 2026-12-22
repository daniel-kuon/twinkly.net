using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using LightShow.Core;
using LightShow.Scanning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

/// <summary>The "New lights" page: the wizard's frame and its steps.</summary>
public sealed class SetupWizardTests : IDisposable
{
    private const string SlowToStop = "The last step is slow to stop. If lights are still on, wait a moment.";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-setup-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    /// <summary>The fake network: which device answers at which address.</summary>
    private readonly Dictionary<string, ILightDevice> _net = [];
    private readonly List<DiscoveredDevice> _found = [];
    private readonly List<string> _navigated = [];
    private readonly AppSettings _settings = new();
    private readonly Workspace _ws;
    private readonly DeviceSession _session;
    private readonly OutputEngine _engine;
    private readonly VirtualDevice _aa = new("aa", 8), _bb = new("bb", 6), _cc = new("cc", 4), _wall = new("wall", 60);

    public SetupWizardTests()
    {
        _ws = Workspace.Open(_root);
        _session = new DeviceSession(Create, _time);
        _engine = new OutputEngine(_session, _time, a => a());
    }

    public void Dispose()
    {
        _engine.StopAsync().Wait();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private ILightDevice Create(string driver, string address) =>
        _net.TryGetValue(address, out var d) ? d : new FlakyDevice(new VirtualDevice("nobody", 1)) { FailConnects = int.MaxValue };

    private static DeviceInfo Info(string id, string address, int leds, string? name = null) => new(id, "virtual", address, name ?? id, leds, ColorFormat.Rgb);

    private void Register(DeviceInfo info)
    {
        var r = _ws.LoadRegistry();
        r.AddOrUpdate(info);
        _ws.SaveRegistry(r);
    }

    /// <summary>The device answers at the address and the search finds it.</summary>
    private void OnNetwork(ILightDevice device, string address)
    {
        _net[address] = device;
        _found.Add(new DiscoveredDevice("virtual", address, device.Name));
    }

    /// <summary>aa is known and hangs in installation "x" already; bb and cc are new on the network.</summary>
    private void OneOldTwoNew()
    {
        Register(Info("aa", "10.0.0.1", 8));
        var x = Installation.CreateUnscanned([Info("aa", "10.0.0.1", 8)]);
        x.Name = "x";
        _ws.SaveInstallation("x", x);
        OnNetwork(_aa, "10.0.0.1");
        OnNetwork(_bb, "10.0.0.2");
        OnNetwork(_cc, "10.0.0.3");
    }

    /// <summary>As <c>ScanPageTests.Scanned</c>: the corners of a box; LED 3 was not seen well, LED 5 not at all.</summary>
    private static Installation Scanned(string name, int leds)
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", leds, ColorFormat.Rgb)]);
        inst.Name = name;
        for (int i = 0; i < leds; i++)
            (inst.Leds[i].Position, inst.Leds[i].Status, inst.Leds[i].Confidence) = (new Vector3(i % 2 * 2, i / 2 % 2 * 4, i / 4), LedStatus.Measured, 0.9f);
        (inst.Leds[3].Status, inst.Leds[3].Confidence) = (LedStatus.Uncertain, 0.4f);
        (inst.Leds[5].Status, inst.Leds[5].Confidence) = (LedStatus.Interpolated, 0.3f);
        return inst;
    }

    private SetupWizardViewModel Wizard(TimeSpan? leaveWait = null, ICameraSource? camera = null) => new(_ws, _settings,
        new DevicesViewModel(_ws, _session, new ListDiscovery(_found), _time),
        new ScanPageViewModel(new ScanViewModel(_ws, _settings, camera, _session, _engine, a => a()) { HoldMs = 0, SettleTime = TimeSpan.Zero },
            new CorrectionViewModel(_ws, _settings, _engine, _session, camera, a => a()) { GapFill = GapRig.Fast }),
        hasCamera: camera != null, _navigated.Add) { LeaveWait = leaveWait ?? TimeSpan.FromSeconds(5) };

    /// <summary>The page is shown and its search has ended.</summary>
    private async Task<SetupWizardViewModel> Shown(TimeSpan? leaveWait = null, ICameraSource? camera = null)
    {
        var w = Wizard(leaveWait, camera);
        w.Entered();
        await Searched(w);
        return w;
    }

    /// <summary>A new wall installation of the 60 LEDs of "wall" (reached through <paramref name="lights"/>), on the Scan step.</summary>
    private async Task<SetupWizardViewModel> OnScan(double width = 1, TimeSpan? leaveWait = null, ICameraSource? camera = null, ILightDevice? lights = null)
    {
        OnNetwork(lights ?? _wall, "10.0.0.7");
        var w = await Shown(leaveWait, camera);
        foreach (var l in w.Lights) l.Use = l.Item.Info.Id == "wall";
        await Next(w, SetupStep.Installation);
        (w.Mode, w.WallWidth) = (ScanMode.Wall2D, width);
        await Next(w, SetupStep.Speed);
        await Next(w, SetupStep.Scan);
        return w;
    }

    /// <summary>Captures simulated stops until there is a result (a wall: one). Not saved.</summary>
    private static async Task DemoScan(SetupWizardViewModel w)
    {
        var scan = w.ScanPage.Scan;
        scan.Demo = true;
        for (int i = 0; i < 4 && !scan.HasResult; i++) await scan.AddStopCommand.ExecuteAsync(null);
        Assert.True(scan.HasResult, scan.Status);
    }

    /// <summary>The device of an installation that is there already is known and answers; the wizard is on the Fix
    /// step of that installation.</summary>
    private async Task<SetupWizardViewModel> OnFix(string id, ILightDevice device, ICameraSource? camera = null)
    {
        var info = _ws.LoadInstallation(id).Devices.Single();
        Register(info);
        _net[info.Address] = device;
        var w = await Shown(camera: camera);
        foreach (var l in w.Lights) l.Use = l.Item.Info.Id == info.Id;
        await Next(w, SetupStep.Installation);
        (w.IsNew, w.ExistingChoice) = (false, w.Existing.Single(c => c.Id == id));
        await Next(w, SetupStep.Speed);
        await Next(w, SetupStep.Scan);
        await Next(w, SetupStep.Fix);
        Assert.Equal(id, w.ScanPage.Correction.Selected?.Id);
        return w;
    }

    private Task Searched(SetupWizardViewModel w) => Until(() => !w.Devices.DiscoverCommand.IsRunning, "the search to end");

    private async Task Next(SetupWizardViewModel w, SetupStep to)
    {
        await w.NextCommand.ExecuteAsync(null);
        await Until(() => !w.IsSwitching, "the step to change");
        Assert.Equal(to, w.Step);
    }

    private async Task Until(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Waited in vain for " + what);
            _time.Advance(TimeSpan.FromSeconds(0.1));
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
    }

    private ScanState State(string id) => new InstallationItemViewModel(_ws, id, _ws.LoadInstallation(id), _ws.LoadRegistry()).ScanState;

    private static SetupDevice Row(SetupWizardViewModel w, string id) => w.Lights.Single(l => l.Item.Info.Id == id);

    [AvaloniaFact]
    public async Task Entering_searches_and_ticks_only_devices_in_no_installation()
    {
        OneOldTwoNew();
        var w = Wizard();
        Assert.False(w.IsFirstStart); // a device is known
        Assert.Equal(("New lights", "Setup", SetupStep.Lights), (w.Title, w.Group, w.Step));
        Assert.False(w.Devices.DiscoverCommand.IsRunning); // nothing before the page shows

        w.Entered();
        Assert.False(w.CanGo); // not while it searches
        await Searched(w);

        Assert.True(w.CanGo);
        Assert.Equal(["aa", "bb", "cc"], w.Lights.Select(l => l.Item.Info.Id));
        Assert.Equal([false, true, true], w.Lights.Select(l => l.Use));
        Assert.Equal(["bb", "cc"], w.Ticked.Select(i => i.Info.Id));
        Assert.Equal(["aa", "bb", "cc"], _ws.LoadRegistry().Devices.Select(d => d.Id)); // found devices are kept, as on Devices
        Assert.All(_net.Values.OfType<VirtualDevice>(), d => Assert.Empty(d.SentFrames)); // nothing lit
        Assert.All(_net.Values.OfType<VirtualDevice>(), d => Assert.Empty(d.SolidColors));
        Assert.Null(_session.HardwareOwner);

        // The search runs once per run: coming back to the page does not search again, and keeps a tick that was set.
        Row(w, "aa").Use = true;
        await w.LeaveAsync();
        var late = new VirtualDevice("dd", 2);
        OnNetwork(late, "10.0.0.4");
        w.Entered();
        await Searched(w);
        Assert.Equal(["aa", "bb", "cc"], w.Lights.Select(l => l.Item.Info.Id));
        Assert.All(w.Lights, l => Assert.True(l.Use));
        Assert.Equal(w.Devices.Items, w.Lights.Select(l => l.Item)); // the rows of the device list as it is now
    }

    [AvaloniaFact]
    public async Task Next_on_lights_refuses_a_device_that_does_not_answer_or_has_no_leds()
    {
        Register(Info("bb", "10.0.0.9", 6)); // nothing answers there
        Register(Info("zero", "10.0.0.3", 0));
        _net["10.0.0.3"] = new VirtualDevice("zero", 0);
        var w = await Shown();
        Assert.All(w.Lights, l => Assert.True(l.Use));

        foreach (var l in w.Lights) l.Use = false;
        await w.NextCommand.ExecuteAsync(null);
        Assert.Equal("Tick at least one device.", w.Warning);

        Row(w, "bb").Use = true;
        await w.NextCommand.ExecuteAsync(null);
        Assert.Equal("'bb' did not answer. Is it on and on this Wi-Fi?", w.Warning);

        (Row(w, "bb").Use, Row(w, "zero").Use) = (false, true);
        await w.NextCommand.ExecuteAsync(null);
        Assert.Equal("'zero' reports 0 LEDs. Set its LED count in the Twinkly app, then search again.", w.Warning);

        Assert.Equal(SetupStep.Lights, w.Step);
        Assert.False(w.IsSwitching);
        Assert.Null(w.InstallationId);
        Assert.Empty(_ws.InstallationIds());
    }


    [AvaloniaFact]
    public async Task A_device_list_from_a_newer_release_stops_Next_on_installation_with_a_warning()
    {
        OneOldTwoNew();
        var w = await Shown();
        await Next(w, SetupStep.Installation);
        File.WriteAllText(_ws.DevicesPath, "{\"Version\":99,\"Devices\":[]}");

        await w.NextCommand.ExecuteAsync(null);

        Assert.StartsWith("Not saved: ", w.Warning);
        Assert.Contains("version 99", w.Warning);
        Assert.Equal(SetupStep.Installation, w.Step);
    }
    [AvaloniaFact]
    public async Task Next_on_installation_creates_one_installation_and_shares_it()
    {
        OneOldTwoNew();
        var w = await Shown();
        await Next(w, SetupStep.Installation);
        Assert.Equal("bb", w.Name); // the first ticked device's name
        Assert.True(w.IsNew);
        Assert.Equal(["x"], _ws.InstallationIds()); // nothing written before Next

        await Next(w, SetupStep.Speed);
        string id = Assert.Single(_ws.InstallationIds(), i => i != "x");
        Assert.Equal(id, w.InstallationId);
        Assert.Equal(id, _settings.LastInstallationId);
        var file = _ws.LoadInstallation(id);
        Assert.Equal("bb", file.Name);
        Assert.Equal(["bb", "cc"], file.Devices.Select(d => d.Id)); // the order of the device list
        Assert.Equal(10, file.Leds.Count);
        Assert.Equal((ScanMode.Tree3D, 2.0f), (file.Mode, file.Height));

        // Back and Next again: the same installation, never a second one.
        await w.BackCommand.ExecuteAsync(null);
        Assert.Equal(SetupStep.Installation, w.Step);
        Assert.Equal("bb", w.Name);
        (w.Name, w.TreeHeight) = ("Tree", 3);
        await Next(w, SetupStep.Speed);
        Assert.Equal([id, "x"], _ws.InstallationIds().OrderBy(i => i == "x"));
        file = _ws.LoadInstallation(id);
        Assert.Equal(("Tree", 3f), (file.Name, file.Height));
        Assert.Equal(["bb", "cc"], file.Devices.Select(d => d.Id));

        // A wall: the mode goes into the file of an installation that is not scanned.
        await w.BackCommand.ExecuteAsync(null);
        w.ModeIndex = 1;
        Assert.Equal((ScanMode.Wall2D, false, 1.0), (w.Mode, w.IsTree, w.Size));
        await Next(w, SetupStep.Speed);
        Assert.Equal(ScanMode.Wall2D, _ws.LoadInstallation(id).Mode);
    }

    [AvaloniaFact]
    public async Task Adding_to_a_scanned_installation_warns_and_needs_a_rescan()
    {
        var before = Scanned("A", 8);
        before.Height = 3.5f;
        _ws.SaveInstallation("a", before);
        OnNetwork(_bb, "10.0.0.2");
        var w = await Shown();
        await Next(w, SetupStep.Installation);
        Assert.Null(w.Warning);

        w.IsNew = false;
        await w.NextCommand.ExecuteAsync(null);
        Assert.Equal("Pick an installation.", w.Warning);
        Assert.Equal(SetupStep.Installation, w.Step);
        (w.IsNew, w.Mode, w.WallWidth) = (true, ScanMode.Wall2D, 7); // what a new one would be
        w.IsNew = false;

        w.ExistingChoice = w.Existing.Single(c => c.Id == "a");
        Assert.Equal("'A' is scanned: adding lights means scanning all of it again.", w.Warning);
        w.IsNew = true;
        Assert.Null(w.Warning); // a new one is not that installation
        Assert.Equal((ScanMode.Wall2D, 7.0, true), (w.Mode, w.Size, w.CanPickShape)); // and its shape is back
        w.IsNew = false;
        Assert.Equal((ScanMode.Tree3D, 3.5, false), (w.Mode, w.Size, w.CanPickShape)); // the installation's own shape, to look at

        await Next(w, SetupStep.Speed);
        Assert.Equal(["a"], _ws.InstallationIds());
        Assert.Equal(("a", "a"), (w.InstallationId, _settings.LastInstallationId));
        var file = _ws.LoadInstallation("a");
        Assert.True(file.NeedsRescan);
        Assert.Equal((ScanMode.Tree3D, 3.5f), (file.Mode, file.Height)); // its shape is never the wizard's
        Assert.Equal(["dev", "bb"], file.Devices.Select(d => d.Id));
        Assert.Equal(before.Leds.Select(l => (l.Ref, l.Position, l.Status)), file.Leds.Take(8).Select(l => (l.Ref, l.Position, l.Status)));
        Assert.Equal(Enumerable.Range(0, 6).Select(i => new LedRef("bb", i)), file.Leds.Skip(8).Select(l => l.Ref));
        Assert.All(file.Leds.Skip(8), l => Assert.Equal((LedStatus.Uncertain, 0f), (l.Status, l.Confidence)));

        // The Scan step has what the installation was scanned with, and nothing to ask.
        await Next(w, SetupStep.Scan);
        Assert.Equal(("a", ScanMode.Tree3D, 3.5), (w.ScanPage.Scan.Selected?.Id, w.ScanPage.Scan.Mode, w.ScanPage.Scan.TreeHeight));
        Assert.Null(w.ScanPage.Scan.ConfirmText);

        // Nothing was created by this run: Cancel does not ask, and the installation stays as it is.
        await w.CancelCommand.ExecuteAsync(null);
        Assert.Null(w.ConfirmText);
        Assert.Equal(["a"], _ws.InstallationIds());
    }

    [AvaloniaFact]
    public async Task Adding_to_an_unscanned_wall_keeps_it_a_wall_of_its_width()
    {
        OneOldTwoNew();
        var x = _ws.LoadInstallation("x");
        x.Mode = ScanMode.Wall2D;
        _ws.SaveInstallation("x", x);
        _ws.SaveStops("x", new SavedStops([], [], []) { Mode = ScanMode.Wall2D, Size = 3f });
        var w = await Shown();
        Assert.Equal((ScanMode.Tree3D, 1.0), (w.ScanPage.Scan.Mode, w.ScanPage.Scan.WallWidth)); // as the Scan screen left it
        await Next(w, SetupStep.Installation);
        Assert.Equal((ScanMode.Tree3D, 2.0), (w.Mode, w.Size));

        (w.IsNew, w.ExistingChoice) = (false, w.Existing.Single(c => c.Id == "x"));
        Assert.Equal((ScanMode.Wall2D, 3.0, false), (w.Mode, w.Size, w.CanPickShape));
        await Next(w, SetupStep.Speed);
        Assert.Equal(ScanMode.Wall2D, _ws.LoadInstallation("x").Mode);
        Assert.Equal(["aa", "bb", "cc"], _ws.LoadInstallation("x").Devices.Select(d => d.Id));

        // The Scan step follows the installation, whatever it scanned last.
        await Next(w, SetupStep.Scan);
        Assert.Equal(("x", ScanMode.Wall2D, 3.0), (w.ScanPage.Scan.Selected?.Id, w.ScanPage.Scan.Mode, w.ScanPage.Scan.WallWidth));
        Assert.Null(w.ScanPage.Scan.ConfirmText);
    }

    [AvaloniaFact]
    public async Task Unsaved_stops_of_an_unscanned_installation_keep_their_shape_and_nothing_is_asked()
    {
        OneOldTwoNew();
        var x = _ws.LoadInstallation("x");
        x.Mode = ScanMode.Wall2D; // the file says wall; two stops of a walk around it as a tree were captured and not saved
        _ws.SaveInstallation("x", x);
        var stop = new StopObservations(640, 480, new Dictionary<int, Observation>(), 0);
        _ws.SaveStops("x", new SavedStops(ScanSolver.Chain(x), [stop, stop], [null, null]) { Mode = ScanMode.Tree3D, Size = 2.5f }, draft: true);
        var w = await Shown();
        foreach (var l in w.Lights) l.Use = l.Item.Info.Id == "aa";
        await Next(w, SetupStep.Installation);
        (w.IsNew, w.ExistingChoice) = (false, w.Existing.Single(c => c.Id == "x"));
        await Next(w, SetupStep.Speed);

        await Next(w, SetupStep.Scan);
        var scan = w.ScanPage.Scan;
        Assert.Equal(("x", true, 2), (scan.Selected?.Id, scan.Unsaved, scan.Stops.Count));
        Assert.Equal((ScanMode.Tree3D, 2.5), (scan.Mode, scan.TreeHeight)); // the draft's
        Assert.Null(scan.ConfirmText);
        Assert.NotNull(_ws.LoadStops("x", draft: true));
    }

    [AvaloniaFact]
    public async Task Coming_back_to_the_page_while_next_is_at_work_enters_the_step_once_next_is_done()
    {
        var flaky = new FlakyDevice(_bb);
        OnNetwork(flaky, "10.0.0.2");
        var w = await Shown();
        var row = Row(w, "bb");

        // The device does not answer at once: Next is still asking it (nothing is switching any more).
        flaky.FailConnects = 1;
        var next = w.NextCommand.ExecuteAsync(null);
        Assert.False(next.IsCompleted);
        Assert.True(w.IsSwitching);
        await w.LeaveAsync();
        w.Entered();
        Assert.Same(row, Row(w, "bb")); // not entered under Next
        await Until(() => next.IsCompleted, "Next to end");
        Assert.Equal(SetupStep.Installation, w.Step);
        Assert.Equal("bb", w.Name); // the step it ended on is entered

        // And one that ends where it was: the step is entered then.
        await w.BackCommand.ExecuteAsync(null);
        row = Row(w, "bb");
        flaky.FailConnects = int.MaxValue;
        next = w.NextCommand.ExecuteAsync(null);
        Assert.False(next.IsCompleted);
        await w.LeaveAsync();
        w.Entered();
        Assert.Same(row, Row(w, "bb"));
        await Until(() => next.IsCompleted, "Next to end");
        Assert.Equal(SetupStep.Lights, w.Step);
        Assert.Equal("'bb' did not answer. Is it on and on this Wi-Fi?", w.Warning);
        Assert.NotSame(row, Row(w, "bb"));
        Assert.Equal(w.Devices.Items, w.Lights.Select(l => l.Item));
        Assert.True(w.CanGo);
    }

    [AvaloniaFact]
    public async Task Coming_back_while_cancel_asks_does_not_enter_the_step_again()
    {
        OnNetwork(_bb, "10.0.0.2");
        var w = await Shown();
        await Next(w, SetupStep.Installation);
        await Next(w, SetupStep.Speed);
        await w.Ticked.Single().TestCommand.ExecuteAsync(null);
        await w.Devices.Test!.StartCommand.ExecuteAsync(null);
        await Until(() => _bb.SentFrames.Count > 0, "the first frame");

        await w.CancelCommand.ExecuteAsync(null);
        Assert.NotNull(w.ConfirmText);
        Assert.True(_bb.IsOff);
        int sent = _bb.SentFrames.Count;
        var row = Row(w, "bb");

        await w.LeaveAsync();
        w.Entered();
        Assert.Same(row, Row(w, "bb")); // the step Cancel stopped stays stopped
        Assert.NotNull(w.ConfirmText);
        Assert.False(w.CanUse);
        Assert.Null(w.Devices.Test);
        Assert.Null(_session.HardwareOwner);
        _time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.True(_bb.IsOff);
        Assert.Equal(sent, _bb.SentFrames.Count);

        w.DismissCommand.Execute(null); // "Back" enters it
        Assert.NotSame(row, Row(w, "bb"));
        Assert.Equal(SetupStep.Speed, w.Step);
    }

    [AvaloniaFact]
    public async Task Choosing_existing_after_creating_deletes_the_unscanned_created_one()
    {
        OneOldTwoNew();
        var w = await Shown();
        await Next(w, SetupStep.Installation);
        await Next(w, SetupStep.Speed);
        string created = w.InstallationId!;
        Assert.Contains(created, _ws.InstallationIds());

        await w.BackCommand.ExecuteAsync(null);
        w.IsNew = false;
        w.ExistingChoice = w.Existing.Single(c => c.Id == "x");
        Assert.Null(w.Warning); // x is not scanned
        await Next(w, SetupStep.Speed);

        Assert.Equal(["x"], _ws.InstallationIds()); // the file is gone
        Assert.Equal(("x", "x"), (w.InstallationId, _settings.LastInstallationId));
        Assert.Equal(["aa", "bb", "cc"], _ws.LoadInstallation("x").Devices.Select(d => d.Id)); // added at its end

        await w.CancelCommand.ExecuteAsync(null); // nothing of this run is left to ask about
        Assert.Null(w.ConfirmText);
        Assert.Equal(["Devices"], _navigated);
    }

    [AvaloniaFact]
    public async Task Leaving_a_step_switches_off_what_it_lit_before_the_next_is_entered()
    {
        OnNetwork(_bb, "10.0.0.2");
        var w = await Shown();
        _ = Row(w, "bb").Item.TestColorsCommand.ExecuteAsync(null);
        await Until(() => _bb.SentFrames.Count > 0, "the first color");
        Assert.False(_bb.IsOff);
        Assert.Equal("Test colors", _session.HardwareOwner);

        var next = w.NextCommand.ExecuteAsync(null);
        await Until(() => w.Step == SetupStep.Installation && !w.IsSwitching, "the Installation step");
        Assert.True(_bb.IsOff);
        Assert.Null(_session.HardwareOwner);
        await next;
        int sent = _bb.SentFrames.Count;
        _time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.Equal(sent, _bb.SentFrames.Count); // the color test is over, not waiting
        Assert.True(_bb.IsOff);
    }

    [AvaloniaFact]
    public async Task Next_on_the_lights_step_says_when_another_owner_has_the_lights()
    {
        OnNetwork(_bb, "10.0.0.2");
        var w = await Shown();
        using (await _session.AcquireAsync("Bake", TestContext.Current.CancellationToken)) // a bake that goes on in the background
        {
            await w.NextCommand.ExecuteAsync(null);
            await Until(() => !w.IsSwitching, "the step to settle");
            Assert.Equal(SetupStep.Lights, w.Step);
            Assert.Equal("'Bake' is using the lights; try again when it is done.", w.Warning);
        }
        await Next(w, SetupStep.Installation);
    }

    [AvaloniaFact]
    public async Task A_step_that_is_slow_to_stop_is_waited_for_and_one_that_hangs_does_not_lock_the_wizard()
    {
        var gate = new TaskCompletionSource();
        var slow = new FlakyDevice(_bb) { OffGate = gate.Task };
        OnNetwork(slow, "10.0.0.2");
        var w = await Shown(TimeSpan.FromMilliseconds(300));
        var shell = new ShellViewModel([w], new StartupInfo());
        List<string?> raised = [];
        shell.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.True(shell.CanPickInstallation);
        _ = Row(w, "bb").Item.TestColorsCommand.ExecuteAsync(null);
        await Until(() => _bb.SentFrames.Count > 0, "the first color");

        var next = w.NextCommand.ExecuteAsync(null);
        Assert.True(w.IsSwitching);
        Assert.False(w.CanGo);
        Assert.False(w.CanUse);
        Assert.False(shell.CanPickInstallation); // the shell knows the screen is changing its part
        Assert.Contains(nameof(ShellViewModel.CanPickInstallation), raised);
        Assert.Equal(SetupStep.Lights, w.Step); // not before the lights are off

        await next; // the wait is bounded
        Assert.Equal(SetupStep.Installation, w.Step);
        Assert.Equal(SlowToStop, w.Warning);
        Assert.False(w.IsSwitching);
        Assert.True(shell.CanPickInstallation);
        gate.SetResult();
        await Until(() => _bb.IsOff, "the lights to go off");
    }

    [AvaloniaFact]
    public async Task Speed_step_opens_the_frame_rate_test_in_place_and_back_closes_it()
    {
        OnNetwork(_bb, "10.0.0.2");
        var w = await Shown();
        await Next(w, SetupStep.Installation);
        await Next(w, SetupStep.Speed);
        Assert.Empty(_bb.SentFrames); // getting here lit nothing
        var item = Assert.Single(w.Ticked);

        await item.TestCommand.ExecuteAsync(null);
        var test = w.Devices.Test;
        Assert.NotNull(test);
        Assert.Equal("the frame-rate test", _session.HardwareOwner);
        Assert.Empty(_bb.SentFrames); // opened, not started
        await test.StartCommand.ExecuteAsync(null);
        await Until(() => _bb.SentFrames.Count > 0, "the first frame");

        await w.BackCommand.ExecuteAsync(null);
        await Until(() => !w.IsSwitching, "the step to change");
        Assert.Equal(SetupStep.Installation, w.Step);
        Assert.Null(w.Devices.Test);
        Assert.False(test.IsRunning);
        Assert.True(_bb.IsOff);
        Assert.Null(_session.HardwareOwner);
    }

    [AvaloniaFact]
    public async Task Leaving_the_page_switches_off_and_coming_back_continues_there()
    {
        OnNetwork(_aa, "10.0.0.1");
        OnNetwork(_bb, "10.0.0.2");
        var w = await Shown();
        Row(w, "aa").Use = false;
        await Next(w, SetupStep.Installation);
        w.Name = "Porch";
        await Next(w, SetupStep.Speed);
        await w.Ticked.Single().TestCommand.ExecuteAsync(null);
        await w.Devices.Test!.StartCommand.ExecuteAsync(null);
        await Until(() => _bb.SentFrames.Count > 0, "the first frame");

        await w.LeaveAsync(); // as the shell does when another screen is picked
        Assert.True(_bb.IsOff);
        Assert.Null(w.Devices.Test);
        Assert.Null(_session.HardwareOwner);
        int sent = _bb.SentFrames.Count;

        w.Devices.Entered(); // the Devices screen was looked at meanwhile: its rows are new ones
        w.Entered();
        await Searched(w);
        Assert.Equal(SetupStep.Speed, w.Step);
        Assert.Equal("Porch", w.Name);
        Assert.Equal([false, true], w.Lights.Select(l => l.Use));
        Assert.Same(w.Devices.Items[1], w.Ticked.Single()); // not a row of before
        Assert.Equal(sent, _bb.SentFrames.Count); // coming back lights nothing
        Assert.Empty(_aa.SentFrames);
    }

    [AvaloniaFact]
    public async Task Scan_later_ends_on_done_with_a_summary()
    {
        OnNetwork(_aa, "10.0.0.1");
        OnNetwork(_bb, "10.0.0.2");
        Register(Info("aa", "10.0.0.1", 8) with { Timing = new FrameCostModel(10, 0.2, 30, 0) });
        var w = await Shown();
        await Next(w, SetupStep.Installation);
        (w.Name, w.TreeHeight) = ("Porch", 3);
        await Next(w, SetupStep.Speed);
        await Next(w, SetupStep.Scan);
        Assert.Equal(w.InstallationId, w.ScanPage.Scan.Selected?.Id); // the Scan step is on the wizard's installation
        Assert.Equal((ScanMode.Tree3D, 3.0), (w.ScanPage.Scan.Mode, w.ScanPage.Scan.TreeHeight)); // with the shape of step 2
        Assert.True(w.IsScan);

        await w.ScanLaterCommand.ExecuteAsync(null);
        await Until(() => !w.IsSwitching, "the step to change");
        Assert.Equal(SetupStep.Done, w.Step);
        Assert.Equal(["'Porch': 2 devices, 14 LEDs.", "Not scanned yet.", "Speed tested: 1 of 2 devices.",
            "Move it to a phone with a package (Settings), scan there, move it back."], w.Summary.Split('\n')); // no camera here
        Assert.False(w.NextCommand.CanExecute(null));
        Assert.False(w.BackCommand.CanExecute(null));
        Assert.All(_net.Values.OfType<VirtualDevice>(), d => Assert.Empty(d.SentFrames));

        w.OpenScanCommand.Execute(null);
        w.OpenShowCommand.Execute(null);
        Assert.Equal(["Scan", "Show"], _navigated);
        Assert.Equal(ScanStep.Scan, w.ScanPage.Step);

        // Set up more lights: from the start, and the lights that were just set up are not new any more.
        await w.RestartCommand.ExecuteAsync(null);
        await Searched(w);
        Assert.Equal((SetupStep.Lights, null, ""), (w.Step, w.InstallationId, w.Summary));
        Assert.All(w.Lights, l => Assert.False(l.Use));
        await w.CancelCommand.ExecuteAsync(null); // the installation of the run before is not this run's
        Assert.Null(w.ConfirmText);
        Assert.Single(_ws.InstallationIds());
    }

    [AvaloniaFact]
    public async Task A_scanned_installation_is_summed_up_by_what_the_scan_found()
    {
        _ws.SaveInstallation("a", Scanned("A", 8));
        Register(Info("dev", "10.0.0.5", 8));
        _net["10.0.0.5"] = new VirtualDevice("dev", 8);
        var w = await Shown();
        Assert.False(Row(w, "dev").Use); // a member of "A": not ticked by itself
        Row(w, "dev").Use = true;
        await Next(w, SetupStep.Installation);
        (w.IsNew, w.ExistingChoice) = (false, w.Existing.Single());
        Assert.Null(w.Warning); // its own device: nothing is added
        await Next(w, SetupStep.Speed);
        Assert.False(_ws.LoadInstallation("a").NeedsRescan);
        await Next(w, SetupStep.Scan);
        await w.ScanLaterCommand.ExecuteAsync(null);
        await Until(() => !w.IsSwitching, "the step to change");

        Assert.Equal(["'A': 1 devices, 8 LEDs.", "6 measured, 1 uncertain, 1 not seen, 0 by hand.", "Speed tested: 0 of 1 devices."], w.Summary.Split('\n'));
    }

    [AvaloniaFact]
    public async Task Cancel_before_anything_was_written_ends_without_asking()
    {
        OnNetwork(_bb, "10.0.0.2");
        var w = await Shown();
        await Next(w, SetupStep.Installation);
        w.Name = "Nothing yet";

        await w.CancelCommand.ExecuteAsync(null);

        Assert.Null(w.ConfirmText);
        Assert.Equal(["Devices"], _navigated);
        Assert.Equal(SetupStep.Lights, w.Step);
        Assert.Equal("", w.Name);
        Assert.Empty(_ws.InstallationIds());
        Assert.Equal(["bb"], _ws.LoadRegistry().Devices.Select(d => d.Id)); // the device list is kept
    }

    [AvaloniaFact]
    public async Task Cancel_after_creating_asks_keep_or_delete()
    {
        OnNetwork(_bb, "10.0.0.2");
        var w = await Shown();
        await Next(w, SetupStep.Installation);
        await Next(w, SetupStep.Speed);
        string kept = w.InstallationId!;
        await w.Ticked.Single().TestCommand.ExecuteAsync(null);
        Assert.NotNull(w.Devices.Test);

        await w.CancelCommand.ExecuteAsync(null);
        Assert.Equal("Keep 'bb' to finish later, or delete it?", w.ConfirmText);
        Assert.Null(w.Devices.Test); // the step is stopped first
        Assert.Null(_session.HardwareOwner);
        Assert.False(w.CanUse);
        Assert.False(w.NextCommand.CanExecute(null));
        Assert.Empty(_navigated);

        w.DismissCommand.Execute(null); // "Back": the wizard goes on where it was
        Assert.Null(w.ConfirmText);
        Assert.Equal((SetupStep.Speed, kept), (w.Step, w.InstallationId));
        Assert.True(w.NextCommand.CanExecute(null));

        await w.CancelCommand.ExecuteAsync(null);
        w.KeepCommand.Execute(null);
        Assert.Null(w.ConfirmText);
        Assert.Equal(["Devices"], _navigated);
        Assert.Equal((SetupStep.Lights, null), (w.Step, w.InstallationId));
        Assert.Equal("bb", _ws.LoadInstallation(kept).Name); // the file stays
        Assert.Equal(kept, _settings.LastInstallationId);

        // The next run, ended with Delete.
        w.Entered();
        await Searched(w);
        Assert.False(Row(w, "bb").Use); // it hangs in the kept installation now
        Row(w, "bb").Use = true;
        await Next(w, SetupStep.Installation);
        w.Name = "Second";
        await Next(w, SetupStep.Speed);
        string second = w.InstallationId!;
        Assert.NotEqual(kept, second);
        _ws.SaveStops(second, new SavedStops([], [], []));
        _ws.SaveStops(second, new SavedStops([], [], []), draft: true);
        Assert.NotNull(_ws.LoadStops(second, draft: true));

        await w.CancelCommand.ExecuteAsync(null);
        Assert.Equal("Keep 'Second' to finish later, or delete it?", w.ConfirmText);
        w.DeleteCommand.Execute(null);

        Assert.Null(w.ConfirmText);
        Assert.Equal([kept], _ws.InstallationIds());
        Assert.Null(_ws.LoadStops(second));
        Assert.Null(_ws.LoadStops(second, draft: true));
        Assert.Null(_settings.LastInstallationId);
        Assert.Equal(["Devices", "Devices"], _navigated);
        Assert.Equal((SetupStep.Lights, null), (w.Step, w.InstallationId));
        Assert.Equal(["bb"], _ws.LoadRegistry().Devices.Select(d => d.Id)); // devices are never undone
    }

    [AvaloniaFact]
    public async Task Every_hint_and_warning_is_at_most_120_characters()
    {
        string name = new string('N', 200) + "\nx";
        Register(Info("gone", "10.0.0.9", 6, name)); // nothing answers there
        Register(Info("zero", "10.0.0.3", 0, name));
        Register(Info("bb", "10.0.0.2", 6, name));
        _net["10.0.0.3"] = new VirtualDevice("zero", 0);
        _net["10.0.0.2"] = _bb;
        _ws.SaveInstallation("a", Scanned(name, 8));
        var w = await Shown();
        List<string> seen = [];
        void Check(string? text, string start)
        {
            Assert.NotNull(text);
            Assert.StartsWith(start, text);
            Assert.True(text.Length <= 120, text);
            Assert.DoesNotContain('\n', text);
            Assert.DoesNotContain('\r', text);
            seen.Add(text);
        }
        async Task Warns(string start)
        {
            await w.NextCommand.ExecuteAsync(null);
            Check(w.Warning, start);
        }
        void Tick(string id)
        {
            foreach (var l in w.Lights) l.Use = l.Item.Info.Id == id;
        }

        Tick("");
        Check(w.Hint, "Tick the lights");
        await Warns("Tick at least");
        Tick("gone");
        await Warns("'NNN");
        Assert.EndsWith("did not answer. Is it on and on this Wi-Fi?", w.Warning);
        Tick("zero");
        await Warns("'NNN");
        Assert.EndsWith("reports 0 LEDs. Set its LED count in the Twinkly app, then search again.", w.Warning);
        Tick("bb");
        await Next(w, SetupStep.Installation);
        Assert.Null(w.Warning);
        Check(w.Hint, "Where do these lights hang?");
        Assert.Equal(new string('N', 40), w.Name); // cut, without a mark: it is a name to keep

        w.IsNew = false;
        await Warns("Pick an installation.");
        w.ExistingChoice = w.Existing.Single();
        Check(w.Warning, "'NNN");
        Assert.EndsWith("is scanned: adding lights means scanning all of it again.", w.Warning);

        // The folder is gone (a file in its place): the save fails with the system's own, long message.
        (w.IsNew, w.Name, w.Mode) = (true, new string('M', 200), ScanMode.Wall2D);
        Directory.Delete(_ws.InstallationsFolder, true);
        File.WriteAllText(_ws.InstallationsFolder, "");
        await Warns("Not saved: ");
        Assert.DoesNotContain(_root, w.Warning); // the reason, not the way to the folder
        Assert.Contains(".json", w.Warning); // the file's name follows the reason
        Assert.Equal(SetupStep.Installation, w.Step);
        Assert.Null(w.InstallationId);
        File.Delete(_ws.InstallationsFolder);
        Directory.CreateDirectory(_ws.InstallationsFolder);

        await Next(w, SetupStep.Speed);
        Check(w.Hint, "Optional:");
        await w.CancelCommand.ExecuteAsync(null);
        Check(w.ConfirmText, "Keep 'MMM");
        w.DismissCommand.Execute(null);
        await Next(w, SetupStep.Scan);
        Check(w.Hint, "No camera here: press Scan later");
        await Warns("Capture and save a scan first, or press Scan later.");
        await DemoScan(w);
        await Next(w, SetupStep.Fix);
        Check(w.Hint, "4 LEDs need a look. Fix automatically, then check the rest in the list."); // of the 6 the simulated camera saw
        await Next(w, SetupStep.Check);
        Check(w.Hint, "Switch the slice on and move it");
        await Next(w, SetupStep.Done);
        Check(w.Hint, "Ready.");
        Assert.All(w.Summary.Split('\n'), line => Check(line, ""));
        Assert.Equal(seen.Count, seen.Distinct().Count()); // every one of them was a text of its own
    }

    // ----- Scan, Fix, Check -----

    private const string ScanFirst = "Capture and save a scan first, or press Scan later.";

    [AvaloniaFact]
    public async Task Next_on_scan_pushes_the_shape_from_step_two()
    {
        var w = await OnScan(width: 1.5);
        var scan = w.ScanPage.Scan;
        Assert.Equal((w.InstallationId, ScanMode.Wall2D, 1.5), (scan.Selected?.Id, scan.Mode, scan.WallWidth));
        Assert.Null(scan.ConfirmText);
        Assert.True(w.IsScan);
        Assert.Empty(_wall.SentFrames); // nothing lit by getting here

        // Once: what is set on the Scan step afterwards is the Scan step's.
        scan.WallWidth = 2;
        await w.BackCommand.ExecuteAsync(null);
        await Next(w, SetupStep.Scan);
        Assert.Equal(2, scan.WallWidth);
        // Until step 2 says something else.
        await w.BackCommand.ExecuteAsync(null);
        await w.BackCommand.ExecuteAsync(null);
        w.WallWidth = 3;
        await Next(w, SetupStep.Speed);
        await Next(w, SetupStep.Scan);
        Assert.Equal(3, scan.WallWidth);
    }

    [AvaloniaFact]
    public async Task Next_on_scan_saves_an_unsaved_result_and_stays_without_one()
    {
        var w = await OnScan();
        var scan = w.ScanPage.Scan;
        string id = w.InstallationId!;

        await w.NextCommand.ExecuteAsync(null); // no stop
        Assert.Equal((ScanFirst, SetupStep.Scan), (w.Warning, w.Step));
        Assert.Equal(ScanState.Unscanned, State(id));

        await DemoScan(w);
        Assert.True(scan.Unsaved);
        Assert.Equal(ScanState.Unscanned, State(id)); // capturing saves nothing
        await Next(w, SetupStep.Fix);
        Assert.Null(w.Warning);
        Assert.False(scan.Unsaved);
        var file = _ws.LoadInstallation(id);
        Assert.Equal((ScanState.Scanned, ScanMode.Wall2D), (State(id), file.Mode));
        Assert.True(_ws.LoadStops(id)!.Demo);
        Assert.Equal(id, w.ScanPage.Correction.Selected?.Id);
        Assert.Empty(_wall.SentFrames); // the demo does not touch the real lights
        Assert.Empty(_wall.SolidColors);

        // Back and Next again: it is saved, nothing is asked or written again.
        var written = File.GetLastWriteTimeUtc(Path.Combine(_ws.InstallationsFolder, id + ".json"));
        await w.BackCommand.ExecuteAsync(null);
        await Until(() => !w.IsSwitching, "the step to change");
        Assert.Equal(SetupStep.Scan, w.Step);
        await Next(w, SetupStep.Fix);
        Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(_ws.InstallationsFolder, id + ".json")));
    }

    [AvaloniaFact]
    public async Task A_question_the_save_raises_stays_on_the_scan_step()
    {
        var real = Installation.CreateUnscanned([Info("wall", "10.0.0.7", 60)]);
        real.Name = "Real";
        for (int i = 0; i < 60; i++) (real.Leds[i].Position, real.Leds[i].Status, real.Leds[i].Confidence) = (new Vector3(i, 0, 0), LedStatus.Measured, 0.9f);
        real.Mode = ScanMode.Wall2D;
        _ws.SaveInstallation("real", real);
        Register(Info("wall", "10.0.0.7", 60));
        _net["10.0.0.7"] = _wall;
        var w = await Shown();
        Row(w, "wall").Use = true;
        await Next(w, SetupStep.Installation);
        (w.IsNew, w.ExistingChoice) = (false, w.Existing.Single());
        await Next(w, SetupStep.Speed);
        await Next(w, SetupStep.Scan);
        await DemoScan(w);

        await w.NextCommand.ExecuteAsync(null); // a demo result over a real scan: asked first
        Assert.Equal(SetupStep.Scan, w.Step);
        Assert.StartsWith("This installation has a real scan.", w.ScanPage.Scan.ConfirmText);
        Assert.Equal("Answer the question first.", w.Warning);
        Assert.Equal(new Vector3(7, 0, 0), _ws.LoadInstallation("real").Leds[7].Position);

        await w.ScanPage.Scan.ConfirmCommand.ExecuteAsync(null);
        await Next(w, SetupStep.Fix);
        Assert.NotEqual(new Vector3(7, 0, 0), _ws.LoadInstallation("real").Leds[7].Position);
    }

    [AvaloniaFact]
    public async Task Unsaved_stops_of_another_installation_are_asked_about_not_lost()
    {
        var other = Installation.CreateUnscanned([Info("other", "10.0.0.8", 30)]);
        other.Name = "B";
        _ws.SaveInstallation("b", other);
        OnNetwork(_wall, "10.0.0.7");
        var w = Wizard();
        var scan = w.ScanPage.Scan;
        // The Scan screen holds an unsaved (simulated) stop of "b".
        _settings.LastInstallationId = "b";
        w.ScanPage.Entered();
        (scan.Mode, scan.Demo) = (ScanMode.Wall2D, true);
        await scan.AddStopCommand.ExecuteAsync(null);
        Assert.Equal(("b", true, true), (scan.Selected?.Id, scan.Unsaved, scan.HasResult));
        await w.ScanPage.LeaveAsync();

        w.Entered();
        await Searched(w);
        await Next(w, SetupStep.Installation);
        (w.Mode, w.WallWidth) = (ScanMode.Wall2D, 1.5);
        await Next(w, SetupStep.Speed);
        await Next(w, SetupStep.Scan);
        string id = w.InstallationId!;

        Assert.StartsWith("Leave this installation? Its 1 unsaved view", scan.ConfirmText);
        Assert.Equal("b", scan.Selected?.Id); // still there, with what it has
        await w.NextCommand.ExecuteAsync(null);
        Assert.Equal((SetupStep.Scan, "Answer the question first."), (w.Step, w.Warning)); // nothing is saved into "b" from here
        Assert.True(scan.Unsaved);
        Assert.True(scan.HasResult);
        Assert.NotNull(scan.ConfirmText);
        Assert.Equal(ScanState.Unscanned, State("b"));
        Assert.Null(_ws.LoadStops("b"));

        // No: the Scan step stays on "b". Next does not leave the user there: it asks again.
        scan.DismissCommand.Execute(null);
        Assert.Null(scan.ConfirmText);
        Assert.Equal("b", scan.Selected?.Id);
        await w.NextCommand.ExecuteAsync(null);
        Assert.Equal((SetupStep.Scan, "Answer the question first."), (w.Step, w.Warning));
        Assert.StartsWith("Leave this installation? Its 1 unsaved view", scan.ConfirmText);
        Assert.Equal(("b", true), (scan.Selected?.Id, scan.Unsaved)); // still nothing lost
        Assert.Equal(ScanState.Unscanned, State("b"));

        // Yes: the Scan step is on the wizard's installation, with the shape of step 2.
        await scan.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal((id, false, ScanMode.Wall2D, 1.5), (scan.Selected?.Id, scan.Unsaved, scan.Mode, scan.WallWidth));
        await DemoScan(w);
        await Next(w, SetupStep.Fix);
        Assert.Equal(ScanState.Scanned, State(id));
        Assert.Equal(ScanState.Unscanned, State("b"));
    }

    [AvaloniaFact]
    public async Task Changing_devices_after_the_scan_needs_a_new_scan()
    {
        OnNetwork(_cc, "10.0.0.3");
        var w = await OnScan();
        string id = w.InstallationId!;
        await DemoScan(w);
        await Next(w, SetupStep.Fix);
        Assert.Equal(["wall"], _ws.LoadInstallation(id).Devices.Select(d => d.Id));

        while (w.Step != SetupStep.Lights)
        {
            await w.BackCommand.ExecuteAsync(null);
            await Until(() => !w.IsSwitching, "the step to change");
        }
        Row(w, "cc").Use = true;
        await Next(w, SetupStep.Installation);
        await Next(w, SetupStep.Speed);
        var file = _ws.LoadInstallation(id);
        Assert.Equal(["cc", "wall"], file.Devices.Select(d => d.Id).Order());
        Assert.Equal(ScanState.NeedsRescan, State(id));
        await Next(w, SetupStep.Scan);

        await w.NextCommand.ExecuteAsync(null); // the scan there is does not cover the new lights
        Assert.Equal((SetupStep.Scan, ScanFirst), (w.Step, w.Warning));
        Assert.False(w.ScanPage.Scan.HasResult);

        await DemoScan(w);
        await Next(w, SetupStep.Fix);
        file = _ws.LoadInstallation(id);
        Assert.Equal((64, ScanState.Scanned), (file.Leds.Count, State(id)));
    }

    [AvaloniaFact]
    public async Task Fix_automatically_places_strays_and_saves_without_a_camera()
    {
        _ws.SaveInstallation("line", TestScans.Line());
        var device = new VirtualDevice("dev", 20);
        var w = await OnFix("line", device);
        var correction = w.ScanPage.Correction;
        Assert.False(w.HasCamera);
        Assert.Equal("2 LEDs need a look. Fix automatically, then check the rest in the list.", w.Hint);
        Assert.True(w.FixAllCommand.CanExecute(null));
        correction.SelectedIndex = 5;
        correction.NudgeCommand.Execute("Y-"); // a correction by hand that is not saved yet
        Assert.True(correction.IsDirty);

        await w.FixAllCommand.ExecuteAsync(null);

        var file = _ws.LoadInstallation("line");
        Assert.Equal((new Vector3(1, 0, 0), LedStatus.Interpolated), (file.Leds[10].Position, file.Leds[10].Status)); // saved
        Assert.Equal(LedStatus.Manual, file.Leds[5].Status);
        Assert.False(correction.IsDirty);
        Assert.Empty(device.SentFrames); // nothing lit
        Assert.Empty(device.SolidColors);
        Assert.Null(_session.HardwareOwner);
        Assert.Equal("1 stray LEDs put between their neighbours.", w.FixStatus); // what was done stays to read, under "Saved."
        Assert.Equal("Saved.", correction.Status);
        Assert.Equal("1 LEDs need a look. Fix automatically, then check the rest in the list.", w.Hint);

        // Undo takes the strays back; Next saves what is pending.
        correction.UndoCommand.Execute(null);
        Assert.True(correction.IsDirty);
        await Next(w, SetupStep.Check);
        Assert.False(correction.IsDirty);
        Assert.Equal((new Vector3(1, 3, 0), LedStatus.Uncertain), (_ws.LoadInstallation("line").Leds[10].Position, _ws.LoadInstallation("line").Leds[10].Status));
        Assert.False(w.FixAllCommand.CanExecute(null)); // the Fix step's
    }

    [AvaloniaFact]
    public async Task Fix_automatically_fills_gaps_with_the_camera()
    {
        var rig = GapRig.Wall();
        var camera = rig.Camera();
        _ws.SaveInstallation("wall", rig.Inst);
        var w = await OnFix("wall", rig.Lights, camera);
        Assert.True(w.HasCamera);
        Assert.Equal("20 LEDs need a look. Fix automatically, then check the rest in the list.", w.Hint);
        Assert.Empty(rig.Device.SentFrames); // nothing lit before the press
        Assert.False(camera.IsRunning);
        List<string?> raised = [];
        w.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await w.FixAllCommand.ExecuteAsync(null);

        var file = _ws.LoadInstallation("wall");
        Assert.All(rig.Gaps, g => Assert.Equal(LedStatus.Measured, file.Leds[g].Status));
        Assert.All(rig.Gaps, g => Assert.True(Vector3.Distance(file.Leds[g].Position, rig.Truth[g]) <= rig.PixelSize));
        Assert.False(w.ScanPage.Correction.IsDirty);
        Assert.True(rig.Device.IsOff);
        Assert.NotEmpty(rig.Device.SentFrames);
        Assert.False(camera.IsRunning);
        Assert.Null(_session.HardwareOwner);
        Assert.StartsWith("20 LEDs placed.", w.FixStatus);
        Assert.EndsWith(" No stray LEDs.", w.FixStatus);
        Assert.InRange(w.FixStatus!.Length, 1, 120);
        Assert.Equal("Nothing to fix: every LED was found.", w.Hint);
        Assert.Contains(nameof(w.Hint), raised);
    }

    [AvaloniaFact]
    public async Task Back_during_fix_automatically_switches_the_lights_off_first()
    {
        var rig = GapRig.Wall();
        var camera = rig.Camera();
        _ws.SaveInstallation("wall", rig.Inst);
        var w = await OnFix("wall", rig.Lights, camera);
        var correction = w.ScanPage.Correction;
        Func<Task>? act = null;
        Task? acted = null;
        correction.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(correction.Status) && correction.Status.StartsWith("Looking for LED 3 ") && act is { } now) (act, acted) = (null, now());
        };
        async Task<Task> Started()
        {
            var fix = w.FixAllCommand.ExecuteAsync(null);
            while (acted == null && !fix.IsCompleted) await Task.Delay(5, TestContext.Current.CancellationToken);
            Assert.NotNull(acted); // the pass was under way, with a light on
            return fix;
        }
        async Task Stopped(Task fix)
        {
            Assert.True(rig.Device.IsOff);
            Assert.True(fix.IsCompleted);
            Assert.False(correction.FillGapsCommand.IsRunning);
            Assert.False(camera.IsRunning);
            Assert.Null(_session.HardwareOwner);
            int sent = rig.Device.SentFrames.Count;
            _time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(30, TestContext.Current.CancellationToken);
            Assert.Equal(sent, rig.Device.SentFrames.Count);
            Assert.All(rig.Gaps, g => Assert.Equal(LedStatus.Interpolated, _ws.LoadInstallation("wall").Leds[g].Status)); // nothing half done is saved
        }

        // Back: the pass ends and the lights are off before the Scan step can be used.
        act = () => w.BackCommand.ExecuteAsync(null);
        var fix = await Started();
        await acted!;
        await Until(() => w.Step == SetupStep.Scan && !w.IsSwitching, "the Scan step");
        await Stopped(fix);

        // Leaving the page by the navigation: off before the next page is entered; coming back continues on Fix.
        await Next(w, SetupStep.Fix);
        (act, acted) = (w.LeaveAsync, null);
        fix = await Started();
        await acted!;
        await Stopped(fix);
        w.Entered();
        Assert.Equal(SetupStep.Fix, w.Step);
        Assert.Equal("wall", correction.Selected?.Id);
        Assert.True(rig.Device.IsOff); // coming back lights nothing

        // Cancel in the Fix header ends the pass too.
        (act, acted) = (() => { w.FixAllCancelCommand.Execute(null); return Task.CompletedTask; }, null);
        fix = await Started();
        await fix;
        await Stopped(fix);
        Assert.Equal(SetupStep.Fix, w.Step);
    }

    [AvaloniaFact]
    public async Task Fix_and_check_hints_follow_the_installation()
    {
        const string treeCheck = "Stand where you did not scan from, then Capture and check.";
        const string wallCheck = "Switch the slice on and move it: the lit band should stay clean.";
        _ws.SaveInstallation("line", TestScans.Line());
        var flat = TestScans.Line("flat");
        flat.Mode = ScanMode.Wall2D;
        foreach (int i in new[] { 5, 10 }) (flat.Leds[i].Position, flat.Leds[i].Status) = (new Vector3(i * 0.1f, 0, 0), LedStatus.Measured);
        _ws.SaveInstallation("flat", flat);

        var w = await OnFix("line", new VirtualDevice("dev", 20));
        var correction = w.ScanPage.Correction;
        Assert.Equal("2 LEDs need a look. Fix automatically, then check the rest in the list.", w.Hint);
        List<string?> raised = [];
        w.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        correction.SelectedIndex = 5;
        correction.MarkCorrectCommand.Execute(null);
        Assert.Equal("1 LEDs need a look. Fix automatically, then check the rest in the list.", w.Hint);
        Assert.Contains(nameof(w.Hint), raised); // as it happens
        correction.SelectedIndex = 10;
        correction.MarkCorrectCommand.Execute(null);
        Assert.Equal("Nothing to fix: every LED was found.", w.Hint);
        await Next(w, SetupStep.Check);
        Assert.Equal(treeCheck, w.Hint);
        await w.LeaveAsync();

        var w2 = await OnFix("flat", new VirtualDevice("flat", 20));
        Assert.Equal("Nothing to fix: every LED was found.", w2.Hint);
        await Next(w2, SetupStep.Check);
        Assert.Equal(wallCheck, w2.Hint);
    }

    [AvaloniaFact]
    public async Task Without_a_camera_the_scan_hint_says_scan_later()
    {
        var w = await OnScan();
        Assert.Equal("No camera here: press Scan later and scan on a phone.", w.Hint);
        await w.LeaveAsync();
    }

    [AvaloniaFact]
    public async Task Wizard_rows_keep_their_buttons_near_the_name()
    {
        OnNetwork(_bb, "10.0.0.2");
        var w = await Shown();
        var window = new Window { Width = 1400, Height = 800, Content = new SetupWizardView { DataContext = w } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var test = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == "Test colors");
        Assert.True(test.TranslatePoint(new Avalonia.Point(test.Bounds.Width, 0), window)!.Value.X <= 920);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Without_a_camera_scan_later_ends_with_the_package_route()
    {
        const string route = "Move it to a phone with a package (Settings), scan there, move it back.";
        var w = await OnScan();
        Assert.False(w.HasCamera);
        Assert.True(w.ScanLaterCommand.CanExecute(null));
        await w.ScanLaterCommand.ExecuteAsync(null);
        await Until(() => !w.IsSwitching, "the step to change");
        Assert.Equal(SetupStep.Done, w.Step);
        Assert.Contains("package", w.Summary);
        Assert.Equal(route, w.Summary.Split('\n')[^1]);
        Assert.Empty(_wall.SentFrames);
        await w.LeaveAsync();

        // With a camera there is nothing to move: the scan is one screen away.
        var withCamera = Wizard(camera: GapRig.Wall().Camera());
        withCamera.Entered();
        await Searched(withCamera);
        Row(withCamera, "wall").Use = true;
        await Next(withCamera, SetupStep.Installation);
        await Next(withCamera, SetupStep.Speed);
        await Next(withCamera, SetupStep.Scan);
        await withCamera.ScanLaterCommand.ExecuteAsync(null);
        await Until(() => !withCamera.IsSwitching, "the step to change");
        Assert.Equal("Not scanned yet.", withCamera.Summary.Split('\n')[1]);
        Assert.DoesNotContain("package", withCamera.Summary);
    }

    [AvaloniaFact]
    public async Task Deleting_what_the_run_created_while_a_capture_is_slow_to_stop_does_not_bring_it_back()
    {
        var codes = CodeBook.Create(60);
        var camera = new FakeCameraSource(_wall, FakeCameraSource.WallFrames(60, codes), codes);
        var gate = new TaskCompletionSource();
        var slow = new FlakyDevice(_wall);
        var w = await OnScan(leaveWait: TimeSpan.FromMilliseconds(300), camera: camera, lights: slow);
        var scan = w.ScanPage.Scan;
        string id = w.InstallationId!;

        // A real capture that has every picture and hangs while switching the lights off.
        slow.OffGate = gate.Task;
        int offs = slow.OffCalls;
        var capture = scan.AddStopCommand.ExecuteAsync(null);
        await Until(() => slow.OffCalls > offs, "the capture to switch off");
        Assert.True(scan.IsBusy);
        Assert.False(w.CancelCommand.CanExecute(null)); // the capture has its own Stop: the wizard's Cancel waits for it

        await w.CancelCommand.ExecuteAsync(null);
        var (warning, question) = (w.Warning, w.ConfirmText);
        w.DeleteCommand.Execute(null);
        var left = (_ws.InstallationIds().Count, scan.Selected, w.ScanPage.Correction.Selected);

        gate.SetResult(); // now the capture ends, with its stop (before anything is asserted: a capture that hangs would hang the test's end)
        await capture;
        await Until(() => _wall.IsOff, "the lights to go off");
        Assert.Equal(SlowToStop, warning);
        Assert.NotNull(question);
        Assert.Equal((0, null, null), left); // deleted, and the Scan step lets go of what is gone
        await scan.SaveCommand.ExecuteAsync(null);
        w.ScanPage.Correction.SaveCommand.Execute(null);
        Assert.Empty(Directory.GetFiles(_ws.InstallationsFolder)); // no installation, no stops, no draft
        Assert.False(scan.Unsaved);
        Assert.Empty(scan.Stops);
        Assert.Equal(["Devices"], _navigated);
    }

    [AvaloniaFact]
    public async Task Deleting_what_the_run_created_drops_corrections_that_are_still_in_the_fix_step()
    {
        var gate = new TaskCompletionSource();
        var slow = new FlakyDevice(_wall);
        var w = await OnScan(leaveWait: TimeSpan.FromMilliseconds(300), lights: slow);
        var correction = w.ScanPage.Correction;
        string id = w.InstallationId!;
        await DemoScan(w);
        await Next(w, SetupStep.Fix);
        correction.SelectedIndex = 0;
        correction.OnLights = true; // the LED blinks on the lights, which are slow to go off
        await Until(() => _wall.SentFrames.Count > 0, "the first frame");
        slow.OffGate = gate.Task;

        await w.CancelCommand.ExecuteAsync(null);
        string? warning = w.Warning;
        correction.MarkCorrectCommand.Execute(null); // a correction that is not saved when the installation goes
        bool dirty = correction.IsDirty;
        w.DeleteCommand.Execute(null);
        var left = (_ws.InstallationIds().Count, correction.Selected, w.ScanPage.Scan.Selected);
        bool dirtyAfter = correction.IsDirty;

        // Whatever still arrives there: the installation is gone and stays gone.
        correction.SelectedIndex = 0;
        correction.MarkCorrectCommand.Execute(null);
        correction.SaveCommand.Execute(null);
        gate.SetResult();
        await Until(() => _wall.IsOff, "the lights to go off");
        Assert.Equal(SlowToStop, warning);
        Assert.Equal((0, null, null), left);
        Assert.Equal((true, false), (dirty, dirtyAfter)); // dropped with the installation, not saved back
        Assert.Empty(Directory.GetFiles(_ws.InstallationsFolder));
        Assert.DoesNotContain(id, _ws.InstallationIds());
    }

    [AvaloniaFact]
    public void First_start_opens_the_wizard_otherwise_devices()
    {
        var first = TestShell.Create(_ws, new AppSettings());
        var wizard = Assert.IsType<SetupWizardViewModel>(first.CurrentPage);
        Assert.True(wizard.IsFirstStart);
        Assert.Same(first.Pages[0], wizard);
        Assert.Equal("Setup", wizard.GroupHeader); // it heads the Setup group
        Assert.Null(first.InstallationPage); // its installation is chosen in step 2: the top bar has no picker
        Assert.Same(first.Pages.OfType<DevicesViewModel>().Single(), wizard.Devices); // the Devices screen's own
        Assert.Same(first.Pages.OfType<ScanPageViewModel>().Single(), wizard.ScanPage);
        Assert.False(wizard.HasCamera);

        Register(Info("aa", "10.0.0.1", 8));
        var later = TestShell.Create(_ws, new AppSettings());
        Assert.IsType<DevicesViewModel>(later.CurrentPage);
        Assert.False(later.Pages.OfType<SetupWizardViewModel>().Single().IsFirstStart);

        // An installation alone is no first start either, nor is a device list that cannot be read.
        string other = _root + "-b";
        try
        {
            var ws = Workspace.Open(other);
            ws.SaveInstallation("x", new Installation { Name = "x" });
            Assert.IsType<DevicesViewModel>(TestShell.Create(ws, new AppSettings()).CurrentPage);
            ws.DeleteInstallation("x");
            File.WriteAllText(ws.DevicesPath, "{ not json");
            Assert.IsType<DevicesViewModel>(TestShell.Create(ws, new AppSettings()).CurrentPage);
        }
        finally { Directory.Delete(other, true); }
    }

    private (Window Window, SetupWizardViewModel Wizard) Show(SetupWizardViewModel w)
    {
        var window = new Window { Width = 1300, Height = 800, Content = new SetupWizardView { DataContext = w } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, w);
    }

    [AvaloniaFact]
    public async Task Enter_in_the_size_box_commits_it_and_the_default_button_goes_on()
    {
        OnNetwork(_bb, "10.0.0.2");
        var (window, w) = Show(await Shown());
        await Next(w, SetupStep.Installation);
        Dispatcher.UIThread.RunJobs();
        var box = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "SizeBox");
        box.Focus();
        box.Text = "1.5";
        window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        await Until(() => w.Step == SetupStep.Speed && !w.IsSwitching, "Next to run after the box was committed");
        Assert.Equal(1.5, w.TreeHeight); // committed first, then Next
    }

    [AvaloniaFact]
    public async Task Size_box_takes_comma_and_point()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        try
        {
            OnNetwork(_bb, "10.0.0.2");
            var (window, w) = Show(await Shown());
            await Next(w, SetupStep.Installation);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(window.GetVisualDescendants().OfType<NumericUpDown>());
            var box = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "SizeBox");
            Assert.True(box.IsEffectivelyVisible);
            void Type(string text)
            {
                box.Focus();
                box.Text = text;
                window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Tab, Avalonia.Input.RawInputModifiers.None); // Enter is the default button's: Next
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Equal("2", box.Text);
            Type("1,5");
            Assert.Equal(1.5, w.TreeHeight);
            Type("2.5");
            Assert.Equal(2.5, w.TreeHeight);
            Assert.Equal("2,5", box.Text);
            Type("0");
            Assert.Equal(0.1, w.TreeHeight);
            Assert.Equal("0,1", box.Text);
            Type("900");
            Assert.Equal(50, w.TreeHeight);

            // The same box is the wall's width when a wall is picked.
            w.ModeIndex = 1;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("1", box.Text);
            Type("0,75");
            Assert.Equal((0.75, 50.0), (w.WallWidth, w.TreeHeight));
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Wall width");
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Classes.Contains("unit") && t.Text == "m");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    [AvaloniaFact]
    public async Task The_step_bar_only_shows_the_step_and_one_step_shows_at_a_time()
    {
        OnNetwork(_bb, "10.0.0.2");
        var (window, w) = Show(await Shown());
        var bar = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "Steps");
        Assert.False(bar.IsHitTestVisible);
        Assert.Contains("segmented", bar.Classes);
        Assert.Equal(["1 Lights", "2 Installation", "3 Speed", "4 Scan", "5 Fix", "6 Check", "7 Done"],
            w.Steps.Select(s => SetupWizardViewModel.StepLabel.Convert(s, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture)));
        string Hint() => window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "Hint").Text!;
        int Clouds() => window.GetVisualDescendants().OfType<LightShow.App.Controls.PointCloudView>().Count(c => c.IsEffectivelyVisible);
        bool Button(string content) => window.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && b.Content as string == content);

        Assert.Equal(SetupStep.Lights, bar.SelectedItem);
        Assert.Equal(w.Hint, Hint());
        Assert.True(Button("Test colors"));
        Assert.Equal(0, Clouds());

        bar.SelectedItem = SetupStep.Done; // whatever moves the bar: the wizard does not follow
        Assert.Equal(SetupStep.Lights, w.Step);

        foreach (var step in w.Steps.Skip(1))
        {
            if (w.Step == SetupStep.Installation) w.ModeIndex = 1; // a wall: one simulated stop is a scan
            if (w.Step == SetupStep.Scan) await DemoScan(w);
            await Next(w, step);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(step, bar.SelectedItem);
            Assert.Equal(w.Hint, Hint());
            Assert.False(Button("Test colors"));
            Assert.Equal(step is SetupStep.Scan or SetupStep.Fix or SetupStep.Check ? 1 : 0, Clouds()); // one 3D view at most
            Assert.Equal(step == SetupStep.Scan, Button("Scan later"));
            Assert.Equal(step == SetupStep.Scan, window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ScanLaterButton").IsEffectivelyVisible);
            // The capture's own button is "Stop capture", and only while one runs: "Cancel" is the wizard's.
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Stop capture");
            if (step == SetupStep.Scan) Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Cancel");
            Assert.Equal(step == SetupStep.Fix, Button("Fix automatically"));
            // "Stop fixing", only while it runs, not a second "Cancel" beside the wizard's.
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Stop fixing");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Command == w.FixAllCancelCommand && b.Content as string != "Stop fixing");
            Assert.Equal(step == SetupStep.Fix, Button("Put strays between neighbours"));
            Assert.Equal(step == SetupStep.Scan, Hint() == "No camera here: press Scan later and scan on a phone."); // there is no camera in this test
            Assert.Equal(step == SetupStep.Done, Button("Set up more lights"));
            Assert.Equal(step != SetupStep.Done, Button("Next"));
            Assert.Equal(step != SetupStep.Done, Button("Cancel"));
        }
    }

    [AvaloniaFact]
    public async Task Close_in_the_frame_rate_test_closes_it_in_the_wizard_too()
    {
        OnNetwork(_bb, "10.0.0.2");
        var (window, w) = Show(await Shown());
        await Next(w, SetupStep.Installation);
        await Next(w, SetupStep.Speed);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(window.GetVisualDescendants().OfType<FrameRateTestView>());
        var open = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Test…");

        open.Command!.Execute(null);
        await Until(() => w.Devices.Test != null, "the test to open");
        Dispatcher.UIThread.RunJobs();
        var view = Assert.Single(window.GetVisualDescendants().OfType<FrameRateTestView>());
        Assert.True(view.IsEffectivelyVisible);
        Assert.False(open.IsEffectivelyVisible); // in place of the list
        var close = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Close (lights off)");
        Assert.Same(w.Devices.CloseTestCommand, close.Command);

        close.Command!.Execute(null);
        await Until(() => w.Devices.Test == null, "the test to close");
        Assert.Null(_session.HardwareOwner);
        Assert.Equal(SetupStep.Speed, w.Step);
    }

    [AvaloniaFact]
    public async Task An_installation_deleted_while_the_wizard_was_left_goes_back_to_step_two()
    {
        var w = await OnScan();
        string id = w.InstallationId!;
        await w.LeaveAsync();
        _ws.DeleteInstallation(id); // on the Installations screen
        _settings.LastInstallationId = null;

        w.Entered();

        Assert.Equal(SetupStep.Installation, w.Step);
        Assert.Null(w.InstallationId);
        Assert.Null(_settings.LastInstallationId); // what is gone is not made the one every screen works on
        Assert.StartsWith("'", w.Warning);
        Assert.EndsWith(" is gone. Pick where these lights hang.", w.Warning);
        Assert.InRange(w.Warning!.Length, 1, 120);
        Assert.Empty(_ws.InstallationIds());

        // Next makes it again, as a new one.
        await Next(w, SetupStep.Speed);
        string made = Assert.Single(_ws.InstallationIds());
        Assert.NotEqual(id, made);
        Assert.Equal(made, w.InstallationId);
        await Next(w, SetupStep.Scan);
        Assert.Equal(made, w.ScanPage.Scan.Selected?.Id);
    }

    [AvaloniaFact]
    public async Task Cancel_that_ends_after_the_page_was_left_does_not_pull_the_user_to_devices()
    {
        OnNetwork(_bb, "10.0.0.2");
        var w = Wizard();
        w.Entered(); // searching: Cancel has to wait for the search to end
        var cancel = w.CancelCommand.ExecuteAsync(null);
        Assert.False(cancel.IsCompleted);
        var left = w.LeaveAsync(); // the user went to another screen meanwhile
        await cancel;
        await left;

        Assert.Empty(_navigated);
        Assert.Equal(SetupStep.Lights, w.Step); // ended all the same: the next visit starts anew
        Assert.Null(w.ConfirmText);
    }

    private void Save(string id, Installation inst, string? name = null)
    {
        inst.Name = name ?? id;
        _ws.SaveInstallation(id, inst);
    }

    [AvaloniaFact]
    public async Task Unfinished_lists_installations_that_still_need_a_scan()
    {
        Save("a", Scanned("a", 8));
        Save("b", Installation.CreateUnscanned([Info("bb", "10.0.0.2", 6)]));
        Save("c", new Installation());
        var changed = Scanned("d", 8);
        changed.NeedsRescan = true;
        Save("d", changed);
        var drafted = Scanned("e", 8);
        Save("e", drafted);
        _ws.SaveStops("e", new SavedStops(ScanSolver.Chain(drafted), [], []), draft: true);
        File.WriteAllText(Path.Combine(_ws.InstallationsFolder, "f.json"), "{ not json"); // not readable: left out

        var w = Wizard();
        Assert.Empty(w.Unfinished); // filled when the Lights step is entered
        w.Entered();
        await Searched(w);
        Assert.Equal(["b", "d", "e"], w.Unfinished.Select(u => u.Id).Order());
        Assert.Null(w.UnfinishedChoice); // nothing is picked for the user
        Assert.False(w.ContinueCommand.CanExecute(null));
        Assert.False(w.NotNowCommand.CanExecute(null));
        Assert.Null(_session.HardwareOwner);

        // Read again every time the step is entered; a choice that is gone is let go.
        w.UnfinishedChoice = w.Unfinished.Single(u => u.Id == "b");
        await w.LeaveAsync();
        _ws.DeleteInstallation("b");
        w.Entered();
        Assert.Equal(["d", "e"], w.Unfinished.Select(u => u.Id).Order());
        Assert.Null(w.UnfinishedChoice);

        // Not now: the one that is picked is not offered again while the app runs, also by another wizard. Nothing is
        // deleted or written.
        w.UnfinishedChoice = w.Unfinished.Single(u => u.Id == "d");
        Assert.True(w.NotNowCommand.CanExecute(null));
        w.NotNowCommand.Execute(null);
        Assert.Equal(["e"], w.Unfinished.Select(u => u.Id));
        Assert.Null(w.UnfinishedChoice);
        await w.LeaveAsync();
        w.Entered();
        Assert.Equal(["e"], w.Unfinished.Select(u => u.Id));
        var again = await Shown();
        Assert.Equal(["e"], again.Unfinished.Select(u => u.Id));
        Assert.Contains("d", _ws.InstallationIds());
        Assert.Equal(ScanState.NeedsRescan, State("d"));

        // Another workspace's installation of the same name is its own.
        string other = _root + "-b";
        try
        {
            var ws = Workspace.Open(other);
            ws.SaveInstallation("d", _ws.LoadInstallation("d"));
            var there = new SetupWizardViewModel(ws, new AppSettings(), new DevicesViewModel(ws, _session, new ListDiscovery([]), _time), w.ScanPage, hasCamera: false);
            there.Entered();
            await Searched(there);
            Assert.Equal(["d"], there.Unfinished.Select(u => u.Id));
            await there.LeaveAsync();
        }
        finally { Directory.Delete(other, true); }
    }

    [AvaloniaFact]
    public async Task Continue_goes_to_scan_with_that_installation()
    {
        Register(Info("aa", "10.0.0.1", 8));
        Register(Info("bb", "10.0.0.2", 6));
        _net["10.0.0.1"] = _aa;
        _net["10.0.0.2"] = _bb;
        var (window, w) = Show(await Shown());
        Button? Continue() => window.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible && b.Content as string == "Continue");
        Assert.Empty(w.Unfinished);
        Assert.Null(Continue()); // nothing to continue: no row
        Assert.False(w.ContinueCommand.CanExecute(null));

        await w.LeaveAsync();
        Save("b", Installation.CreateUnscanned([Info("bb", "10.0.0.2", 6)]));
        w.Entered();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("b", Assert.Single(w.Unfinished).Id);
        Assert.False(w.ContinueCommand.CanExecute(null)); // not before one is picked
        w.UnfinishedChoice = w.Unfinished[0];
        Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Not now" && b.Command == w.NotNowCommand);
        Assert.Equal(["aa"], w.Ticked.Select(t => t.Info.Id)); // the one in no installation
        (w.Mode, w.WallWidth) = (ScanMode.Wall2D, 3); // whatever the Installation step shows
        var scan = w.ScanPage.Scan;
        var (mode, width) = (scan.Mode, scan.WallWidth);
        Assert.NotEqual((ScanMode.Wall2D, 3.0), (mode, width));

        var button = Continue();
        Assert.NotNull(button);
        Assert.Same(w.ContinueCommand, button.Command);
        button.Command!.Execute(null);
        await Until(() => !w.IsSwitching && w.Step != SetupStep.Lights, "the step to change");

        Assert.Equal(SetupStep.Scan, w.Step);
        Assert.Equal("b", scan.Selected!.Id);
        Assert.Equal("b", _settings.LastInstallationId);
        Assert.False(w.IsNew);
        Assert.Equal("b", w.ExistingChoice!.Id);
        Assert.Equal("b", w.InstallationId);
        Assert.Equal(["bb"], w.Ticked.Select(t => t.Info.Id)); // its devices, for the steps Back leads to
        Assert.Equal((mode, width), (scan.Mode, scan.WallWidth)); // no shape is pushed: the Scan step's own values hold
        Assert.Equal(ScanMode.Tree3D, _ws.LoadInstallation("b").Mode); // and the file was not written
        Assert.Null(_session.HardwareOwner);
        Assert.All(new[] { _aa, _bb }, d => Assert.Empty(d.SentFrames));

        // It is not this run's: Cancel ends without asking and keeps it.
        await w.CancelCommand.ExecuteAsync(null);
        Assert.Null(w.ConfirmText);
        Assert.Equal("Devices", _navigated.Last());
        Assert.Contains("b", _ws.InstallationIds());
    }

    /// <param name="desktop">The shell is the window's (desktop) or the view's own (single view, phone).</param>
    [AvaloniaTheory, InlineData(true), InlineData(false)]
    public async Task Set_up_new_lights_on_devices_and_installations_opens_the_wizard(bool desktop)
    {
        Register(Info("aa", "10.0.0.1", 8)); // not a first start
        var shell = TestShell.Create(_ws, _settings);
        var shown = new List<string>();
        shell.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ShellViewModel.CurrentPage)) shown.Add(shell.CurrentPage.Title); };
        Window window = desktop ? new MainWindow { Width = 1300, Height = 800, DataContext = shell }
            : new Window { Width = 1300, Height = 800, Content = new MainView { DataContext = shell } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        // The window shows the page the app starts on. The navigation does not pass through its first entry on the
        // way: the wizard would be entered, search, and be left again.
        Assert.Empty(shown);
        Assert.IsType<DevicesViewModel>(shell.CurrentPage);
        var nav = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "Nav");
        Assert.Same(shell.CurrentPage, nav.SelectedItem);
        Assert.Equal(SelectionMode.AlwaysSelected, nav.SelectionMode);
        Assert.Null(shell.Pages.OfType<DevicesViewModel>().Single().Status); // nothing searched
        foreach (string title in new[] { "Devices", "Installations" })
        {
            shell.NavigateCommand.Execute(title);
            await Until(() => shell.CurrentPage.Title == title && shell.CanInteract, title + " to show");
            Dispatcher.UIThread.RunJobs();
            var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "SetupButton");
            Assert.True(button.IsEffectivelyVisible);
            Assert.Equal("Set up new lights…", button.Content);
            Assert.True(button.Command!.CanExecute(button.CommandParameter));
            button.Command.Execute(button.CommandParameter);
            await Until(() => shell.CurrentPage is SetupWizardViewModel && shell.CanInteract, "the wizard to show");
            var wizard = (SetupWizardViewModel)shell.CurrentPage;
            Assert.Equal(SetupStep.Lights, wizard.Step);
            await Searched(wizard); // the first visit searches, and nothing ends that search
            Assert.NotEqual("Search cancelled.", wizard.Devices.Status);
        }
        await shell.ShutdownAsync();
        window.Close();
    }

    private static string Here([CallerFilePath] string path = "") => path;

    /// <summary>Not a test: draws the wizard's steps into the plan's folder, to look at.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshot_of_the_setup_wizard_step</c>.</summary>
    [AvaloniaTheory, InlineData(SetupStep.Lights), InlineData(SetupStep.Installation), InlineData(SetupStep.Speed), InlineData(SetupStep.Scan),
     InlineData(SetupStep.Fix), InlineData(SetupStep.Check), InlineData(SetupStep.Done), InlineData(SetupStep.Lights, true)]
    public async Task Screenshot_of_the_setup_wizard_step(SetupStep step, bool unfinished = false)
    {
        if (!TestAppBuilder.Renders) Assert.Skip($"Set {TestAppBuilder.RenderVariable}=1 to draw the screenshots.");
        string folder = TestAppBuilder.ShotPath("2026-12-22-setup-wizard");
        OnNetwork(new NotedDevice(new VirtualDevice("Tree string", 250), "2.8.6", null), "192.168.1.40");
        OnNetwork(new NotedDevice(new VirtualDevice("Window curtain", 190, ColorFormat.Rgbw), "3.1.0", "Firmware 3.1.0 is new to LightShow: frames or movies may not arrive."), "192.168.1.41");
        if (unfinished) // set up earlier and not scanned: step 1 offers to continue (and the app does not start on the wizard)
        {
            Save("balcony", Installation.CreateUnscanned([Info("balcony", "192.168.1.30", 100, "Balcony rail")]), "Balcony rail");
            Save("shed", Installation.CreateUnscanned([Info("shed", "192.168.1.31", 50, "Shed")]), "Shed");
        }
        var shell = App.ConfigureServices(_ws, _settings)
            .AddSingleton<TimeProvider>(_time)
            .AddSingleton<DeviceFactory>(Create)
            .AddSingleton<IDeviceDiscovery>(new ListDiscovery(_found))
            .BuildServiceProvider().GetRequiredService<ShellViewModel>();
        var window = new Window { Width = 1400, Height = 860, Content = new MainView { DataContext = shell } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        if (unfinished) shell.NavigateCommand.Execute("New lights");
        await Until(() => shell.CurrentPage is SetupWizardViewModel && shell.CanInteract, "the wizard to show");
        var w = Assert.IsType<SetupWizardViewModel>(shell.CurrentPage);
        await Searched(w);
        if (step >= SetupStep.Installation) await Next(w, SetupStep.Installation);
        if (step is SetupStep.Scan or SetupStep.Fix or SetupStep.Check) (w.Mode, w.WallWidth) = (ScanMode.Wall2D, 2.4);
        if (step >= SetupStep.Speed) await Next(w, SetupStep.Speed);
        if (step >= SetupStep.Scan) await Next(w, SetupStep.Scan);
        if (step == SetupStep.Done)
        {
            await w.ScanLaterCommand.ExecuteAsync(null);
            await Until(() => !w.IsSwitching, "the step to change");
        }
        else if (step >= SetupStep.Scan) await DemoScan(w);
        if (step is SetupStep.Fix or SetupStep.Check)
        {
            // Saved, and then two LEDs the scan got wrong, so that there is something to fix.
            await w.ScanPage.Scan.SaveCommand.ExecuteAsync(null);
            var inst = _ws.LoadInstallation(w.InstallationId!);
            (inst.Leds[40].Position, inst.Leds[40].Status, inst.Leds[40].Confidence) = (inst.Leds[40].Position + new Vector3(0.8f, 0.9f, 0), LedStatus.Uncertain, 0.4f);
            (inst.Leds[200].Status, inst.Leds[200].Confidence) = (LedStatus.Interpolated, 0.3f);
            _ws.SaveInstallation(w.InstallationId!, inst);
            await Next(w, SetupStep.Fix);
            if (step == SetupStep.Check) await Next(w, SetupStep.Check);
            else w.ScanPage.Correction.SelectedIndex = 40;
        }
        Assert.Equal(step, w.Step);
        Assert.NotEqual("Search cancelled.", w.Devices.Status);

        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        string file = Path.Combine(folder, unfinished ? $"{step}-unfinished.png" : $"{step}.png");
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
#pragma warning disable CS0618 // the plain PNG save is all this needs
        frame.Save(file);
#pragma warning restore CS0618
        Assert.True(new FileInfo(file).Length > 10_000, "The picture is empty: " + file);
        await shell.ShutdownAsync();
        window.Close();
    }
}
