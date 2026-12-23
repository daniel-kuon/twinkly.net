using System.Numerics;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;

namespace LightShow.App.Pages;

/// <summary>Where the guided scan is.</summary>
public enum GuidePhase
{
    /// <summary>The camera is off.</summary>
    Off,
    /// <summary>The camera shows the lit lights: point it, then scan.</summary>
    Aim,
    /// <summary>The scan patterns run.</summary>
    Scanning,
    /// <summary>The user moves the scanned lights onto the lights in the picture.</summary>
    LineUp,
    /// <summary>The scanned lights are drawn on the picture: do they sit on the lights?</summary>
    Check,
    /// <summary>The app works on its own: finding the camera's place or the missing LEDs.</summary>
    Searching,
    /// <summary>One LED blinks and waits for a click.</summary>
    Asking,
}

/// <summary>A button of the guided scan.</summary>
public sealed record GuideAction(string Label, ICommand Command);

/// <summary>An LED drawn on the camera picture.</summary>
/// <param name="Pixel">In the picture.</param>
public readonly record struct OverlayLight(int Index, Vector2 Pixel, LedStatus Status, bool IsSelected);

/// <summary>The scan as one process on one picture: start the camera, scan, look whether the scanned lights sit on the
/// real ones, then go through the missing LEDs (the app looks first, then it asks). It has no scan or correction logic
/// of its own: it drives <see cref="ScanViewModel"/> and <see cref="CorrectionViewModel"/>, which are both entered while
/// it shows. The camera is on from "Start camera" until the end, a stop, or leaving. No error leaves this class.</summary>
public sealed partial class GuidedScanViewModel : ObservableObject
{
    private enum Outcome { ByHand, Skipped }

    private readonly Action<Action> _post;
    private CancellationTokenSource? _cts;
    private Task _running = Task.CompletedTask;
    private bool _entered;
    private bool _adding;           // views are being collected: a first scan, or more views of a tree
    private bool _oneOnly;          // the user picked this LED on the picture; there is no queue behind it
    private bool _changingLed;      // the next LED is not blinking yet: a click still means the one before
    private CameraFix? _fix;
    private Func<CancellationToken, Task>? _afterLineUp;
    private IReadOnlyList<int> _queue = [];
    private IReadOnlyDictionary<int, string> _why = new Dictionary<int, string>();
    private int _at, _foundAlone;
    private readonly Dictionary<int, Outcome> _outcomes = [];

