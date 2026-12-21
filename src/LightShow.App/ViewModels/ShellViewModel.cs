using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LightShow.App.ViewModels;

/// <summary>The app frame: the list of screens and the one that is showing.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly StartupInfo _startup;
    private readonly OutputEngine? _output;
    private readonly DeviceSession? _session;
    private Task _leaving = Task.CompletedTask;
    private bool _closing, _shutDown;

    /// <summary>How long the next screen waits for the one before to stop; then it is entered anyway, with a notice.</summary>
    public TimeSpan LeaveWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <param name="pages">The screens in navigation order (from the service container); the first one shows at the start.</param>
    /// <param name="document">The open show: its question (<see cref="ShowDocument.ConfirmText"/>) is shown above
    /// every screen, and unsaved changes of the last session are offered again.</param>
    public ShellViewModel(IEnumerable<PageViewModel> pages, StartupInfo startup, OutputEngine? output = null, ShowDocument? document = null,
        DeviceSession? session = null)
    {
        (_output, _startup, _session, Document) = (output, startup, session, document);
        startup.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Notice));
        if (document != null)
        {
            document.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ShowDocument.ConfirmText)) OnPropertyChanged(nameof(CanInteract));
            };
            document.OfferRestore();
        }
        Pages = [.. pages];
        CurrentPage = Pages[0];
    }

    public IReadOnlyList<PageViewModel> Pages { get; }
    public ShowDocument? Document { get; }

    /// <summary>Something the user should know whatever screen is showing, e.g. settings that could not be read.</summary>
    public string? Notice => _startup.Notice;

    [ObservableProperty] public partial PageViewModel CurrentPage { get; set; }

    /// <summary>The screen that was left is still stopping what it did (e.g. switching its lights off).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanInteract))] public partial bool IsLeaving { get; private set; }

    /// <summary>False while the screen must not be used: the one before is still stopping, or a question is open.</summary>
    public bool CanInteract => !IsLeaving && Document?.ConfirmText == null;

    partial void OnCurrentPageChanged(PageViewModel oldValue, PageViewModel newValue) => _ = SwitchAsync(oldValue, newValue);

    /// <summary>The screen that was left stops first; only then the new one is entered, so their device commands
    /// never overlap.</summary>
    private async Task SwitchAsync(PageViewModel? old, PageViewModel now)
    {
        var all = _leaving = Task.WhenAll(_leaving, Leave(old)); // also one that was left before and is not done yet
        if (!all.IsCompleted)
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
                    _startup.Notice = $"'{old?.Title}' is taking long to stop what it was doing. If the lights are still on, wait a moment before using them here.";
                }
            }
            if (_leaving != all && _leaving != Task.CompletedTask) return; // left again meanwhile: that switch goes on from here
            IsLeaving = false;
        }
        if (CurrentPage != now) return;
        now.Entered();
        // The devices screen may have changed the registry since the installations were read.
        (now as InstallationsViewModel)?.Refresh();
    }

    private static async Task Leave(PageViewModel? page)
    {
        try
        {
            if (page != null) await page.LeaveAsync();
        }
        catch (Exception) { /* a screen that fails to stop must not keep the next one from showing */ }
    }

    /// <summary>The app is closing: the current screen stops what it does and the live output ends, lights off.
    /// Never faults.</summary>
    public Task ShutdownAsync()
    {
        try { Document?.Flush(); } // first and at once: the rest can take seconds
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
        _ = ShutdownAsync();
        LightsOffNow(limit);
    }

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
