using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.Win32;

namespace LightSwitch.Core;

/// <summary>
/// Applies one global wallpaper to every monitor through the documented
/// IDesktopWallpaper shell COM API, with a SystemParametersInfo fallback.
/// Uses source-generated COM interop so it works under Native AOT.
/// </summary>
public sealed partial class WallpaperService : IWallpaperService
{
    private static readonly Guid DesktopWallpaperClsid = new("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD");
    private static readonly Guid DesktopWallpaperIid = new("B92B56A9-8B55-4E14-9A89-0199BBB6F93B");

    private const uint SpiSetDesktopWallpaper = 0x0014;
    private const uint SpiGetDesktopWallpaper = 0x0073;
    private const uint SpifUpdateIniFile = 0x01;
    private const uint SpifSendWinIniChange = 0x02;
    private const string DesktopKeyPath = @"Control Panel\Desktop";

    private const uint CoinitApartmentThreaded = 0x2;
    private const uint CoinitDisableOle1Dde = 0x4;
    private const int SOk = 0;
    private const int SFalse = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const uint ClsctxAll = 0x17;

    public WallpaperSnapshot GetSnapshot()
    {
        try
        {
            using var session = DesktopWallpaperSession.Create();
            var api = session.Api;
            var monitorIds = EnumerateMonitors(api);
            var ids = new List<string>(monitorIds.Count);
            var wallpapers = new List<string>(monitorIds.Count);

            foreach (var id in monitorIds)
            {
                ids.Add(id);
                try
                {
                    wallpapers.Add(api.GetWallpaper(id) ?? string.Empty);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Unable to read wallpaper for monitor '{id}': {ex.Message}");
                    wallpapers.Add(string.Empty);
                }
            }

            WallpaperPosition? position = null;
            try
            {
                position = api.GetPosition();
            }
            catch (Exception ex)
            {
                Log.Warn($"Unable to read wallpaper position: {ex.Message}");
            }

            return new WallpaperSnapshot(ids, wallpapers, position, GetGlobalWallpaper());
        }
        catch (Exception ex)
        {
            Log.Warn($"IDesktopWallpaper unavailable, falling back to SPI: {ex.Message}");
            return new WallpaperSnapshot(Array.Empty<string>(), Array.Empty<string>(), null, GetGlobalWallpaper());
        }
    }

