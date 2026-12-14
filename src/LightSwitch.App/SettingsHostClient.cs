using System.Diagnostics;
using System.IO;
using System.Reflection;
using LightSwitch.Core;
using LightSwitch.Core.Ipc;
using LightSwitch.Core.Updates;
using Microsoft.UI.Dispatching;

namespace LightSwitch.App;

/// <summary>
/// Thin client host for LightSwitch.Settings.exe. Communicates with the
/// background Native AOT daemon over a Named Pipe and keeps GitHub update
/// checking/downloading local to this on-demand UI process.
/// </summary>
public sealed class SettingsHostClient : IDisposable
{
    public const string ReleasesPage = "https://github.com/realhenrylan/LightSwitch-Windows/releases";

    private readonly DispatcherQueue _dispatcher;
    private readonly GitHubReleaseClient _releaseClient;
    private readonly UpdateDownloader _updateDownloader;
    private readonly UpdateService _updateService;
    private readonly CancellationTokenSource _updateCancellation = new();
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private readonly object _snapshotGate = new();

    private IpcClient? _ipc;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateRegistration;
    private long _appliedRevision = -1;
    private bool _exiting;
    private bool _daemonExiting;

    public SettingsHostClient()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("SettingsHostClient requires the UI thread.");

        Log.Initialize(AppPaths.LogPath, "Settings");

        var asmVersion = typeof(SettingsHostClient).Assembly.GetName().Version;
        var informational = typeof(SettingsHostClient).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var versionText = !string.IsNullOrWhiteSpace(informational)
            ? informational.Split('+')[0]
            : asmVersion is not null
                ? $"{asmVersion.Major}.{asmVersion.Minor}.{Math.Max(0, asmVersion.Build)}"
                : "0.0.0";

        CurrentVersion = SemanticVersion.TryParse(versionText, out var parsed)
            ? parsed
            : SemanticVersion.Parse("0.0.0");

        InstallationMode = InstallationModeDetector.Detect(AppPaths.ExecutablePath);
        _releaseClient = new GitHubReleaseClient();
        _updateDownloader = new UpdateDownloader();
        _updateService = new UpdateService(
            CurrentVersion,
            InstallationMode,
            new UpdateStateStore(),
            _releaseClient,
            _updateDownloader,
            AppPaths.UpdatesDirectory);

