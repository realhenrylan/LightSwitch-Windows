using System.Diagnostics;
using LightSwitch.Core;
using LightSwitch.Core.Ipc;

namespace LightSwitch.Tests;

public class MultiProcessLoggingAndLifecycleTests
{
    [Fact]
    public void Log_CrossProcessWrites_IncludeProcessTagAndAvoidFileLockErrors()
    {
        var logPath = Path.Combine(Path.GetTempPath(), $"LightSwitch-mplog-{Guid.NewGuid():N}.log");
        var exePath = Environment.ProcessPath;
        Assert.NotNull(exePath);

        try
        {
            Log.Initialize(logPath, "Daemon");

            // Spawn a real second OS process writing concurrently to the exact same log file.
            var testDll = typeof(MultiProcessLoggingAndLifecycleTests).Assembly.Location;
            var isDotnetHost = string.Equals(
                Path.GetFileNameWithoutExtension(exePath),
                "dotnet",
                StringComparison.OrdinalIgnoreCase);

            var startInfo = new ProcessStartInfo(exePath!)
            {
                Arguments = isDotnetHost
                    ? $"\"{testDll}\" --child-log-test \"{logPath}\" Settings 60"
                    : $"--child-log-test \"{logPath}\" Settings 60",
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var child = Process.Start(startInfo);
            Assert.NotNull(child);

            for (var i = 0; i < 60; i++)
            {
                Log.Info($"daemon-message-{i:D3}");
            }

            Assert.True(child!.WaitForExit(10_000), "Child log writer did not exit in time.");
            Assert.Equal(0, child.ExitCode);

            var lines = File.ReadAllLines(logPath);
            Assert.Equal(120, lines.Length);

            var daemonCount = lines.Count(l => l.Contains("[Daemon] [INFO] daemon-message-"));
            var settingsCount = lines.Count(l => l.Contains("[Settings] [INFO] child-message-"));
            Assert.Equal(60, daemonCount);
            Assert.Equal(60, settingsCount);
        }
        finally
        {
            // Re-point Log away from the deleted temp file before cleanup.
            Log.Initialize(Path.Combine(Path.GetTempPath(), $"LightSwitch-cleanup-{Guid.NewGuid():N}.log"));
            try { File.Delete(logPath); } catch { }
            try { File.Delete(logPath + ".old"); } catch { }
        }
    }

    [Fact]
    public void WallpaperService_AotComInterop_GetSnapshotDoesNotThrow()
    {
        var service = new WallpaperService();
        var snapshot = service.GetSnapshot();
        Assert.NotNull(snapshot);
    }

    [Fact]
    public void WallpaperService_Matches_NormalizesPathsAndChecksEveryMonitor()
    {
        var service = new WallpaperService();
        var snapshot = new WallpaperSnapshot(
            new[] { "MON1", "MON2" },
            new[] { @"C:\Wallpapers\Light.png", @"C:\Wallpapers\Light.png" },
            WallpaperPosition.Fill,
            null);

        Assert.True(service.Matches(snapshot, @"c:/Wallpapers/light.png", WallpaperPosition.Fill));
        Assert.False(service.Matches(snapshot, @"C:\Wallpapers\Light.png", WallpaperPosition.Fit));
        Assert.False(service.Matches(snapshot, @"C:\Wallpapers\Dark.png", WallpaperPosition.Fill));

        var partialMismatch = new WallpaperSnapshot(
            new[] { "MON1", "MON2" },
            new[] { @"C:\Wallpapers\Light.png", string.Empty },
            WallpaperPosition.Fill,
            null);
        Assert.False(service.Matches(partialMismatch, @"C:\Wallpapers\Light.png", WallpaperPosition.Fill));

        var spiOnly = new WallpaperSnapshot(
            Array.Empty<string>(),
            Array.Empty<string>(),
            null,
            @"C:\Wallpapers\Light.png");
        Assert.False(service.Matches(spiOnly, @"C:\Wallpapers\Light.png", WallpaperPosition.Fill));

        var missingResult = service.Apply(
            Path.Combine(Path.GetTempPath(), $"LightSwitch-missing-{Guid.NewGuid():N}.png"),
            WallpaperPosition.Fill);
        Assert.False(missingResult.Success);
    }

    [Fact]
    public void DualProcessLifecycle_FlushSaveAndExitDaemonViaIpc()
    {
        var configPath = Path.Combine(Path.GetTempPath(), $"LightSwitch-dual-{Guid.NewGuid():N}.json");
        var pipeName = $"LightSwitch.Lifecycle.{Guid.NewGuid():N}";

        try
        {
            var settingsService = new SettingsService(configPath);
            var settings = settingsService.Load();
            var engine = new AppearanceEngine(settings, new StubTheme(), new StubNightLight(), new StubWallpaper());
            var exitSignal = new ManualResetEventSlim(false);

            using var server = new IpcServer((req, _) =>
            {
                switch (req.Method)
                {
                    case IpcMethods.GetSnapshot:
                    {
                        var res = IpcEnvelope.CreateResponse(req, ok: true);
                        res.Settings = settings.Clone();
                        res.State = engine.State;
                        res.DaemonVersion = "2.1.1";
                        return Task.FromResult(res);
                    }

                    case IpcMethods.SaveSettings:
                    {
                        var next = req.Settings!.Clone();
                        next.Normalize();
                        var saveResult = settingsService.Save(next);
                        if (saveResult == SaveResult.Failed)
                        {
                            return Task.FromResult(IpcEnvelope.CreateResponse(req, ok: false, error: settingsService.LastError));
                        }

                        settings = next;
                        engine.ApplySettings(settings, req.Evaluate ?? true);
                        var res = IpcEnvelope.CreateResponse(req, ok: true);
                        res.Settings = settings.Clone();
                        res.State = engine.State;
                        return Task.FromResult(res);
                    }

                    case IpcMethods.ExitDaemon:
                        exitSignal.Set();
                        return Task.FromResult(IpcEnvelope.CreateResponse(req, ok: true));

                    default:
                        return Task.FromResult(IpcEnvelope.CreateResponse(req, ok: false));
                }
            }, pipeName);

            engine.StateChanged += (_, state) =>
            {
                var evt = IpcEnvelope.CreateEvent(IpcEvents.StateUpdated);
                evt.Settings = settings.Clone();
                evt.State = state;
                _ = server.BroadcastAsync(evt);
            };

            server.Start();

            using (var client = new IpcClient(pipeName))
            {
                client.ConnectAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                var snap = client.GetSnapshotAsync().GetAwaiter().GetResult();
                Assert.True(snap.Ok);

                // Simulate editing CloseToTray=false + schedule before closing window.
                var edited = snap.Settings!.Clone();
                edited.ScheduleMode = ScheduleMode.FixedHours;
                edited.LightTime = 420;
                edited.CloseToTray = false;

                var saveRes = client.SaveSettingsAsync(edited, evaluate: true).GetAwaiter().GetResult();
                Assert.True(saveRes.Ok);
                Assert.Equal(ScheduleMode.FixedHours, saveRes.State!.Mode);

                // Because CloseToTray is false, closing the settings window requests daemon exit.
                var exitRes = client.ExitDaemonAsync().GetAwaiter().GetResult();
                Assert.True(exitRes.Ok);
            }

            Assert.True(exitSignal.Wait(TimeSpan.FromSeconds(2)), "Daemon did not receive exit_daemon RPC.");

            var persisted = new SettingsService(configPath).Load();
            Assert.Equal(ScheduleMode.FixedHours, persisted.ScheduleMode);
            Assert.Equal(420, persisted.LightTime);
            Assert.False(persisted.CloseToTray);
        }
        finally
        {
            try { File.Delete(configPath); } catch { }
            try { File.Delete(configPath + ".tmp"); } catch { }
        }
    }

    private sealed class StubTheme : IThemeService
    {
        public bool Light { get; set; }
        public bool? GetSystemLight() => Light;
        public bool? GetAppsLight() => Light;
        public bool SetSystemLight(bool light) { Light = light; return true; }
        public bool SetAppsLight(bool light) { Light = light; return true; }
        public void BroadcastThemeChanged() { }
    }

    private sealed class StubNightLight : INightLightService
    {
        public bool IsActive => false;
    }

    private sealed class StubWallpaper : IWallpaperService
    {
        public WallpaperSnapshot GetSnapshot() => new(Array.Empty<string>(), Array.Empty<string>(), null, null);
        public WallpaperApplyResult Apply(string path, WallpaperPosition position) => new(true, 1, false, null);
        public bool Matches(WallpaperSnapshot snapshot, string path, WallpaperPosition position) => false;
    }
}