    public WallpaperApplyResult Apply(string path, WallpaperPosition position)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new WallpaperApplyResult(false, 0, false, "壁纸文件不存在。");
        }

        var fullPath = NormalizePath(path);
        if (!File.Exists(fullPath))
        {
            return new WallpaperApplyResult(false, 0, false, "壁纸文件不存在。");
        }

        try
        {
            using var session = DesktopWallpaperSession.Create();
            var api = session.Api;
            var monitorIds = EnumerateMonitors(api);

            try
            {
                api.SetPosition(position);
            }
            catch (Exception ex)
            {
                Log.Warn($"Unable to set wallpaper position ({position}): {ex.Message}");
            }

            var updated = 0;
            Exception? lastMonitorError = null;
            foreach (var id in monitorIds)
            {
                try
                {
                    api.SetWallpaper(id, fullPath);
                    updated++;
                }
                catch (Exception ex)
                {
                    lastMonitorError = ex;
                    Log.Warn($"IDesktopWallpaper.SetWallpaper failed for monitor '{id}': {ex.Message}");
                }
            }

            if (updated == 0)
            {
                // NULL monitorId instructs Windows to apply the image to every monitor.
                api.SetWallpaper(null, fullPath);
                updated = Math.Max(1, monitorIds.Count);
            }
            else if (lastMonitorError is not null)
            {
                Log.Info($"Wallpaper applied to {updated}/{monitorIds.Count} monitors via IDesktopWallpaper.");
            }

            return new WallpaperApplyResult(true, updated, false, null);
        }
        catch (Exception ex)
        {
            Log.Warn($"IDesktopWallpaper failed ({ex.Message}); trying SystemParametersInfo");
            var fallback = ApplyViaSystemParameters(fullPath, position);
            return fallback with { Error = fallback.Success ? null : $"{ex.Message} {fallback.Error}".Trim() };
        }
    }

    public bool Matches(WallpaperSnapshot snapshot, string path, WallpaperPosition position)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        var target = NormalizePath(path);
        if (snapshot.HasPerMonitorApi)
        {
            if (snapshot.Position is { } currentPosition && currentPosition != position)
            {
                return false;
            }

            if (snapshot.MonitorWallpapers.Count == 0)
            {
                return false;
            }

            foreach (var wallpaper in snapshot.MonitorWallpapers)
            {
                if (!PathEquals(wallpaper, target))
                {
                    return false;
                }
            }

            return true;
        }

        // SPI_GETDESKWALLPAPER usually reports ...\TranscodedWallpaper, which does not
        // identify the source image. Treat it as unknown and re-apply; this is cheap.
        return false;
    }

    private static WallpaperApplyResult ApplyViaSystemParameters(string path, WallpaperPosition position)
    {
        try
        {
            var (style, tile) = StyleFor(position);
            using (var key = Registry.CurrentUser.CreateSubKey(DesktopKeyPath, writable: true))
            {
                key?.SetValue("WallpaperStyle", style, RegistryValueKind.String);
                key?.SetValue("TileWallpaper", tile, RegistryValueKind.String);
            }

            if (!SystemParametersInfoSet(SpiSetDesktopWallpaper, 0, path,
                    SpifUpdateIniFile | SpifSendWinIniChange))
            {
                var error = Marshal.GetLastWin32Error();
                return new WallpaperApplyResult(false, 0, true, $"SystemParametersInfo 失败（错误 {error}）。");
            }

            return new WallpaperApplyResult(true, 1, true, null);
        }
        catch (Exception ex)
        {
            Log.Error("Wallpaper fallback failed", ex);
            return new WallpaperApplyResult(false, 0, true, ex.Message);
        }
    }

    private static (string Style, string Tile) StyleFor(WallpaperPosition position) => position switch
    {
        WallpaperPosition.Center => ("0", "0"),
        WallpaperPosition.Tile => ("0", "1"),
        WallpaperPosition.Stretch => ("2", "0"),
        WallpaperPosition.Fit => ("6", "0"),
        WallpaperPosition.Span => ("22", "0"),
        _ => ("10", "0"),
    };

    private static unsafe string? GetGlobalWallpaper()
    {
        const int bufferLength = 32768;
        var buffer = ArrayPool<char>.Shared.Rent(bufferLength);
        try
        {
            Array.Clear(buffer, 0, bufferLength);
            fixed (char* ptr = buffer)
            {
                if (SystemParametersInfoGet(SpiGetDesktopWallpaper, bufferLength, ptr, 0))
                {
                    var len = buffer.AsSpan(0, bufferLength).IndexOf('\0');
                    if (len < 0)
                    {
                        len = bufferLength;
                    }

                    if (len > 0)
                    {
                        return new string(buffer, 0, len);
                    }
                }
            }
        }
        catch
        {
            // Ignore.
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }

        return null;
    }

    private static List<string> EnumerateMonitors(IDesktopWallpaper api)
    {
        var count = api.GetMonitorDevicePathCount();
        var capacity = (int)Math.Min(count, 16);
        var active = new List<string>(capacity);
        var all = new List<string>(capacity);

        for (uint i = 0; i < count; i++)
        {
            string? id;
            try
            {
                id = api.GetMonitorDevicePathAt(i);
            }
            catch (Exception ex)
            {
                Log.Warn($"GetMonitorDevicePathAt({i}) failed: {ex.Message}");
                continue;
            }

            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            all.Add(id);

            // Disconnected/ghost monitors still appear in GetMonitorDevicePathCount(),
            // but GetMonitorRect returns S_FALSE / error or an empty rect for them.
            if (IsActiveMonitor(api, id))
            {
                active.Add(id);
            }
        }

        return active.Count > 0 ? active : all;
    }

    private static bool IsActiveMonitor(IDesktopWallpaper api, string monitorId)
    {
        try
        {
            var hr = api.GetMonitorRect(monitorId, out var rect);
            return hr == SOk && rect.Right > rect.Left && rect.Bottom > rect.Top;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizePath(string path)
    {
        var trimmed = path.Trim().Trim('"');
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    private static bool PathEquals(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left))
        {
            return false;
        }

        return string.Equals(NormalizePath(left), right, StringComparison.OrdinalIgnoreCase);
    }

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfoSet(uint uiAction, uint uiParam, string pvParam, uint fWinIni);

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SystemParametersInfoGet(uint uiAction, uint uiParam, char* pvParam, uint fWinIni);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out IntPtr ppv);

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal partial interface IDesktopWallpaper
    {
        void SetWallpaper(string? monitorId, string wallpaper);

        string GetWallpaper(string? monitorId);

        string GetMonitorDevicePathAt(uint monitorIndex);

        uint GetMonitorDevicePathCount();

        [PreserveSig]
        int GetMonitorRect(string monitorId, out NativeRect displayRect);

        void SetBackgroundColor(uint color);

        uint GetBackgroundColor();

        void SetPosition(WallpaperPosition position);

        WallpaperPosition GetPosition();
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private sealed class DesktopWallpaperSession : IDisposable
    {
        private static readonly StrategyBasedComWrappers ComWrappers = new();
        private ComObject? _com;
        private readonly bool _shouldUninitialize;

        private DesktopWallpaperSession(ComObject com, IDesktopWallpaper api, bool shouldUninitialize)
        {
            _com = com;
            Api = api;
            _shouldUninitialize = shouldUninitialize;
        }

        public IDesktopWallpaper Api { get; }

        public static DesktopWallpaperSession Create()
        {
            var hrInit = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded | CoinitDisableOle1Dde);
            var shouldUninitialize = hrInit is SOk or SFalse;
            if (hrInit < 0 && hrInit != RpcEChangedMode)
            {
                Marshal.ThrowExceptionForHR(hrInit);
            }

            var punk = IntPtr.Zero;
            try
            {
                var hrCreate = CoCreateInstance(
                    in DesktopWallpaperClsid,
                    IntPtr.Zero,
                    ClsctxAll,
                    in DesktopWallpaperIid,
                    out punk);
                Marshal.ThrowExceptionForHR(hrCreate);

                var obj = ComWrappers.GetOrCreateObjectForComInstance(punk, CreateObjectFlags.UniqueInstance);
                Marshal.Release(punk);
                punk = IntPtr.Zero;

                if (obj is not ComObject com || obj is not IDesktopWallpaper api)
                {
                    if (obj is ComObject orphan)
                    {
                        orphan.FinalRelease();
                    }

                    throw new InvalidCastException("无法创建 IDesktopWallpaper COM 对象。");
                }

                return new DesktopWallpaperSession(com, api, shouldUninitialize);
            }
            catch
            {
                if (punk != IntPtr.Zero)
                {
                    Marshal.Release(punk);
                }

                if (shouldUninitialize)
                {
                    CoUninitialize();
                }

                throw;
            }
        }

        public void Dispose()
        {
            var com = _com;
            _com = null;
            if (com is not null)
            {
                try
                {
                    com.FinalRelease();
                }
                catch
                {
                    // Nothing useful to do.
                }
            }

            if (_shouldUninitialize)
            {
                CoUninitialize();
            }
        }
    }
}
