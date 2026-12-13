using System.Threading;
using LightSwitch.Core;
using LightSwitch.Core.Ipc;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LightSwitch.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            using var mutex = new Mutex(true, IpcProtocol.SettingsSingleInstanceMutexName, out var createdNew);
            if (!createdNew)
            {
                SignalExistingWindow();
                return;
            }

            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(_ =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });

            GC.KeepAlive(mutex);
        }
        catch (Exception ex)
        {
            try
            {
                Log.Initialize(AppPaths.LogPath, "Settings");
                Log.Error("Fatal settings startup error", ex);
            }
            catch
            {
                // Nothing else we can do.
            }

            NativeMethods.MessageBoxW(IntPtr.Zero, $"LightSwitch 设置窗口启动失败：\n{ex.Message}", "LightSwitch", 0x10);
        }
    }

    private static void SignalExistingWindow()
    {
        try
        {
            NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            if (EventWaitHandle.TryOpenExisting(IpcProtocol.SettingsActivateEventName, out var activateEvent))
            {
                using (activateEvent)
                {
                    activateEvent.Set();
                }
            }
        }
        catch
        {
            // Best effort activation only.
        }
    }
}
