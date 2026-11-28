using System.IO;
using System.Security.Principal;
using System.Windows;
using LunaDesktop.Browser;
using LunaDesktop.Diagnostics;
using LunaDesktop.Shell;
using LunaDesktop.State;
using Microsoft.Win32;

namespace LunaDesktop;

public partial class App : Application
{
    private Mutex? processLock;
    private bool ownsLock;
    private EventWaitHandle? showRequest;
    private RegisteredWaitHandle? showRegistration;
    private ThemeCoordinator? coordinator;
    private ThemePlatform? themePlatform;
    private ControlWindow? control;
    private ExplorerWindow? explorer;
    private string? startupError;
    private string? directory;
    private ThemePreferenceStore? preferencesStore;
    private bool sessionEnding;
    private bool subscribedToDisplayChanges;
    private int taskbarRefreshQueued;
    private int displayRefreshRequested;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            MessageBox.Show("11toXP requires Windows 11.", "11toXP", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(2);
            return;
        }
        if (e.Args is ["--status"] or ["--status", "--state-dir", _])
        {
            Shutdown(CliStatus.Run(e.Args.Length == 3 ? e.Args[2] : null));
            return;
        }
        if (e.Args is ["--restore", "--dry-run"] or ["--restore", "--dry-run", "--state-dir", _])
        {
            Shutdown(CliStatus.Run(e.Args.Length == 4 ? e.Args[3] : null, restorePreview: true));
            return;
        }
        if (e.Args is ["--preview"])
        {
            control = new ControlWindow(this, preview: true);
            control.Show();
            return;
        }
        if (e.Args is ["--self-test"])
        {
            Shutdown(ThemeChecks.Run());
            return;
        }
        if (e.Args.Length > 0 && e.Args is not ["--background"] and not ["--restore"])
        {
            Shutdown(2);
            return;
        }