    public GuidedScanViewModel(ScanViewModel scan, CorrectionViewModel correction, Action<Action>? post = null)
    {
        (Scan, Correction) = (scan, correction);
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        scan.Loaded += () => { if (_entered && Phase != GuidePhase.Scanning) _ = InstallationChangedAsync(); };
        scan.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ScanViewModel.Status) && Phase == GuidePhase.Scanning) Note = scan.Status;
            else if (e.PropertyName is nameof(ScanViewModel.HasResult) or nameof(ScanViewModel.Guidance) or nameof(ScanViewModel.Mode) or nameof(ScanViewModel.CameraOn)) Show();
        };
        correction.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CorrectionViewModel.Status) && Phase == GuidePhase.Searching) Note = correction.Status;
            else if (e.PropertyName is nameof(CorrectionViewModel.Positions) or nameof(CorrectionViewModel.Colors) or nameof(CorrectionViewModel.SelectedIndex)) Draw();
        };
        correction.GapFill.Looking = (done, total) =>
        {
            if (Phase == GuidePhase.Searching) _post(() => { if (Phase == GuidePhase.Searching) Progress = 100.0 * done / total; });
        };
        Show();
    }

    public ScanViewModel Scan { get; }
    public CorrectionViewModel Correction { get; }

    [ObservableProperty] public partial GuidePhase Phase { get; private set; }
    /// <summary>What to do now, one line.</summary>
    [ObservableProperty] public partial string Say { get; private set; } = "";
    /// <summary>What just happened, what goes on, or what went wrong.</summary>
    [ObservableProperty] public partial string Note { get; private set; } = "";
    /// <summary>The button that goes on, if there is one.</summary>
    [ObservableProperty] public partial GuideAction? Main { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<GuideAction> Others { get; private set; } = [];
    /// <summary>How far the missing LEDs are, 0..100; null when none are looked for.</summary>
    [ObservableProperty] public partial double? Progress { get; private set; }
    /// <summary>The app is at work: only stopping is possible.</summary>
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    /// <summary>The scanned lights as they show in the picture, or null if the camera's place is not known.</summary>
    [ObservableProperty] public partial IReadOnlyList<OverlayLight>? Lights { get; private set; }
    /// <summary>Draw <see cref="Lights"/>. Set by each phase (off while missing LEDs are looked for), and by the user.</summary>
    [ObservableProperty] public partial bool ShowLights { get; set; }
    /// <summary>A drag on the picture moves the scanned lights.</summary>
    public bool IsLiningUp => Phase == GuidePhase.LineUp;
    /// <summary>What is scanned can be set.</summary>
    public bool CanSetUp => !IsBusy && (Phase == GuidePhase.Off || (Phase == GuidePhase.Aim && Scan.Stops.Count == 0));

    /// <summary>There is a scan that is not saved yet.</summary>
    private bool IsFresh => Scan is { Unsaved: true, HasResult: true };
    private bool IsScanned => Correction.Current is { } inst && inst.Leds.Any(l => l.Confidence > 0 || l.Status == LedStatus.Manual);
    private IReadOnlyList<Led> Leds => IsFresh ? Scan.Solution!.Leds : Correction.Current?.Leds ?? [];
    private int Missing => GapFillService.Gaps(Leds).Count;
    private int PictureWidth => Scan.Preview?.Width ?? 0;
    private int PictureHeight => Scan.Preview?.Height ?? 0;

    // ----- what shows -----

    partial void OnPhaseChanged(GuidePhase value) => Show();
    partial void OnIsBusyChanged(bool value) => Show();

    private void Show()
    {
        int total = Leds.Count, missing = Missing;
        string found = $"{total - missing} of {total} LEDs found" + (missing > 0 ? $", {missing} missing" : "");
        bool tree = Scan.IsTree;
        Say = Phase switch
        {
            GuidePhase.Off when IsBusy => "Starting the camera…",
            GuidePhase.Off when Scan.Selected == null => "Pick an installation in the top bar first.",
            GuidePhase.Off when IsScanned => $"{found}.",
            GuidePhase.Off => "Point the camera at the lights and start it.",
            GuidePhase.Aim when tree => Scan.Guidance,
            GuidePhase.Aim => "Move the camera until all lights are in the picture, then hold it still.",
            GuidePhase.Scanning => "Scanning. Hold the camera still.",
            GuidePhase.LineUp => "Drag the circles onto the lights. The mouse wheel or two fingers make them bigger or smaller.",
            GuidePhase.Check when _fix == null && !IsFresh => "The camera's place is not known yet.",
            GuidePhase.Check => $"Does every circle sit on a light? {found}. Click a circle that is wrong" + (tree || IsFresh ? "." : "; if many are, scan again."),
            GuidePhase.Searching => _fix == null ? "Finding the camera's place…" : "Looking for the missing LEDs…",
            _ when Correction.Current is { } inst && _at < _queue.Count => $"{CorrectionViewModel.LedName(inst, inst.Leds[_queue[_at]].Ref)} is blinking. Click it in the picture.",
            _ => "",
        };
        var stop = new GuideAction("Stop camera", StopCameraCommand);
        (Main, Others) = Phase switch
        {
            GuidePhase.Off when IsBusy => (null, [new("Stop", StopCommand)]),
            GuidePhase.Off => (Scan.Selected == null ? null : new GuideAction("Start camera", StartCommand), []),
            GuidePhase.Aim => (new GuideAction(tree && Scan.Stops.Count > 0 ? "Scan this side" : "Start scan", TakeViewCommand),
                tree && Scan.HasResult ? [new("Enough sides", EnoughCommand), new("Remove last view", RemoveViewCommand), stop]
                    : tree && Scan.Stops.Count > 0 ? [new("Remove last view", RemoveViewCommand), stop] : (IReadOnlyList<GuideAction>)[stop]),
            GuidePhase.Scanning => (null, [new("Stop scan", StopCommand)]),
            GuidePhase.LineUp => (new GuideAction("They fit", FitsCommand),
                [new("Try again", LocateCommand), new("Smaller", SmallerCommand), new("Larger", LargerCommand), new("Turn left", TurnLeftCommand), new("Turn right", TurnRightCommand), .. tree ? [] : new GuideAction[] { new("Scan again", AgainCommand) }, new("Start over", StartOverCommand), stop]),
            GuidePhase.Check => (_fix == null && !IsFresh ? new GuideAction("Find the camera's place", LocateCommand)
                    : missing > 0 ? new GuideAction("Find the missing LEDs", GoOnCommand) : new GuideAction("Done", GoOnCommand),
                (IReadOnlyList<GuideAction>)[.. _fix == null ? [] : new GuideAction[] { new("Move the circles", LineUpCommand) },
                    new(tree ? "Add a side" : "Scan again", AgainCommand), new("Start over", StartOverCommand),
                    .. Correction.UndoCommand.CanExecute(null) && !IsFresh ? new GuideAction[] { new("Undo", UndoCommand) } : [], stop]),
            GuidePhase.Searching => (null, [new("Stop search", StopCommand)]),
            _ => (null, _oneOnly ? [new("It is right", SkipCommand)] : [new("Skip", SkipCommand), .. _at > 0 ? new GuideAction[] { new("Back", BackCommand) } : [], new("Finish", FinishCommand)]),
        };
        if (Phase == GuidePhase.Asking && !_oneOnly) Progress = 100.0 * _at / Math.Max(1, _queue.Count);
        else if (Phase != GuidePhase.Searching) Progress = null;
        OnPropertyChanged(nameof(IsLiningUp));
        OnPropertyChanged(nameof(CanSetUp));
        Draw();
    }

    private void Draw()
    {
        int blinking = Phase == GuidePhase.Asking && _at < _queue.Count ? _queue[_at] : -1;
        Lights = _fix is not { } fix ? null
            : [.. Leds.Select((l, i) => (l, i, At: fix.PixelOf(l.Position))).Where(t => t.At != null).Select(t => new OverlayLight(t.i, t.At!.Value, t.l.Status, t.i == blinking))];
    }

    // ----- running one thing at a time -----

    private Task Run(Func<CancellationToken, Task> work)
    {
        if (IsBusy || !_entered) return Task.CompletedTask;
        return _running = RunCore();

        async Task RunCore()
        {
            using var cts = new CancellationTokenSource();
            _cts = cts;
            IsBusy = true;
            try
            {
                try { await work(cts.Token); }
                catch (OperationCanceledException) { Note = "Stopped." + Correction.LightsWarning(); }
                catch (Exception e) { Note = NetText.OneLine(e.Message, 200, "…") + Correction.LightsWarning(); }
                if (Phase is GuidePhase.Scanning or GuidePhase.Searching) await SettleAsync();
            }
            finally
            {
                _cts = null;
                IsBusy = false;
            }
        }
    }

    /// <summary>All lights on, and what the picture is for now: aiming, or comparing it with the scan.</summary>
    private async Task SettleAsync()
    {
        if (!_entered || !Scan.CameraOn) { Phase = GuidePhase.Off; return; }
        ShowLights = !_adding;
        Phase = _adding ? GuidePhase.Aim : GuidePhase.Check;
        if (!await Correction.ShowAllAsync(true) && _entered) Note = Correction.Status;
        Show();
    }

    [RelayCommand]
    private void Stop() => _cts?.Cancel();

    // ----- the way through -----

    [RelayCommand]
    private Task Start() => Run(async ct =>
    {
        (Note, _fix, _adding) = ("", null, false);
        using var stop = ct.Register(() => Scan.CancelCommand.Execute(null));
        await Scan.StartCameraCommand.ExecuteAsync(null); // never throws
        if (!Scan.CameraOn) { Note = Scan.Status; return; }
        if (Scan is { Unsaved: true, HasResult: false } && Scan.SolveCommand.CanExecute(null)) await Scan.SolveCommand.ExecuteAsync(null);
        _adding = Scan.Unsaved ? Scan.IsTree || !Scan.HasResult : !IsScanned;
        if (IsFresh) _fix = FixOfLastView();
        else if (!_adding) { await FindCameraAsync(ct); return; }
        await SettleAsync();
    });

    /// <summary>Where the camera stood for the view captured last, from the LEDs it identified.</summary>
    private CameraFix? FixOfLastView() => Scan is { LastView: { } view, Solution: { } s } ? Fix(view, s.Leds, s.Mode, s.Calibration, out _) : null;

    private static CameraFix? Fix(StopObservations view, IReadOnlyList<Led> leds, ScanMode mode, ScanCalibration? calibration, out string error,
        float agreePixels = CameraFix.AgreePixels) =>
        CameraFix.From(leds, mode, calibration, view.ById.ToDictionary(o => o.Key, o => o.Value.Pixel), view.Width, view.Height, out error, agreePixels);

    /// <summary>The app finds the camera's place itself; if it cannot, the user lines the lights up.</summary>
    private async Task FindCameraAsync(CancellationToken ct)
    {
        _fix = null;
        ShowLights = false;
        Phase = GuidePhase.Searching;
        try { _fix = await Correction.FindCameraAsync(ct); }
        catch (InvalidOperationException e) { await LineUpAsync(e.Message, _ => SettleAsync()); return; }
        Note = "";
        await SettleAsync();
    }

    [RelayCommand] private Task Locate() => Run(FindCameraAsync);

    /// <summary>Asks the user to move the scanned lights onto the lights in the picture, then goes on with <paramref name="then"/>.</summary>
    private async Task LineUpAsync(string? why, Func<CancellationToken, Task> then)
    {
        if (_fix == null && Correction.Current is { } inst)
        {
            // From where it was scanned: the camera rarely stands far from there.
            if (Scan.SavedView(inst) is { } view && (view.Width, view.Height) == (PictureWidth, PictureHeight)) _fix = Fix(view, inst.Leds, inst.Mode, inst.Calibration, out _);
            if (inst.Mode == ScanMode.Wall2D) _fix ??= CameraFix.Guess(inst.Leds, PictureWidth, PictureHeight);
        }
        if (_fix == null)
        {
            await SettleAsync();
            if (!string.IsNullOrEmpty(why)) Note = why;
            return;
        }
        if (!_entered) return;
        (_afterLineUp, ShowLights, Phase) = (then, true, GuidePhase.LineUp); // before the lights go on: what they say is not the user's to read
        if (!string.IsNullOrEmpty(why)) Note = why;
        if (!await Correction.ShowAllAsync(true)) Note = Correction.Status;
    }

    [RelayCommand] private Task LineUp() => Run(_ => LineUpAsync("", _ => SettleAsync()));

    [RelayCommand]
    private Task Fits() => Run(async ct =>
    {
        if (Phase != GuidePhase.LineUp || _afterLineUp is not { } then) return;
        Note = "";
        await then(ct);
    });

    /// <summary>Moves the scanned lights in the picture.</summary>
    [RelayCommand]
    private void Move(Similarity2D by)
    {
        if (Phase != GuidePhase.LineUp || _fix == null) return;
        _fix = _fix.Moved(by);
        Draw();
    }

    private void MoveAboutCenter(float scale, float degrees) => Move(Similarity2D.About(new Vector2(PictureWidth / 2f, PictureHeight / 2f), scale, degrees * MathF.PI / 180));
    [RelayCommand] private void Smaller() => MoveAboutCenter(1 / 1.03f, 0);
    [RelayCommand] private void Larger() => MoveAboutCenter(1.03f, 0);
    [RelayCommand] private void TurnLeft() => MoveAboutCenter(1, -1);
    [RelayCommand] private void TurnRight() => MoveAboutCenter(1, 1);

    /// <summary>Takes a view that becomes part of the scan (a wall has one).</summary>
    [RelayCommand]
    private Task TakeView() => Run(CaptureAsync);

    private async Task CaptureAsync(CancellationToken ct)
    {
        (ShowLights, Phase) = (false, GuidePhase.Scanning);
        var before = Scan.LastView;
        using (ct.Register(() => Scan.CancelCommand.Execute(null))) await Scan.AddStopCommand.ExecuteAsync(null); // never throws
        Note = Scan.Status;
        if (Scan.LastView != before)
        {
            _fix = IsFresh ? FixOfLastView() : null;
            if (!Scan.IsTree) _adding = !IsFresh;
        }
        await SettleAsync();
    }

    /// <summary>A tree seen from enough sides: look at the result.</summary>
    [RelayCommand]
    private Task Enough() => Run(async _ =>
    {
        _adding = false;
        _fix = IsFresh ? FixOfLastView() : _fix;
        await SettleAsync();
    });

    [RelayCommand]
    private Task RemoveView() => Run(async _ =>
    {
        await Scan.RemoveLastStopCommand.ExecuteAsync(null); // asks first if it is not saved (ConfirmText)
        Show();
    });

    /// <summary>Yes to the scan's question (<see cref="ScanViewModel.ConfirmText"/>), then on from what is left.</summary>
    [RelayCommand]
    private Task Confirm() => Run(async _ =>
    {
        var on = Scan.Selected;
        await Scan.ConfirmCommand.ExecuteAsync(null);
        if (Phase is not (GuidePhase.Aim or GuidePhase.Check or GuidePhase.LineUp) || Scan.Selected != on) return;
        (_adding, _fix, Note) = (_adding || Scan.Stops.Count == 0, IsFresh ? FixOfLastView() : null, Scan.RescanWarning ?? "");
        await SettleAsync();
    });

    /// <summary>Takes back what the last search or click placed.</summary>
    [RelayCommand]
    private void Undo()
    {
        if (IsBusy) return;
        Correction.UndoCommand.Execute(null);
        Correction.SaveCommand.Execute(null);
        Show();
    }

    /// <summary>Scans once more. A wall that is saved gets every LED measured anew, from wherever the camera stands now,
    /// and keeps those that are not seen; a tree gets another view.</summary>
    [RelayCommand]
    private Task Again() => Run(async ct =>
    {
        if (Scan.IsTree)
        {
            (_adding, Note) = (true, Scan.RescanWarning ?? "");
            await SettleAsync();
            return;
        }
        if (IsFresh) { await CaptureAsync(ct); return; }
        (ShowLights, Phase) = (false, GuidePhase.Scanning);
        if (await Scan.CaptureViewAsync(ct) is not { } view || Correction.Current is not { } inst)
        {
            Note = Scan.Status;
            await SettleAsync();
            return;
        }
        async Task Take(CancellationToken _)
        {
            var (seen, added, inDoubt) = Correction.MeasureAgain(_fix!, view.ById);
            Correction.SaveCommand.Execute(null);
            Note = seen == 0 ? "This scan saw no LED." : $"{seen} LEDs measured" + (added > 0 ? $", {added} of them new" : "")
                + (inDoubt > 0 ? $"; {inDoubt} were not seen and may have moved (orange)" : "") + ". Saved.";
            await SettleAsync();
        }
        if (Fix(view, inst.Leds, inst.Mode, inst.Calibration, out string error, CorrectionViewModel.AgainPixels) is { } fix)
        {
            _fix = fix;
            await Take(ct);
        }
        else await LineUpAsync(error, Take);
    });

    /// <summary>A new scan from nothing. What is saved stays until the new one is accepted.</summary>
    [RelayCommand]
    private Task StartOver() => Run(async _ =>
    {
        Scan.StartOverCommand.Execute(null); // asks first if there is something unsaved (ConfirmText)
        if (Scan.ConfirmText != null) return;
        (_adding, _fix, Note) = (true, null, Scan.RescanWarning ?? "");
        await SettleAsync();
    });

    /// <summary>The circles are right: saves the scan, then looks for the missing LEDs.</summary>
    [RelayCommand]
    private Task GoOn() => Run(async ct =>
    {
        if (Scan.Unsaved)
        {
            Correction.SaveNow(); // a change that waits must not be written over the new scan later
            await Scan.SaveCommand.ExecuteAsync(null);
            if (Scan.Unsaved) { Note = Scan.Status; return; }
            Correction.Refresh();
        }
        if (Missing == 0) await FinishAsync();
        else await FindMissingAsync(ct);
    });

    private async Task FindMissingAsync(CancellationToken ct)
    {
        (ShowLights, Phase, Progress, _oneOnly) = (false, GuidePhase.Searching, 0, false);
        _outcomes.Clear();
        var known = _fix;
        var result = await Correction.FindMissingAsync(known, ct);
        string warning = Correction.LightsWarning();
        Correction.SaveCommand.Execute(null);
        (_foundAlone, _why) = (result.Placed.Count, result.Why);
        if (ct.IsCancellationRequested)
        {
            Note = $"Stopped. {_foundAlone} LEDs found.{warning}";
            await SettleAsync();
        }
        else if (result.Fix == null)
        {
            _fix = known;
            await LineUpAsync(result.Aborted + warning, FindMissingAsync);
        }
        else if (result.Aborted != null)
        {
            await FindCameraAsync(ct); // the camera moved, or something is in the way: where is it now?
            Note = result.Aborted + warning;
        }
        else if (result.Left.Count == 0) await FinishAsync(warning);
        else
        {
            _fix = result.Fix;
            await AskAsync(result.Left, 0, oneOnly: false);
            if (warning.Length > 0) Note = warning.Trim();
        }
    }

    private async Task AskAsync(IReadOnlyList<int> leds, int at, bool oneOnly)
    {
        (_queue, _at, _oneOnly, _changingLed) = (leds, at, oneOnly, true);
        try
        {
            Phase = GuidePhase.Asking;
            bool lit = await Correction.BlinkForPlacingAsync(leds[at], _fix!);
            Note = !lit ? Correction.Status
                : oneOnly ? "" : $"{at + 1} of {leds.Count}" + (_why.TryGetValue(leds[at], out string? why) ? $" · the app could not place it: {why}" : "");
        }
        finally { _changingLed = false; }
        Show();
    }

    /// <summary>A click on the picture: where the blinking LED is, or (while comparing) which circle is wrong.</summary>
    [RelayCommand]
    private async Task Click(Vector2 pixel)
    {
        if (IsBusy || _changingLed || _fix == null) return;
        if (Phase == GuidePhase.Check && ShowLights && !IsFresh)
        {
            var near = Lights?.Where(l => Vector2.Distance(l.Pixel, pixel) <= PictureWidth / 60f).OrderBy(l => Vector2.Distance(l.Pixel, pixel)).Take(1).ToArray();
            if (near is [var light]) await Run(_ => AskAsync([light.Index], 0, oneOnly: true));
        }
        else if (Phase == GuidePhase.Check && IsFresh) Note = "Go on first: circles can be corrected once the scan is saved.";
        else if (Phase == GuidePhase.Asking)
        {
            int led = _queue[_at];
            if (!Correction.PlaceHere(pixel)) { Note = Correction.Status; return; }
            _outcomes[led] = Outcome.ByHand;
            await NextAsync();
        }
    }

    [RelayCommand]
    private async Task Skip()
    {
        if (IsBusy || _changingLed || Phase != GuidePhase.Asking) return;
        if (!_oneOnly) _outcomes[_queue[_at]] = Outcome.Skipped;
        await NextAsync();
    }

    [RelayCommand]
    private Task Back() => IsBusy || _changingLed || Phase != GuidePhase.Asking || _at == 0 ? Task.CompletedTask : Run(_ => AskAsync(_queue, _at - 1, oneOnly: false));

    private Task NextAsync() => Run(async _ =>
    {
        if (_at + 1 < _queue.Count) await AskAsync(_queue, _at + 1, oneOnly: false);
        else if (_oneOnly)
        {
            Correction.SaveCommand.Execute(null);
            Note = "";
            await SettleAsync();
        }
        else await FinishAsync();
    });

    [RelayCommand] private Task Finish() => Run(_ => FinishAsync());

    /// <summary>Saves, and switches the lights and the camera off.</summary>
    private async Task FinishAsync(string warning = "")
    {
        await OffAsync();
        int hand = _outcomes.Values.Count(o => o == Outcome.ByHand), skipped = _outcomes.Values.Count(o => o == Outcome.Skipped);
        string[] parts = [.. new[] { (_foundAlone, "found by the app"), (hand, "placed by you"), (skipped, "skipped") }.Where(p => p.Item1 > 0).Select(p => $"{p.Item1} {p.Item2}")];
        Note = (Correction.IsDirty ? Correction.Status : "Saved.") + (parts.Length > 0 ? $" {string.Join(", ", parts)}." : "")
               + (Scan.IsTree && Missing > 0 ? " Start the camera on another side of the tree to look for the rest." : "") + warning;
        _foundAlone = 0;
        _outcomes.Clear();
    }

    private async Task OffAsync()
    {
        Correction.SaveCommand.Execute(null);
        await Correction.ShowAllAsync(false);
        await Scan.StopCameraAsync();
        (_fix, _adding, ShowLights, Phase) = (null, false, false, GuidePhase.Off);
        Show();
    }

    [RelayCommand]
    private Task StopCamera() => Run(async _ =>
    {
        await OffAsync();
        Note = "The camera is off.";
    });

    // ----- coming and going -----

    /// <summary>Both parts are entered: this is the way they are used now.</summary>
    internal void Entered()
    {
        (_entered, Scan.KeepCamera, Phase, Note) = (true, true, GuidePhase.Off, "");
        if (Scan.Demo) Scan.Demo = false; // the simulated lights are the advanced steps'
        Follow();
        Show();
    }

    /// <summary>The correction shows the installation the scan has.</summary>
    private void Follow()
    {
        if (Scan.Selected?.Id != Correction.Selected?.Id) Correction.Selected = Correction.Installations.FirstOrDefault(i => i.Id == Scan.Selected?.Id);
    }

    private async Task InstallationChangedAsync()
    {
        _cts?.Cancel();
        await _running;
        if (!_entered) return;
        if (Phase != GuidePhase.Off) await Run(_ => OffAsync());
        Follow();
        Note = Scan.Status;
        Show();
    }

    /// <summary>Ends what runs. The parts are left by the page, which switches the lights and the camera off.</summary>
    internal async Task LeaveAsync()
    {
        _entered = false; // first: what ends late lights nothing
        _cts?.Cancel();
        await _running; // never faults
        (Scan.KeepCamera, _fix, _adding, ShowLights, Phase) = (false, null, false, false, GuidePhase.Off);
    }
}
