using System.Collections.Concurrent;
using System.IO.Pipes;
using LightSwitch.Core;
using LightSwitch.Core.Ipc;

namespace LightSwitch.Tests;

public class IpcTransportTests
{
    [Fact]
    public void IpcServer_And_IpcClient_RoundTripAllRpcMethods()
    {
        var pipeName = $"LightSwitch.Test.{Guid.NewGuid():N}";
        var currentSettings = new AppSettings { ScheduleMode = ScheduleMode.FixedHours, LightTime = 480, DarkTime = 1200 };
        var currentState = new EngineState { Mode = ScheduleMode.FixedHours, IsSystemLight = true, IsLightTarget = true };
        var exitCalled = false;

        using var server = new IpcServer((req, _) =>
        {
            switch (req.Method)
            {
                case IpcMethods.GetSnapshot:
                {
                    var res = IpcEnvelope.CreateResponse(req, ok: true);
                    res.Settings = currentSettings.Clone();
                    res.State = currentState;
                    res.DaemonVersion = "2.1.1";
                    return Task.FromResult(res);
                }

                case IpcMethods.SaveSettings:
                {
                    currentSettings = req.Settings!.Clone();
                    currentState = currentState with { Mode = currentSettings.ScheduleMode };
                    var res = IpcEnvelope.CreateResponse(req, ok: true);
                    res.Settings = currentSettings.Clone();
                    res.State = currentState;
                    return Task.FromResult(res);
                }

                case IpcMethods.ManualApply:
                {
                    currentState = currentState with { IsManualOverride = true, ManualLight = req.Light };
                    var res = IpcEnvelope.CreateResponse(req, ok: true);
                    res.Settings = currentSettings.Clone();
                    res.State = currentState;
                    return Task.FromResult(res);
                }

                case IpcMethods.RestoreAuto:
                {
                    currentState = currentState with { IsManualOverride = false, ManualLight = null };
                    var res = IpcEnvelope.CreateResponse(req, ok: true);
                    res.Settings = currentSettings.Clone();
                    res.State = currentState;
                    return Task.FromResult(res);
                }

                case IpcMethods.PreviewWallpaper:
                {
                    currentState = currentState with
                    {
                        LastAction = req.Light == true ? "preview-light" : "preview-dark",
                    };
                    var res = IpcEnvelope.CreateResponse(req, ok: true);
                    res.Settings = currentSettings.Clone();
                    res.State = currentState;
                    return Task.FromResult(res);
                }

                case IpcMethods.ExitDaemon:
                    exitCalled = true;
                    return Task.FromResult(IpcEnvelope.CreateResponse(req, ok: true));

                default:
                    return Task.FromResult(IpcEnvelope.CreateResponse(req, ok: false, error: "unknown"));
            }
        }, pipeName);

        server.Start();

        using var client = new IpcClient(pipeName);
        client.ConnectAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

        var snapshot = client.GetSnapshotAsync().GetAwaiter().GetResult();
        Assert.True(snapshot.Ok);
        Assert.Equal("2.1.1", snapshot.DaemonVersion);
        Assert.Equal(ScheduleMode.FixedHours, snapshot.Settings!.ScheduleMode);

        var updated = snapshot.Settings.Clone();
        updated.ScheduleMode = ScheduleMode.SunsetToSunrise;
        updated.LightWallpaper = @"C:\Wallpapers\日出.png";
        var saved = client.SaveSettingsAsync(updated, evaluate: true).GetAwaiter().GetResult();
        Assert.True(saved.Ok);
        Assert.Equal(ScheduleMode.SunsetToSunrise, saved.Settings!.ScheduleMode);
        Assert.Equal(ScheduleMode.SunsetToSunrise, saved.State!.Mode);

        var manual = client.ManualApplyAsync(false).GetAwaiter().GetResult();
        Assert.True(manual.Ok);
        Assert.True(manual.State!.IsManualOverride);
        Assert.False(manual.State.ManualLight);

        var restored = client.RestoreAutoAsync().GetAwaiter().GetResult();
        Assert.True(restored.Ok);
        Assert.False(restored.State!.IsManualOverride);
        Assert.Null(restored.State.ManualLight);

        var preview = client.PreviewWallpaperAsync(true).GetAwaiter().GetResult();
        Assert.True(preview.Ok);
        Assert.Equal("preview-light", preview.State!.LastAction);

        var exited = client.ExitDaemonAsync().GetAwaiter().GetResult();
        Assert.True(exited.Ok);
        Assert.True(exitCalled);
    }

