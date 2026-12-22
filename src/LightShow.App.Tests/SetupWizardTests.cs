using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LightShow.App.Pages;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using LightShow.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

/// <summary>The "New lights" page: the wizard's frame and its Lights, Installation, Speed and Done steps.</summary>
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
    private readonly VirtualDevice _aa = new("aa", 8), _bb = new("bb", 6), _cc = new("cc", 4);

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

    private SetupWizardViewModel Wizard(TimeSpan? leaveWait = null) => new(_ws, _settings,
        new DevicesViewModel(_ws, _session, new ListDiscovery(_found), _time),
        new ScanPageViewModel(new ScanViewModel(_ws, _settings, null, _session, _engine, a => a()) { HoldMs = 0, SettleTime = TimeSpan.Zero },
            new CorrectionViewModel(_ws, _settings, _engine, _session, null, a => a())),
        hasCamera: false, _navigated.Add) { LeaveWait = leaveWait ?? TimeSpan.FromSeconds(5) };

    /// <summary>The page is shown and its search has ended.</summary>
    private async Task<SetupWizardViewModel> Shown(TimeSpan? leaveWait = null)
    {
        var w = Wizard(leaveWait);
        w.Entered();
        await Searched(w);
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
        (w.ScanPage.Scan.Mode, w.ScanPage.Scan.WallWidth) = (ScanMode.Wall2D, 3); // as the Scan screen left it
        await Next(w, SetupStep.Installation);
        Assert.Equal((ScanMode.Tree3D, 2.0), (w.Mode, w.Size));

        (w.IsNew, w.ExistingChoice) = (false, w.Existing.Single(c => c.Id == "x"));
        Assert.Equal((ScanMode.Wall2D, 3.0, false), (w.Mode, w.Size, w.CanPickShape));
        await Next(w, SetupStep.Speed);
        Assert.Equal(ScanMode.Wall2D, _ws.LoadInstallation("x").Mode);
        Assert.Equal(["aa", "bb", "cc"], _ws.LoadInstallation("x").Devices.Select(d => d.Id));

        await Next(w, SetupStep.Scan);
        Assert.Equal(("x", ScanMode.Wall2D, 3.0), (w.ScanPage.Scan.Selected?.Id, w.ScanPage.Scan.Mode, w.ScanPage.Scan.WallWidth));
        Assert.Null(w.ScanPage.Scan.ConfirmText);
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
        Assert.Equal(["'Porch': 2 devices, 14 LEDs.", "Not scanned yet.", "Speed tested: 1 of 2 devices."], w.Summary.Split('\n'));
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
        (w.IsNew, w.Name) = (true, new string('M', 200));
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
        Check(w.Hint, "Capture the lights");
        await Next(w, SetupStep.Fix);
        Check(w.Hint, "6 LEDs need a look. Check them in the list."); // nothing is scanned
        await Next(w, SetupStep.Check);
        Check(w.Hint, "Stand where you did not scan from");
        await Next(w, SetupStep.Done);
        Check(w.Hint, "Ready.");
        Assert.All(w.Summary.Split('\n'), line => Check(line, ""));
        Assert.Equal(seen.Count, seen.Distinct().Count()); // every one of them was a text of its own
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
                window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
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
            await Next(w, step);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(step, bar.SelectedItem);
            Assert.Equal(w.Hint, Hint());
            Assert.False(Button("Test colors"));
            Assert.Equal(step is SetupStep.Scan or SetupStep.Fix or SetupStep.Check ? 1 : 0, Clouds()); // one 3D view at most
            Assert.Equal(step == SetupStep.Scan, Button("Scan later"));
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

    private static string Here([CallerFilePath] string path = "") => path;

    /// <summary>Not a test: draws the wizard's steps into the plan's folder, to look at.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshot_of_the_setup_wizard_step</c>.</summary>
    [AvaloniaTheory, InlineData(SetupStep.Lights), InlineData(SetupStep.Installation), InlineData(SetupStep.Speed), InlineData(SetupStep.Done)]
    public async Task Screenshot_of_the_setup_wizard_step(SetupStep step)
    {
        if (!TestAppBuilder.Renders) Assert.Skip($"Set {TestAppBuilder.RenderVariable}=1 to draw the screenshots.");
        string folder = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", ".superpowers", "sdd", "2026-12-22-setup-wizard"));
        Directory.CreateDirectory(folder);
        OnNetwork(new NotedDevice(new VirtualDevice("Tree string", 250), "2.8.6", null), "192.168.1.40");
        OnNetwork(new NotedDevice(new VirtualDevice("Window curtain", 190, ColorFormat.Rgbw), "3.1.0", "Firmware 3.1.0 is new to LightShow: frames or movies may not arrive."), "192.168.1.41");
        var shell = App.ConfigureServices(_ws, _settings)
            .AddSingleton<TimeProvider>(_time)
            .AddSingleton<DeviceFactory>(Create)
            .AddSingleton<IDeviceDiscovery>(new ListDiscovery(_found))
            .BuildServiceProvider().GetRequiredService<ShellViewModel>();
        var window = new Window { Width = 1400, Height = 860, Content = new MainView { DataContext = shell } };
        window.Show();
        var w = Assert.IsType<SetupWizardViewModel>(shell.CurrentPage);
        await Searched(w);
        if (step >= SetupStep.Installation) await Next(w, SetupStep.Installation);
        if (step >= SetupStep.Speed) await Next(w, SetupStep.Speed);
        if (step == SetupStep.Done)
        {
            await Next(w, SetupStep.Scan);
            await w.ScanLaterCommand.ExecuteAsync(null);
            await Until(() => !w.IsSwitching, "the step to change");
        }
        Assert.Equal(step, w.Step);

        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        string file = Path.Combine(folder, $"{step}.png");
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
