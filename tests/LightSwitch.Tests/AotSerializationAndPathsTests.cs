using System.Text;
using System.Text.Json;
using LightSwitch.Core;
using LightSwitch.Core.Ipc;
using LightSwitch.Core.Serialization;
using LightSwitch.Core.Updates;

namespace LightSwitch.Tests;

public class AotSerializationAndPathsTests
{
    [Fact]
    public void SettingsService_SourceGen_PreservesCommentsTrailingCommasAndUnescapedChinese()
    {
        var path = Path.Combine(Path.GetTempPath(), $"LightSwitch-aot-cfg-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
        {
          // Single-line comment
          "SCHEDULEMODE": "SunsetToSunrise",
          "changeWallpaper": true,
          "lightWallpaper": "C:\\壁纸\\浅色 壁纸.png",
          "darkWallpaper": "C:\\壁纸\\深色 壁纸.png",
          "wallpaperPosition": "Span",
          "sunrise_offset": -15,
          "sunset_offset": 20, /* inline comment */
        }
        """, new UTF8Encoding(false));

        try
        {
            var service = new SettingsService(path);
            var loaded = service.Load();

            Assert.Equal(ScheduleMode.SunsetToSunrise, loaded.ScheduleMode);
            Assert.True(loaded.ChangeWallpaper);
            Assert.Equal(@"C:\壁纸\浅色 壁纸.png", loaded.LightWallpaper);
            Assert.Equal(@"C:\壁纸\深色 壁纸.png", loaded.DarkWallpaper);
            Assert.Equal(WallpaperPosition.Span, loaded.WallpaperPosition);
            Assert.Equal(-15, loaded.SunriseOffset);
            Assert.Equal(20, loaded.SunsetOffset);

            loaded.LightTime = 450;
            Assert.Equal(SaveResult.Saved, service.Save(loaded));

            var savedJson = File.ReadAllText(path, Encoding.UTF8);
            Assert.True(savedJson.Contains("\"scheduleMode\": \"SunsetToSunrise\""), "Enum should serialize as string.");
            Assert.True(savedJson.Contains("\"wallpaperPosition\": \"Span\""), "WallpaperPosition should serialize as string.");
            Assert.True(savedJson.Contains("浅色 壁纸.png"), "Chinese characters should remain unescaped.");
            Assert.True(savedJson.Contains("\"sunrise_offset\": -15"), "Legacy snake_case key should be preserved.");
            Assert.True(savedJson.Contains("\"sunset_offset\": 20"), "Legacy snake_case key should be preserved.");
            Assert.True(savedJson.Contains("\n"), "Saved config should remain indented.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UpdateStateStore_SourceGen_RoundTripsWithCommentsAndTrailingCommas()
    {
        var path = Path.Combine(Path.GetTempPath(), $"LightSwitch-aot-upd-{Guid.NewGuid():N}.json");
        var checkTime = new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero);
        File.WriteAllText(path, """
        {
          // Previous check timestamp
          "LASTCHECKUTC": "2026-12-01T08:30:00+00:00",
          "postponedVersion": "2.2.0",
        }
        """, new UTF8Encoding(false));

        try
        {
            var store = new UpdateStateStore(path);
            var loaded = store.Load();
            Assert.Equal(checkTime, loaded.LastCheckUtc);
            Assert.Equal("2.2.0", loaded.PostponedVersion);

            var next = new UpdateState
            {
                LastCheckUtc = checkTime.AddDays(1),
                PostponedVersion = "2.3.0",
            };
            Assert.True(store.Save(next));

            var reloaded = store.Load();
            Assert.Equal(checkTime.AddDays(1), reloaded.LastCheckUtc);
            Assert.Equal("2.3.0", reloaded.PostponedVersion);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void EngineState_SourceGen_RoundTripsFullSnapshot()
    {
        var original = new EngineState
        {
            Mode = ScheduleMode.SunsetToSunrise,
            IsSystemLight = true,
            IsAppsLight = false,
            NightLightActive = false,
            IsManualOverride = true,
            ManualLight = true,
            ManualUntil = new DateTime(2026, 12, 13, 18, 0, 0, DateTimeKind.Local),
            NextSwitchAt = new DateTime(2026, 12, 13, 18, 0, 0, DateTimeKind.Local),
            IsLightTarget = true,
            SunTimes = new SunTimes(390, 1050),
            LastEvaluation = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Local),
            LastError = null,
            LastAction = "已手动切换到浅色外观",
            ChangeWallpaper = true,
            ActiveWallpaper = @"C:\Wallpapers\浅色.png",
        };

        var json = JsonSerializer.Serialize(original, LightSwitchJsonContext.CompactIpc.EngineState);
        Assert.False(json.Contains('\n'), "Compact IPC JSON should be single-line.");
        Assert.True(json.Contains("已手动切换到浅色外观"), "Chinese status should stay unescaped.");

        var roundTripped = JsonSerializer.Deserialize(json, LightSwitchJsonContext.CompactIpc.EngineState);
        Assert.NotNull(roundTripped);
        Assert.Equal(ScheduleMode.SunsetToSunrise, roundTripped!.Mode);
        Assert.True(roundTripped.IsSystemLight);
        Assert.False(roundTripped.IsAppsLight);
        Assert.True(roundTripped.IsManualOverride);
        Assert.True(roundTripped.ManualLight);
        Assert.Equal(new SunTimes(390, 1050), roundTripped.SunTimes);
        Assert.Equal("已手动切换到浅色外观", roundTripped.LastAction);
        Assert.Equal(@"C:\Wallpapers\浅色.png", roundTripped.ActiveWallpaper);
    }

    [Fact]
    public void IpcEnvelope_SourceGen_RoundTripsRequestsResponsesAndEvents()
    {
        var req = IpcEnvelope.CreateRequest(IpcMethods.SaveSettings);
        req.Settings = new AppSettings
        {
            ScheduleMode = ScheduleMode.FixedHours,
            LightWallpaper = @"D:\壁纸\light.png",
        };
        req.Evaluate = true;

        var bytes = IpcProtocol.SerializeLineBytes(req);
        Assert.Equal((byte)'\n', bytes[^1]);
        var line = Encoding.UTF8.GetString(bytes, 0, bytes.Length - 1);
        Assert.False(line.Contains('\n'), "NDJSON frame must not contain embedded newlines.");

        var decodedReq = IpcProtocol.DeserializeLine(line);
        Assert.NotNull(decodedReq);
        Assert.Equal(IpcKinds.Request, decodedReq!.Kind);
        Assert.Equal(req.Id, decodedReq.Id);
        Assert.Equal(IpcMethods.SaveSettings, decodedReq.Method);
        Assert.True(decodedReq.Evaluate);
        Assert.Equal(ScheduleMode.FixedHours, decodedReq.Settings!.ScheduleMode);
        Assert.Equal(@"D:\壁纸\light.png", decodedReq.Settings.LightWallpaper);

        var evt = IpcEnvelope.CreateEvent(IpcEvents.DaemonExiting);
        var evtBytes = IpcProtocol.SerializeLineBytes(evt);
        var decodedEvt = IpcProtocol.DeserializeLine(Encoding.UTF8.GetString(evtBytes).TrimEnd('\n'));
        Assert.NotNull(decodedEvt);
        Assert.Equal(IpcKinds.Event, decodedEvt!.Kind);
        Assert.Equal(IpcEvents.DaemonExiting, decodedEvt.Method);
        Assert.Null(decodedEvt.Revision);

        var stateEvt = IpcEnvelope.CreateEvent(IpcEvents.StateUpdated);
        stateEvt.Revision = 42;
        var stateBytes = IpcProtocol.SerializeLineBytes(stateEvt);
        var decodedState = IpcProtocol.DeserializeLine(Encoding.UTF8.GetString(stateBytes).TrimEnd('\n'));
        Assert.NotNull(decodedState);
        Assert.Equal(42L, decodedState!.Revision);
    }

    [Fact]
    public void AppPaths_And_StartupService_ReferenceDaemonExecutable()
    {
        Assert.Equal("LightSwitch.exe", AppPaths.DaemonExecutableName);
        Assert.Equal("LightSwitch.Settings.exe", AppPaths.SettingsExecutableName);
        Assert.True(AppPaths.DaemonExecutablePath.EndsWith("LightSwitch.exe", StringComparison.OrdinalIgnoreCase));
        Assert.True(AppPaths.SettingsExecutablePath.EndsWith("LightSwitch.Settings.exe", StringComparison.OrdinalIgnoreCase));

        var startup = new StartupService();
        Assert.True(startup.ExpectedCommand.EndsWith($"LightSwitch.exe\" {StartupService.StartupArgument}", StringComparison.OrdinalIgnoreCase));
        Assert.False(startup.ExpectedCommand.Contains("LightSwitch.Settings.exe", StringComparison.OrdinalIgnoreCase));
    }
}