        Log.Info($"LightSwitch Settings {CurrentVersion} starting ({InstallationMode}).");
    }

    public AppSettings Settings { get; private set; } = new();

    public EngineState State { get; private set; } = new();

    public string DaemonVersion { get; private set; } = string.Empty;

    public string DataDirectory => AppPaths.DataDirectory;

    public SemanticVersion CurrentVersion { get; }

    public InstallationMode InstallationMode { get; }

    public UpdateCheckResult? LastUpdateCheck { get; private set; }

    public string? StartupError { get; private set; }

    public event Action<AppSettings, EngineState>? StateUpdated;

    public event Action<UpdateCheckResult>? BackgroundUpdateChecked;

    public event Action? ActivateRequested;

    public event Action? DaemonExiting;

    public event Action? ConnectionLost;

    public async Task<bool> ConnectAndLoadAsync()
    {
        try
        {
            RegisterActivationEvent();

            var client = await ConnectToDaemonWithAutoLaunchAsync().ConfigureAwait(false);
            if (client is null)
            {
                return false;
            }

            client.EventReceived += OnIpcEventReceived;
            client.Disconnected += OnIpcDisconnected;
            _ipc = client;

            var snapshot = await client.GetSnapshotAsync().ConfigureAwait(false);
            if (snapshot.Ok != true || snapshot.Settings is null || snapshot.State is null)
            {
                StartupError = snapshot.Error ?? "无法从后台守护进程读取当前状态。";
                return false;
            }

            ApplyResponseSnapshot(snapshot);
            DaemonVersion = snapshot.DaemonVersion ?? string.Empty;

            if (Settings.CheckForUpdates)
            {
                _ = RunBackgroundUpdateCheckAsync();
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Failed to connect settings UI to daemon", ex);
            StartupError = $"无法连接到 LightSwitch 后台服务：\n{ex.Message}";
            return false;
        }
    }

    private async Task<IpcClient?> ConnectToDaemonWithAutoLaunchAsync()
    {
        var quickClient = new IpcClient();
        try
        {
            await quickClient.ConnectAsync(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false);
            return quickClient;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            await quickClient.DisposeAsync().ConfigureAwait(false);
        }

        // Daemon is not running yet (e.g. user launched LightSwitch.Settings.exe directly).
        var daemonExe = AppPaths.DaemonExecutablePath;
        if (!File.Exists(daemonExe))
        {
            StartupError = $"找不到后台守护进程：\n{daemonExe}";
            return null;
        }

        try
        {
            Log.Info($"Daemon not running; launching {daemonExe} --hidden");
            using var _ = Process.Start(new ProcessStartInfo(daemonExe)
            {
                Arguments = "--hidden",
                WorkingDirectory = Path.GetDirectoryName(daemonExe) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
            });
        }
        catch (Exception ex)
        {
            StartupError = $"无法启动 LightSwitch 后台服务：\n{ex.Message}";
            return null;
        }

        var deadline = Environment.TickCount64 + 6000;
        while (Environment.TickCount64 < deadline)
        {
            var retryClient = new IpcClient();
            try
            {
                await retryClient.ConnectAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
                return retryClient;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                await retryClient.DisposeAsync().ConfigureAwait(false);
                await Task.Delay(120).ConfigureAwait(false);
            }
        }

        StartupError = "等待 LightSwitch 后台服务就绪超时，请查看日志了解详情。";
        return null;
    }

    public async Task<string?> SaveSettingsAsync(AppSettings settings, bool evaluate = true)
    {
        if (_ipc is null || !_ipc.IsConnected)
        {
            return "与后台服务的连接已断开。";
        }

        try
        {
            settings.Normalize();
            var res = await _ipc.SaveSettingsAsync(settings, evaluate).ConfigureAwait(false);
            ApplyResponseSnapshot(res);

            return res.Ok == true ? null : res.Error ?? "无法保存设置。";
        }
        catch (Exception ex)
        {
            Log.Error("Saving settings via IPC failed", ex);
            return ex.Message;
        }
    }

    public async Task<string?> ManualApplyAsync(bool light)
    {
        if (_ipc is null || !_ipc.IsConnected)
        {
            return "与后台服务的连接已断开。";
        }

        try
        {
            var res = await _ipc.ManualApplyAsync(light).ConfigureAwait(false);
            ApplyResponseSnapshot(res);
            return res.Ok == true ? null : res.Error ?? "切换外观失败。";
        }
        catch (Exception ex)
        {
            Log.Error("ManualApply via IPC failed", ex);
            return ex.Message;
        }
    }

    public async Task<string?> RestoreAutomaticAsync()
    {
        if (_ipc is null || !_ipc.IsConnected)
        {
            return "与后台服务的连接已断开。";
        }

        try
        {
            var res = await _ipc.RestoreAutoAsync().ConfigureAwait(false);
            ApplyResponseSnapshot(res);
            return res.Ok == true ? null : res.Error ?? "恢复自动调度失败。";
        }
        catch (Exception ex)
        {
            Log.Error("RestoreAutomatic via IPC failed", ex);
            return ex.Message;
        }
    }

    public async Task<string?> ApplyWallpaperPreviewAsync(bool light)
    {
        if (_ipc is null || !_ipc.IsConnected)
        {
            return "与后台服务的连接已断开。";
        }

        try
        {
            var res = await _ipc.PreviewWallpaperAsync(light).ConfigureAwait(false);
            ApplyResponseSnapshot(res);
            return res.Ok == true ? null : res.Error ?? "壁纸应用失败。";
        }
        catch (Exception ex)
        {
            Log.Error("ApplyWallpaperPreview via IPC failed", ex);
            return ex.Message;
        }
    }

    public async Task ExitDaemonAsync()
    {
        _daemonExiting = true;
        if (_ipc is null || !_ipc.IsConnected)
        {
            return;
        }

        try
        {
            await _ipc.ExitDaemonAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"ExitDaemon RPC failed: {ex.Message}");
        }
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool manual, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
            _updateCancellation.Token);
        await _updateGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var result = await _updateService.CheckAsync(manual, linked.Token).ConfigureAwait(false);
            LastUpdateCheck = result;

            if (!manual)
            {
                NotifyBackgroundUpdate(result);
            }

            return result;
        }
        finally
        {
            _updateGate.Release();
        }
    }

    public bool IsUpdatePostponed(ReleaseInfo release) => _updateService.IsPostponed(release.Version);

    public void PostponeUpdate(ReleaseInfo release) => _updateService.Postpone(release.Version);

    public Task<UpdateDownloadResult> DownloadUpdateAsync(ReleaseInfo release, IProgress<double>? progress,
        CancellationToken cancellationToken) =>
        _updateService.DownloadAsync(release, progress, cancellationToken);

    public void OpenDownloadedFile(string path)
    {
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (File.Exists(path))
            {
                var fullPath = Path.GetFullPath(path);
                var startInfo = new ProcessStartInfo(explorer) { UseShellExecute = false };
                startInfo.ArgumentList.Add("/select,");
                startInfo.ArgumentList.Add(fullPath);
                using var _ = Process.Start(startInfo);
                return;
            }

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                var fullDirectory = Path.GetFullPath(directory);
                var startInfo = new ProcessStartInfo(explorer) { UseShellExecute = false };
                startInfo.ArgumentList.Add(fullDirectory);
                using var _ = Process.Start(startInfo);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open the downloaded update: {ex.Message}");
        }
    }

    /// <summary>Starts the verified installer only after the user explicitly confirmed it.</summary>
    public string? RunDownloadedInstaller(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return "安装程序不存在，请重新下载更新。";
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
            var updatesRoot = Path.GetFullPath(AppPaths.UpdatesDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(updatesRoot, StringComparison.OrdinalIgnoreCase) ||
                !fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return "安装程序路径无效，已拒绝启动。";
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Invalid downloaded installer path: {ex.Message}");
            return "安装程序路径无效，已拒绝启动。";
        }

        try
        {
            using var _ = Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Could not start the downloaded installer", ex);
            return $"无法启动安装程序：{ex.Message}";
        }
    }

    public void OpenDataFolder()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var startInfo = new ProcessStartInfo(explorer) { UseShellExecute = false };
            startInfo.ArgumentList.Add(Path.GetFullPath(AppPaths.DataDirectory));
            using var _ = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open the data folder: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        Log.Info("LightSwitch Settings exiting.");

        try
        {
            _updateCancellation.Cancel();
        }
        catch
        {
            // Ignore.
        }

        try
        {
            _activateRegistration?.Unregister(null);
            _activateRegistration = null;
            _activateEvent?.Dispose();
            _activateEvent = null;
        }
        catch
        {
            // Ignore.
        }

        if (_ipc is not null)
        {
            _ipc.EventReceived -= OnIpcEventReceived;
            _ipc.Disconnected -= OnIpcDisconnected;
            try
            {
                _ipc.Dispose();
            }
            catch
            {
                // Ignore.
            }

            _ipc = null;
        }

        _releaseClient.Dispose();
        _updateDownloader.Dispose();
    }

    private void RegisterActivationEvent()
    {
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, IpcProtocol.SettingsActivateEventName);
            _activateRegistration = ThreadPool.RegisterWaitForSingleObject(
                _activateEvent,
                static (state, _) =>
                {
                    if (state is SettingsHostClient self && !self._exiting)
                    {
                        self.DispatchToUi(() => self.ActivateRequested?.Invoke());
                    }
                },
                this,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not register activation event: {ex.Message}");
        }
    }

    private void ApplyResponseSnapshot(IpcEnvelope res)
    {
        lock (_snapshotGate)
        {
            if (res.Revision is { } revision)
            {
                if (revision < _appliedRevision)
                {
                    return;
                }

                _appliedRevision = revision;
            }

            if (res.Settings is not null)
            {
                var normalized = res.Settings.Clone();
                normalized.Normalize();
                Settings = normalized;
            }

            if (res.State is not null)
            {
                State = res.State;
            }
        }
    }

    private void OnIpcEventReceived(IpcEnvelope evt)
    {
        if (_exiting)
        {
            return;
        }

        switch (evt.Method)
        {
            case IpcEvents.StateUpdated:
            {
                var nextSettings = evt.Settings?.Clone();
                var nextState = evt.State;
                var revision = evt.Revision;
                DispatchToUi(() =>
                {
                    if (_exiting)
                    {
                        return;
                    }

                    AppSettings currentSettings;
                    EngineState currentState;
                    lock (_snapshotGate)
                    {
                        if (revision is { } rev)
                        {
                            if (rev <= _appliedRevision)
                            {
                                return;
                            }

                            _appliedRevision = rev;
                        }

                        if (nextSettings is not null)
                        {
                            nextSettings.Normalize();
                            Settings = nextSettings;
                        }

                        if (nextState is not null)
                        {
                            State = nextState;
                        }

                        currentSettings = Settings;
                        currentState = State;
                    }

                    StateUpdated?.Invoke(currentSettings, currentState);
                });
                break;
            }

            case IpcEvents.ActivateWindow:
                DispatchToUi(() =>
                {
                    if (!_exiting)
                    {
                        ActivateRequested?.Invoke();
                    }
                });
                break;

            case IpcEvents.DaemonExiting:
                _daemonExiting = true;
                DispatchToUi(() =>
                {
                    if (!_exiting)
                    {
                        DaemonExiting?.Invoke();
                    }
                });
                break;
        }
    }

    private void OnIpcDisconnected()
    {
        if (_exiting || _daemonExiting)
        {
            return;
        }

        DispatchToUi(() =>
        {
            if (!_exiting && !_daemonExiting)
            {
                ConnectionLost?.Invoke();
            }
        });
    }

    private async Task RunBackgroundUpdateCheckAsync()
    {
        try
        {
            await CheckForUpdatesAsync(manual: false, _updateCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Settings process is closing.
        }
        catch (Exception ex)
        {
            Log.Error("Background update check failed", ex);
        }
    }

    private void NotifyBackgroundUpdate(UpdateCheckResult result)
    {
        DispatchToUi(() =>
        {
            if (_exiting)
            {
                return;
            }

            try
            {
                BackgroundUpdateChecked?.Invoke(result);
            }
            catch (Exception ex)
            {
                Log.Error("An update UI handler failed", ex);
            }
        });
    }

    private void DispatchToUi(Action action)
    {
        if (_dispatcher.HasThreadAccess)
        {
            action();
        }
        else
        {
            _dispatcher.TryEnqueue(() => action());
        }
    }
}
