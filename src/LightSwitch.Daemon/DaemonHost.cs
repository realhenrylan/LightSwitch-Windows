using System.Diagnostics;
using System.Reflection;
using LightSwitch.Core;
using LightSwitch.Core.Ipc;

namespace LightSwitch.Daemon;

/// <summary>
/// Owns the long-lived appearance services, Win32 tray icon, global hotkey,
/// and IPC server inside the Native AOT daemon process.
/// </summary>
internal sealed class DaemonHost : IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly ThemeService _themeService;
    private readonly WallpaperService _wallpaperService;
    private readonly NightLightService _nightLightService;
    private readonly StartupService _startupService;
    private readonly NightLightWatcher _nightLightWatcher;
    private readonly AppearanceEngine _engine;
    private readonly TrayHost _tray;
    private readonly string _daemonVersion;
    private readonly bool _startHidden;

    private Win32Dispatcher? _dispatcher;
    private IpcServer? _ipcServer;
    private long _snapshotRevision;
    private bool _exiting;
    private bool _disposed;

    public DaemonHost(string[] args)
    {
        Log.Initialize(AppPaths.LogPath, "Daemon");

        var asmVersion = typeof(DaemonHost).Assembly.GetName().Version;
        var informational = typeof(DaemonHost).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        _daemonVersion = !string.IsNullOrWhiteSpace(informational)
            ? informational.Split('+')[0]
            : asmVersion is not null
                ? $"{asmVersion.Major}.{asmVersion.Minor}.{Math.Max(0, asmVersion.Build)}"
                : "0.0.0";

        Log.Info($"LightSwitch daemon {_daemonVersion} starting; args: {string.Join(' ', args)}");

        _settingsService = new SettingsService();
        Settings = _settingsService.Load();

        _themeService = new ThemeService();
        _wallpaperService = new WallpaperService();
        _nightLightService = new NightLightService();
        _startupService = new StartupService();
        _engine = new AppearanceEngine(Settings, _themeService, _nightLightService, _wallpaperService);

        _nightLightWatcher = new NightLightWatcher();
        _tray = new TrayHost();

        _startHidden = args.Any(a =>
            a.Equals("--startup", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--hidden", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
    }

    public AppSettings Settings { get; private set; }

    public void Run()
    {
        _tray.ShowRequested += ShowSettingsWindow;
        _tray.ToggleThemeRequested += () => _engine.ManualToggle();
        _tray.LightRequested += () => _engine.ManualApply(true);
        _tray.DarkRequested += () => _engine.ManualApply(false);
        _tray.AutoToggleRequested += ToggleAutoSchedule;
        _tray.ExitRequested += Exit;
        _tray.SystemChanged += () => _tray.ScheduleSystemDebounce(500);
        _tray.EvalTimerTick += OnEvalTimerTick;
        _tray.SystemDebounceTick += OnSystemDebounceTick;

        _tray.Create("LightSwitch");
        if (_tray.Hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to create the tray host window.");
        }

        _dispatcher = new Win32Dispatcher(_tray.Hwnd);
        _tray.DispatchRequested += _dispatcher.Drain;
        _tray.SetHotkey(Settings.HotkeyEnabled);

        if (Settings.RunAtStartup && !_startupService.IsEnabled)
        {
            if (!_startupService.TrySetEnabled(true, out var startupError))
            {
                Log.Warn($"Could not refresh the startup entry: {startupError}");
            }
        }

        _engine.StateChanged += OnStateChanged;
        _nightLightWatcher.Changed += OnNightLightChanged;
        _nightLightWatcher.Start();

        _tray.StartPeriodicTimer(30_000);
        _engine.Evaluate(EvaluationTrigger.Startup);
        UpdateTray();

        _ipcServer = new IpcServer(HandleIpcRequestAsync);
        _ipcServer.Start();

        if (!_startHidden)
        {
            ShowSettingsWindow();
        }

        while (!_exiting && NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(in msg);
            NativeMethods.DispatchMessageW(in msg);
        }
    }

    public void ShowSettingsWindow()
    {
        if (_exiting)
        {
            return;
        }

        if (_ipcServer is { ConnectedClientCount: > 0 })
        {
            GrantForegroundToSettingsClients();
            _ = _ipcServer.BroadcastAsync(IpcEnvelope.CreateEvent(IpcEvents.ActivateWindow));
            return;
        }

        // If the settings process is already starting up (mutex held) but has not
        // finished connecting to the pipe yet, signal its activation event rather
        // than launching a second process.
        if (TrySignalSettingsActivateEvent())
        {
            return;
        }

        var settingsExe = AppPaths.SettingsExecutablePath;
        if (!File.Exists(settingsExe))
        {
            Log.Error($"Settings executable not found: {settingsExe}");
            NativeMethods.MessageBoxW(
                IntPtr.Zero,
                $"找不到设置程序：\n{settingsExe}",
                "LightSwitch",
                0x10);
            return;
        }

        try
        {
            NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            var startInfo = new ProcessStartInfo(settingsExe)
            {
                WorkingDirectory = Path.GetDirectoryName(settingsExe) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
            };
            using var process = Process.Start(startInfo);
            if (process is not null)
            {
                try
                {
                    NativeMethods.AllowSetForegroundWindow((uint)process.Id);
                }
                catch
                {
                    // Best effort only.
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Failed to launch settings window", ex);
            NativeMethods.MessageBoxW(
                IntPtr.Zero,
                $"无法启动设置窗口：\n{ex.Message}",
                "LightSwitch",
                0x10);
        }
    }

    private void GrantForegroundToSettingsClients()
    {
        if (_ipcServer is null)
        {
            return;
        }

        var pids = _ipcServer.GetConnectedClientProcessIds();
        if (pids.Count == 0)
        {
            NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            return;
        }

        foreach (var pid in pids)
        {
            NativeMethods.AllowSetForegroundWindow(pid);
        }
    }

    private static bool TrySignalSettingsActivateEvent()
    {
        try
        {
            if (!Mutex.TryOpenExisting(IpcProtocol.SettingsSingleInstanceMutexName, out var existingMutex))
            {
                return false;
            }

            existingMutex.Dispose();
            NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            if (EventWaitHandle.TryOpenExisting(IpcProtocol.SettingsActivateEventName, out var activateEvent))
            {
                using (activateEvent)
                {
                    activateEvent.Set();
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private Task<IpcEnvelope> HandleIpcRequestAsync(IpcEnvelope request, CancellationToken cancellationToken)
    {
        var dispatcher = _dispatcher ?? throw new InvalidOperationException("Dispatcher is not initialized.");
        return dispatcher.InvokeAsync(() => ExecuteIpcRequestOnSta(request));
    }

    private IpcEnvelope ExecuteIpcRequestOnSta(IpcEnvelope request)
    {
        switch (request.Method)
        {
            case IpcMethods.GetSnapshot:
            {
                var res = IpcEnvelope.CreateResponse(request, ok: true);
                res.Settings = Settings.Clone();
                res.State = _engine.State;
                res.DaemonVersion = _daemonVersion;
                res.Revision = _snapshotRevision;
                return res;
            }

            case IpcMethods.SaveSettings:
            {
                var next = request.Settings?.Clone() ?? new AppSettings();
                var evaluate = request.Evaluate ?? true;
                var error = SaveSettings(next, evaluate);
                var res = IpcEnvelope.CreateResponse(request, ok: error is null, error: error);
                res.Settings = Settings.Clone();
                res.State = _engine.State;
                res.Revision = _snapshotRevision;
                return res;
            }

            case IpcMethods.ManualApply:
            {
                _engine.ManualApply(request.Light ?? false);
                var res = IpcEnvelope.CreateResponse(request, ok: true);
                res.Settings = Settings.Clone();
                res.State = _engine.State;
                res.Revision = _snapshotRevision;
                return res;
            }

            case IpcMethods.RestoreAuto:
            {
                _engine.ClearManualOverride();
                var res = IpcEnvelope.CreateResponse(request, ok: true);
                res.Settings = Settings.Clone();
                res.State = _engine.State;
                res.Revision = _snapshotRevision;
                return res;
            }

            case IpcMethods.PreviewWallpaper:
            {
                _engine.ManualApplyWallpaper(request.Light ?? false);
                var res = IpcEnvelope.CreateResponse(request, ok: true);
                res.Settings = Settings.Clone();
                res.State = _engine.State;
                res.Revision = _snapshotRevision;
                return res;
            }

            case IpcMethods.ExitDaemon:
            {
                var res = IpcEnvelope.CreateResponse(request, ok: true);
                var hwnd = _tray.Hwnd;
                // Delay posting MsgExit briefly so IpcServer can flush the response
                // back to SettingsHostClient before Exit() disposes the pipe.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(50).ConfigureAwait(false);
                    if (hwnd != IntPtr.Zero)
                    {
                        NativeMethods.PostMessageW(hwnd, NativeMethods.MsgExit, IntPtr.Zero, IntPtr.Zero);
                    }
                });
                return res;
            }

            default:
                return IpcEnvelope.CreateResponse(request, ok: false, error: $"Unsupported IPC method '{request.Method}'.");
        }
    }

    private string? SaveSettings(AppSettings settings, bool evaluate = true)
    {
        try
        {
            settings.Normalize();
            var previousStartup = Settings.RunAtStartup;

            if (_settingsService.Save(settings) == SaveResult.Failed)
            {
                return _settingsService.LastError ?? "无法保存设置。";
            }

            Settings = settings.Clone();
            _snapshotRevision++;
            _engine.ApplySettings(Settings, evaluate);
            _tray.SetHotkey(Settings.HotkeyEnabled);
            UpdateTray();

            if (Settings.RunAtStartup != previousStartup)
            {
                if (!_startupService.TrySetEnabled(Settings.RunAtStartup, out var startupError))
                {
                    return startupError ?? "无法更新开机启动项。";
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Saving settings failed", ex);
            return ex.Message;
        }
    }

    private void ToggleAutoSchedule()
    {
        var settings = Settings.Clone();
        settings.ScheduleMode = settings.ScheduleMode == ScheduleMode.Off
            ? ScheduleMode.FixedHours
            : ScheduleMode.Off;
        var error = SaveSettings(settings);
        if (error is not null)
        {
            Log.Warn($"Toggle auto schedule failed: {error}");
        }
    }

    private void OnEvalTimerTick()
    {
        if (!_exiting)
        {
            _engine.Evaluate(EvaluationTrigger.Timer);
        }
    }

    private void OnSystemDebounceTick()
    {
        if (!_exiting)
        {
            _engine.Evaluate(EvaluationTrigger.SystemEvent);
        }
    }

    private void OnNightLightChanged(object? sender, EventArgs e)
    {
        _dispatcher?.Post(() =>
        {
            if (!_exiting)
            {
                _engine.Evaluate(EvaluationTrigger.NightLightChanged);
            }
        });
    }

    private void OnStateChanged(object? sender, EngineState state)
    {
        void Update()
        {
            if (_exiting)
            {
                return;
            }

            _snapshotRevision++;
            UpdateTray();
            if (_ipcServer is { ConnectedClientCount: > 0 })
            {
                var evt = IpcEnvelope.CreateEvent(IpcEvents.StateUpdated);
                evt.Settings = Settings.Clone();
                evt.State = state;
                evt.Revision = _snapshotRevision;
                _ = _ipcServer.BroadcastAsync(evt);
            }
        }

        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            Update();
        }
        else
        {
            _dispatcher.Post(Update);
        }
    }

    private void UpdateTray()
    {
        var state = _engine.State;
        var appearance = state.IsSystemLight ? "浅色" : "深色";
        var mode = state.Mode switch
        {
            ScheduleMode.FixedHours => "固定时间",
            ScheduleMode.SunsetToSunrise => "日出日落",
            ScheduleMode.FollowNightLight => "跟随夜灯",
            _ => "自动调度关闭",
        };

        var next = state.NextSwitchAt is { } time ? $"，下次 {time:HH:mm}" : string.Empty;
        var manual = state.IsManualOverride ? "，手动覆盖中" : string.Empty;
        _tray.AutoEnabled = Settings.ScheduleMode != ScheduleMode.Off;
        _tray.UpdateTooltip($"LightSwitch · {appearance} · {mode}{next}{manual}");
    }

    public void Exit()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        Log.Info("LightSwitch daemon exiting.");

        try
        {
            if (_ipcServer is { ConnectedClientCount: > 0 })
            {
                _ipcServer.BroadcastAsync(IpcEnvelope.CreateEvent(IpcEvents.DaemonExiting))
                    .Wait(TimeSpan.FromMilliseconds(250));
            }
        }
        catch
        {
            // Best effort notification only.
        }

        Dispose();
        NativeMethods.PostQuitMessage(0);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _engine.StateChanged -= OnStateChanged;
            _nightLightWatcher.Changed -= OnNightLightChanged;
            _nightLightWatcher.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn($"Cleanup failed: {ex.Message}");
        }

        try
        {
            _ipcServer?.Dispose();
            _ipcServer = null;
        }
        catch
        {
            // Ignore.
        }

        try
        {
            _tray.Dispose();
        }
        catch
        {
            // Ignore.
        }
    }
}