        var restoreOnly = e.Args is ["--restore"];
        var background = e.Args is ["--background"];
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User?.Value ?? throw new InvalidOperationException("Windows did not identify the current user.");
            var eventName = $@"Local\11toXP.Show.{user}";
            processLock = new Mutex(false, $@"Global\11toXP.State.{user}");
            try { ownsLock = processLock.WaitOne(0); }
            catch (AbandonedMutexException) { ownsLock = true; }
            if (!ownsLock)
            {
                if (background)
                {
                    Shutdown();
                    return;
                }
                if (!restoreOnly && EventWaitHandle.TryOpenExisting(eventName, out var request))
                {
                    using (request)
                        request.Set();
                    Shutdown();
                    return;
                }
                Shutdown(3);
                return;
            }
            showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
            showRegistration = ThreadPool.RegisterWaitForSingleObject(
                showRequest, (_, _) => Dispatcher.BeginInvoke(ShowControl), null, Timeout.Infinite, executeOnlyOnce: false);
            directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "11toXP");
            preferencesStore = new ThemePreferenceStore(directory);
            var platform = new ThemePlatform(directory, ShowControl, ShowWindowsTaskbar, ExplorerRestarted, ShellFaulted,
                path => OpenXpExplorer(coordinator?.State?.Preferences.Variant ?? LunaVariant.Blue, path),
                ToggleTrayReveal, () => coordinator?.TrayRevealed == true, RequestTaskbarResize);
            coordinator = new ThemeCoordinator(new ThemeJournal(directory), platform, preferencesStore);
            coordinator.Load();
            themePlatform = platform;
        }
        catch (Exception error)
        {
            startupError = error.Message;
            coordinator = null;
            if (restoreOnly)
            {
                Shutdown(1);
                return;
            }
            ShowControl();
            return;
        }

        if (restoreOnly)
        {
            try
            {
                coordinator.Restore();
                Shutdown();
            }
            catch
            {
                Shutdown(1);
            }
            return;
        }
        SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
        subscribedToDisplayChanges = true;
        try { coordinator.Resume(); }
        catch (Exception error) { startupError = error.Message; }
        if (!background || startupError is not null || coordinator.State is { Phase: not ThemePhase.Active })
            ShowControl();
        else if (coordinator.State is null)
            Shutdown();
    }

    internal ThemeCoordinator? Coordinator => coordinator;
    internal string? StartupError => startupError;
    internal string? StateDirectory => directory;
    internal bool IsSessionEnding => sessionEnding;
    internal ThemePreferences SavedPreferences => preferencesStore?.Load() ?? ThemePreferences.Default;
    internal bool CanFocusXpTaskbar => themePlatform?.CanFocusXpTaskbar == true;
    internal bool TryFocusXpTaskbar() => themePlatform?.TryFocusXpTaskbar() == true;
    internal void ClearStartupError() => startupError = null;
    internal ShellDisplay[] GetTaskbarDisplays() => ShellDisplay.Enumerate();
    internal event Action? TaskbarDisplaysChanged;

    internal void OpenXpExplorer(LunaVariant variant, string? path = null)
    {
        if (sessionEnding)
            return;
        if (explorer is null)
        {
            explorer = new ExplorerWindow(variant, directory);
            explorer.Closed += (_, _) => explorer = null;
            explorer.Show();
            explorer.NavigateTo(path);
        }
        else
        {
            explorer.SetVariant(variant);
            if (path is not null)
                explorer.NavigateTo(path);
            if (explorer.WindowState == WindowState.Minimized)
                explorer.WindowState = WindowState.Normal;
        }
        explorer.Activate();
    }

    internal void UpdateXpExplorerVariant(LunaVariant variant) => explorer?.SetVariant(variant);

    internal void CloseControl(bool preview)
    {
        if (sessionEnding)
            return;
        if (preview || coordinator?.State is null)
        {
            Shutdown();
            return;
        }
        control?.Hide();
    }

    private void ShowControl()
    {
        if (sessionEnding || Dispatcher.HasShutdownStarted)
            return;
        control ??= new ControlWindow(this, preview: false);
        control.Show();
        if (control.WindowState == WindowState.Minimized)
            control.WindowState = WindowState.Normal;
        control.Activate();
    }

    private void ShowWindowsTaskbar()
    {
        if (sessionEnding)
            return;
        ShowControl();
        control?.PerformOperation(() => coordinator?.ShowWindowsTaskbar(), "Windows taskbar shown. Repair resumes the XP taskbar.");
    }

    private void RequestTaskbarResize(TaskbarButtonSize size)
    {
        if (sessionEnding || coordinator?.IsTaskbarPreviewActive != false)
            return;
        ShowControl();
        control?.RequestTaskbarResize(size);
    }

    private void ToggleTrayReveal()
    {
        if (sessionEnding || coordinator is null)
            return;
        try { coordinator.ToggleTrayReveal(); }
        finally { control?.RefreshStatus(); }
    }

    private void DisplaySettingsChanged(object? sender, EventArgs args)
    {
        Interlocked.Exchange(ref displayRefreshRequested, 1);
        ExplorerRestarted();
    }

    private void ExplorerRestarted()
    {
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref taskbarRefreshQueued, 1) != 0)
            return;
        Dispatcher.BeginInvoke(RefreshTaskbars);
    }

    private void RefreshTaskbars()
    {
        Interlocked.Exchange(ref taskbarRefreshQueued, 0);
        if (sessionEnding)
            return;
        bool topologyChanged = Interlocked.Exchange(ref displayRefreshRequested, 0) != 0;
        try
        {
            if (topologyChanged)
            {
                try { coordinator?.DisplayTopologyChanged(); }
                finally { TaskbarDisplaysChanged?.Invoke(); }
            }
            else
            {
                coordinator?.ExplorerRestarted();
            }
            control?.RefreshStatus();
        }
        catch (Exception error) { ShellFaulted(error); }
    }

    private void ShellFaulted(Exception fault)
    {
        if (sessionEnding)
            return;
        startupError = fault.Message;
        try { coordinator?.RecoverShellFault(fault); }
        catch (Exception error) { startupError += " " + error.Message; }
        ShowControl();
        control?.RefreshStatus();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        sessionEnding = !e.Cancel;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (subscribedToDisplayChanges)
            SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
        try
        {
            if (sessionEnding && coordinator?.State is { Preferences.StartWithWindows: false })
            {
                try { coordinator.Restore(); }
                catch { /* The journal retains pending work for the next launch. */ }
                try { coordinator.StopShell(); }
                catch { /* Allow Windows to finish ending the session. */ }
            }
            else
            {
                try { coordinator?.StopShell(); }
                catch { /* The preview rollback record retains pending work for the next launch. */ }
            }
        }
        finally
        {
            showRegistration?.Unregister(null);
            showRequest?.Dispose();
            if (ownsLock)
                processLock?.ReleaseMutex();
            processLock?.Dispose();
            base.OnExit(e);
        }
    }
}
