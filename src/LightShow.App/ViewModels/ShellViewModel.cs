using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Pages;

namespace LightShow.App.ViewModels;

/// <summary>The app frame: the list of screens, the one that is showing, and what the bar above every screen shows
/// (the installation all screens share, the open show's file, whether the lights are on).</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly StartupInfo _startup;
    private readonly OutputEngine? _output;
    private readonly DeviceSession? _session;
    private readonly AppSettings? _settings;
    private Task _leaving = Task.CompletedTask;
    private bool _closing, _shutDown;

    /// <summary>How long the next screen waits for the one before to stop; then it is entered anyway, with a notice.</summary>
    public TimeSpan LeaveWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long Turn off waits for the live output to stop, after the screen had <see cref="LeaveWait"/>.
    /// Above the engine's worst case (reconnect in SwapRouterAsync: 2+3+1 <see cref="LightShow.Core.DeviceOutput.StopGrace"/>),
    /// so it only hits if that fails.</summary>
    public TimeSpan OutputStopWait { get; init; } = 6 * LightShow.Core.DeviceOutput.StopGrace + TimeSpan.FromSeconds(1);

    /// <param name="pages">The screens in navigation order (from the service container). The first one shows at the
    /// start; the wizard ("New lights") is passed over unless this is the first start.</param>
    /// <param name="document">The open show: its question (<see cref="ShowDocument.ConfirmText"/>) is shown above
    /// every screen, and unsaved changes of the last session are offered again.</param>
    /// <param name="settings">Where the installation picked in the top bar is kept for every screen
    /// (<see cref="AppSettings.LastInstallationId"/>).</param>
    public ShellViewModel(IEnumerable<PageViewModel> pages, StartupInfo startup, OutputEngine? output = null, ShowDocument? document = null,
        DeviceSession? session = null, AppSettings? settings = null)
    {
        (_output, _startup, _session, _settings, Document) = (output, startup, session, settings, document);
        if (output != null)
            output.StatusChanged += () =>
            {
                OnPropertyChanged(nameof(LightsOn));
                OnPropertyChanged(nameof(LightsText));
                TurnOffCommand.NotifyCanExecuteChanged();
            };
        startup.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Notice));
        if (document != null)
        {
            document.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(ShowDocument.ConfirmText)) return;
                OnPropertyChanged(nameof(CanInteract));
                TurnOffCommand.NotifyCanExecuteChanged();
            };
            document.OfferRestore();
        }
        Pages = [.. pages];
        foreach (var first in Pages.Where(p => p.Group != p.Title).DistinctBy(p => p.Group)) first.GroupHeader = first.Group;
        ShowPage = Pages.OfType<ShowViewModel>().FirstOrDefault();
        foreach (var bake in Pages.OfType<BakeViewModel>())
            bake.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(BakeViewModel.IsBusy)) return;
                OnPropertyChanged(nameof(CanChangeShow));
                OnPropertyChanged(nameof(CanPickInstallation));
            };
        // The wizard heads the navigation, but the app opens on it only when there is nothing yet to work with.
        CurrentPage = Pages.FirstOrDefault(p => p is not SetupWizardViewModel { IsFirstStart: false }) ?? Pages[0];
    }

    public IReadOnlyList<PageViewModel> Pages { get; }
    public ShowDocument? Document { get; }

    /// <summary>Something the user should know whatever screen is showing, e.g. settings that could not be read.</summary>
    public string? Notice => _startup.Notice;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasShowFile), nameof(IsShowPage), nameof(CanPickInstallation))]
    public partial PageViewModel CurrentPage { get; set; }

    /// <summary>The current screen if it works on an installation: the top bar shows its selection. What is picked
    /// there goes to <see cref="AppSettings.LastInstallationId"/>, which every such screen takes when entered.</summary>
    [ObservableProperty] public partial IInstallationPage? InstallationPage { get; private set; }
    /// <summary>The list of <see cref="InstallationPage"/>, for the top bar's picker. Apart from the page so that the
    /// picker can be moved in steps, see <see cref="OnCurrentPageChanged"/>.</summary>
    [ObservableProperty] public partial ObservableCollection<InstallationChoice>? Installations { get; private set; }

    /// <summary>False while the current screen is changing its part (a step of the Scan screen or of the wizard, or a
    /// part of the Show screen is still stopping) or bakes: the installation is not to be changed under it.</summary>
    public bool CanPickInstallation =>
        !IsSwitching(CurrentPage) && CurrentPage is not (BakeViewModel { IsBusy: true } or BackupPageViewModel { Bake.IsBusy: true });

    private static bool IsSwitching(object? page) =>
        page is ScanPageViewModel { IsSwitching: true } or ShowViewModel { IsSwitching: true } or SetupWizardViewModel { IsSwitching: true };

    /// <summary>The Show screen, for what the top bar has of it: the show's file and undo.</summary>
    public ShowViewModel? ShowPage { get; }
    /// <summary>Name, Save, Open and New of the open show, for the top bar.</summary>
    public EffectTestViewModel? ShowFile => ShowPage?.Effects;
    /// <summary>The current screen works on the open show: the top bar shows <see cref="ShowFile"/>.</summary>
    public bool HasShowFile => ShowFile != null && CurrentPage is ShowViewModel or BakeViewModel;
    /// <summary>The Show screen is showing: the top bar has Undo and Redo.</summary>
    public bool IsShowPage => CurrentPage is ShowViewModel;

    /// <summary>False while a bake runs: New and Open would take the show away from under it.</summary>
    public bool CanChangeShow => !Pages.OfType<BakeViewModel>().Any(b => b.IsBusy);

    /// <summary>The live output runs: a show, a preview or a check plays on the real lights. Scans and device tests
    /// light LEDs without it.</summary>
    public bool LightsOn => _output?.IsRunning == true;
    public string LightsText => LightsOn ? "Lights on" : "Lights off";

    /// <summary>The screen that was left is still stopping what it did (e.g. switching its lights off).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanInteract)), NotifyCanExecuteChangedFor(nameof(TurnOffCommand))]
    public partial bool IsLeaving { get; private set; }

    /// <summary>The app is closing (<see cref="ShutdownAsync"/> was called): nothing more is to be started.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanInteract)), NotifyCanExecuteChangedFor(nameof(TurnOffCommand))]
    public partial bool IsClosing { get; private set; }

    /// <summary>False while the screen must not be used: the one before is still stopping, the app is closing, or a
    /// question is open.</summary>
    public bool CanInteract => !IsLeaving && !IsClosing && Document?.ConfirmText == null;

    /// <summary>Not gated on a question: "Replace …?" during playback must not keep the lights on.</summary>
    private bool CanTurnOff => !IsLeaving && !IsClosing && LightsOn;

    /// <summary>Stops what plays on the lights and switches them off, from whatever screen: the screen that shows is
    /// left as for another screen (so it stops what it does), the live output ends, and the screen is entered again.</summary>
    [RelayCommand(CanExecute = nameof(CanTurnOff))]
    private Task TurnOffAsync() => SwitchAsync(CurrentPage, CurrentPage, stopOutput: true);

    partial void OnCurrentPageChanged(PageViewModel oldValue, PageViewModel newValue)
    {
        if (oldValue != null) oldValue.PropertyChanged -= OnPageChanged; // null for the first screen
        // One picker for all screens. A ComboBox drops its selection when its list is replaced and writes that to
        // what it is bound to: so it lets go of the old screen's selection first, then gets the new list, then the
        // new screen's selection. Neither screen's selection is cleared on the way.
        ShowInstallationsOf(newValue as IInstallationPage);
        _ = SwitchAsync(oldValue, newValue);
    }

    private void ShowInstallationsOf(IInstallationPage? page)
    {
        InstallationPage = null;
        Installations = page?.Installations;
        InstallationPage = page;
    }

    private void OnPageChanged(object? page, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IInstallationPage.Selected)) Share(page);
        // A screen of several parts (the Scan screen's steps) shows another part's list: the picker moves as between screens.
        else if (e.PropertyName == nameof(IInstallationPage.Installations) && page == CurrentPage) ShowInstallationsOf(page as IInstallationPage);
        else if (e.PropertyName == nameof(ScanPageViewModel.IsSwitching)) OnPropertyChanged(nameof(CanPickInstallation));
    }

    /// <summary>The screen's installation becomes the one every screen takes. A screen without one (an empty list, or
    /// the picker in the middle of reading the list again) changes nothing; nor does one that is changing its part:
    /// the part that shows has not taken the shared installation yet, and says what it has when it did.</summary>
    private void Share(object? page)
    {
        if (_settings == null || IsSwitching(page) || page is not IInstallationPage { Selected: { } selected }) return;
        try { _settings.LastInstallationId = selected.Id; } // saved on change
        catch (Exception) { /* not saved: it still holds until the app closes */ }
    }

    /// <summary>The screen that was left stops first; only then the new one is entered, so their device commands
    /// never overlap.</summary>
    /// <param name="stopOutput">The live output is stopped as well, once <paramref name="old"/> has stopped (or has
    /// had <see cref="LeaveWait"/> to); <paramref name="now"/> is entered when the output has (or has had
    /// <see cref="OutputStopWait"/> to). Every wait is bounded: this always ends.</param>
    private async Task SwitchAsync(PageViewModel? old, PageViewModel now, bool stopOutput = false)
    {
        var all = _leaving = Task.WhenAll(_leaving, Leave(old)); // also one that was left before and is not done yet
        var output = stopOutput ? _output : null;
        if (!all.IsCompleted || output != null)
        {
            IsLeaving = true;
            try { await all.WaitAsync(LeaveWait); }
            catch (TimeoutException)
            {
                // A screen that hangs while stopping (a device that does not answer) must not lock the app. What it
                // still holds, it holds through the hardware lease: the next screen is told if the lights are taken.
                if (_leaving == all)
                {
                    _leaving = Task.CompletedTask;
                    _startup.Notice = SlowToStop(old);
                }
            }
            // The screen first, so that it stops in its own order; one that hangs does not keep the lights on.
            if (output != null)
                try { await output.StopAsync().WaitAsync(OutputStopWait); } // never throws by itself
                catch (TimeoutException) { _startup.Notice = SlowToStop(old); }
            if (_leaving != all && _leaving != Task.CompletedTask) return; // left again meanwhile: that switch goes on from here
            IsLeaving = false;
        }
        if (CurrentPage != now) return;
        // Nobody awaits a switch: a screen that fails to open says so, and the rest (the top bar's picker follows
        // it, the shared installation) still happens.
        try { now.Entered(); }
        catch (Exception e) { _startup.Notice = LightShow.Core.NetText.OneLine($"'{now.Title}' could not be opened: {e.Message}", 120, "…"); }
        if (HasShowFile) ShowFile!.RefreshShowNames(); // another screen may have saved one
        // From here on: until now the screen took the shared installation, now it gives what it really has (it falls
        // back to the first one if the shared one is gone) and what is picked on it.
        now.PropertyChanged -= OnPageChanged;
        now.PropertyChanged += OnPageChanged;
        OnPropertyChanged(nameof(CanPickInstallation)); // a part switch may have ended while nobody listened
        Share(now);
        // The devices screen may have changed the registry since the installations were read.
        (now as InstallationsViewModel)?.Refresh();
    }

    private static string SlowToStop(PageViewModel? page) =>
        $"'{LightShow.Core.NetText.OneLine(page?.Title, 40, "…")}' is slow to stop. Wait before using the lights here.";

    private static async Task Leave(PageViewModel? page)
    {
        try
        {
            if (page != null) await page.LeaveAsync();
        }
        catch (Exception) { /* a screen that fails to stop must not keep the next one from showing */ }
    }

    /// <summary>The app may end without another word (Android stops it or puts it behind another app; a crash): what
    /// is only in memory goes to its files at once: the open show's last change (its autosave) and what each screen
    /// holds unsaved (corrections). Nothing is stopped. Never throws; on a crash it may run on any thread, so a
    /// screen that cannot say "saved" from there has still written its file.</summary>
    public void PersistNow()
    {
        try { Document?.Flush(); }
        catch (Exception) { /* the screens still get their turn */ }
        foreach (var page in Pages)
            try { page.SaveNow(); }
            catch (Exception) { /* one screen's trouble does not keep the next from saving */ }
    }

    /// <summary>The app is closing: the current screen stops what it does and the live output ends, lights off.
    /// From the call on the screen cannot be used (<see cref="IsClosing"/>), so nothing is lit behind the stop.
    /// Never faults.</summary>
    public Task ShutdownAsync()
    {
        IsClosing = true;
        try { Document?.Flush(); } // at once: the rest can take seconds
        catch (Exception) { /* closing anyway */ }
        return Task.WhenAll(_leaving, Leave(CurrentPage), _output?.StopAsync() ?? Task.CompletedTask);
    }

    /// <summary>For a way out that cannot wait for <see cref="ShutdownAsync"/> but still runs on the UI thread (Android
    /// finishing the activity): starts it, so that captures are cancelled and corrections saved at once, and blocks
    /// for at most <paramref name="limit"/> until the lights are off. What is left of the shutdown runs afterwards
    /// if the app lives on.</summary>
    public void ShutdownNow(TimeSpan limit)
    {
        if (_shutDown) return; // Android calls from OnStop and again from OnDestroy: once is all there is to do
        _shutDown = true;
        _ = ReopenAsync(ShutdownAsync());
        LightsOffNow(limit);

        // Android keeps the process, and with it this shell, when the activity is finished and started again.
        // So the next finish shuts down again, lights off included (after Reopened).
        async Task ReopenAsync(Task shutdown)
        {
            await shutdown;
            IsClosing = false; // _shutDown stays: OnDestroy follows OnStop and must not shut down twice, see Reopened
        }
    }

    /// <summary>The activity is created or resumed again after a finish (the process lived on): the next finish shuts
    /// down again.</summary>
    public void Reopened() => _shutDown = false;

    /// <summary>For the ways out that cannot wait for <see cref="ShutdownAsync"/> (a crash, the process ending): stops the live output and switches every connected device off, blocking for at most
    /// <paramref name="limit"/>. May be called on any thread; never throws.</summary>
    public void LightsOffNow(TimeSpan limit)
    {
        try
        {
            // On the pool: nothing in there may need the thread that waits here.
            Task.Run(async () =>
            {
                if (_output != null) await _output.StopAsync();
                if (_session != null) await _session.AllOffAsync(limit);
            }).Wait(limit);
        }
        catch (Exception) { /* best effort */ }
    }

    /// <summary>Whether the window may close now. With unsaved changes in the open show it may not: the user is
    /// asked, and <paramref name="close"/> is called on a yes.</summary>
    public bool CanClose(Action close)
    {
        if (_closing || Document is not { IsDirty: true } document) return true;
        document.Flush();
        document.Ask($"'{document.Name}' has changes that are not saved. Close anyway? They are offered again at the next start.", () =>
        {
            _closing = true;
            close();
            return Task.CompletedTask;
        });
        return false;
    }

    /// <summary>Shows the screen with this title; an unknown title changes nothing.</summary>
    [RelayCommand]
    private void Navigate(string title)
    {
        if (Pages.FirstOrDefault(p => p.Title == title) is { } page) CurrentPage = page;
    }
}