    [Fact]
    public void IpcServer_BroadcastsPushEvents_EvenWhileRequestsAreInFlight()
    {
        var pipeName = $"LightSwitch.Test.{Guid.NewGuid():N}";
        using var server = new IpcServer((req, _) =>
        {
            var res = IpcEnvelope.CreateResponse(req, ok: true);
            res.State = new EngineState { LastAction = req.Id };
            return Task.FromResult(res);
        }, pipeName);
        server.Start();

        using var client1 = new IpcClient(pipeName);
        using var client2 = new IpcClient(pipeName);
        client1.ConnectAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        client2.ConnectAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

        var events1 = new ConcurrentQueue<IpcEnvelope>();
        var events2 = new ConcurrentQueue<IpcEnvelope>();
        var done1 = new ManualResetEventSlim(false);
        var done2 = new ManualResetEventSlim(false);

        client1.EventReceived += evt =>
        {
            events1.Enqueue(evt);
            if (evt.Method == IpcEvents.DaemonExiting)
            {
                done1.Set();
            }
        };
        client2.EventReceived += evt =>
        {
            events2.Enqueue(evt);
            if (evt.Method == IpcEvents.DaemonExiting)
            {
                done2.Set();
            }
        };

        // Ensure server has registered both connections before broadcasting.
        SpinWait.SpinUntil(() => server.ConnectedClientCount == 2, TimeSpan.FromSeconds(2));
        Assert.Equal(2, server.ConnectedClientCount);

        var stateEvt = IpcEnvelope.CreateEvent(IpcEvents.StateUpdated);
        stateEvt.Settings = new AppSettings { ScheduleMode = ScheduleMode.FollowNightLight };
        stateEvt.State = new EngineState { Mode = ScheduleMode.FollowNightLight, NightLightActive = true };

        var pushTask = Task.Run(async () =>
        {
            await server.BroadcastAsync(stateEvt);
            await server.BroadcastAsync(IpcEnvelope.CreateEvent(IpcEvents.ActivateWindow));
            await server.BroadcastAsync(IpcEnvelope.CreateEvent(IpcEvents.DaemonExiting));
        });

        var rpcTasks = Enumerable.Range(0, 10).Select(async _ =>
        {
            var req = IpcEnvelope.CreateRequest(IpcMethods.RestoreAuto);
            var res = await client1.RequestAsync(req);
            Assert.True(res.Ok);
            Assert.Equal(req.Id, res.State!.LastAction);
        }).ToArray();

        Task.WaitAll(new Task[] { pushTask }.Concat(rpcTasks).ToArray(), TimeSpan.FromSeconds(5));
        Assert.True(done1.Wait(TimeSpan.FromSeconds(3)), "Client 1 did not receive daemon_exiting.");
        Assert.True(done2.Wait(TimeSpan.FromSeconds(3)), "Client 2 did not receive daemon_exiting.");

        Assert.Equal(3, events1.Count);
        Assert.Equal(3, events2.Count);
        Assert.True(events1.TryDequeue(out var first1));
        Assert.Equal(IpcEvents.StateUpdated, first1!.Method);
        Assert.True(first1.State!.NightLightActive);
        Assert.Equal(ScheduleMode.FollowNightLight, first1.Settings!.ScheduleMode);
    }

    [Fact]
    public void IpcServer_HandlerError_ReturnsFailureResponseWithoutDroppingConnection()
    {
        var pipeName = $"LightSwitch.Test.{Guid.NewGuid():N}";
        var failNext = true;

        using var server = new IpcServer((req, _) =>
        {
            if (failNext)
            {
                failNext = false;
                throw new InvalidOperationException("simulated failure");
            }

            return Task.FromResult(IpcEnvelope.CreateResponse(req, ok: true));
        }, pipeName);
        server.Start();

        using var client = new IpcClient(pipeName);
        client.ConnectAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

        var errRes = client.RestoreAutoAsync().GetAwaiter().GetResult();
        Assert.False(errRes.Ok);
        Assert.Equal("simulated failure", errRes.Error);

        var okRes = client.RestoreAutoAsync().GetAwaiter().GetResult();
        Assert.True(okRes.Ok);
    }

    [Fact]
    public void IpcClient_RaisesDisconnected_WhenServerCloses()
    {
        var pipeName = $"LightSwitch.Test.{Guid.NewGuid():N}";
        var server = new IpcServer((req, _) => Task.FromResult(IpcEnvelope.CreateResponse(req, ok: true)), pipeName);
        server.Start();

        using var client = new IpcClient(pipeName);
        var disconnected = new ManualResetEventSlim(false);
        client.Disconnected += () => disconnected.Set();
        client.ConnectAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

        server.Dispose();

        Assert.True(disconnected.Wait(TimeSpan.FromSeconds(3)), "Client should notify Disconnected when server disposes.");
    }

    [Fact]
    public void IpcServer_RejectsOversizedFrame_WithoutCrashing()
    {
        var pipeName = $"LightSwitch.Test.{Guid.NewGuid():N}";
        using var server = new IpcServer((req, _) => Task.FromResult(IpcEnvelope.CreateResponse(req, ok: true)), pipeName);
        server.Start();

        using (var rawPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                   PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            rawPipe.Connect(3000);
            var oversized = new byte[IpcProtocol.MaxMessageBytes + 128];
            Array.Fill(oversized, (byte)'a');
            oversized[^1] = (byte)'\n';
            try
            {
                rawPipe.Write(oversized, 0, oversized.Length);
                rawPipe.Flush();
            }
            catch (IOException)
            {
                // Server may close the pipe before the entire oversized payload flushes.
            }
        }

        // A well-behaved client must still be able to connect and complete an RPC.
        using var client = new IpcClient(pipeName);
        client.ConnectAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        var res = client.RestoreAutoAsync().GetAwaiter().GetResult();
        Assert.True(res.Ok);
    }
}
