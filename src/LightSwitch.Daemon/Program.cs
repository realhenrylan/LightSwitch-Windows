using LightSwitch.Core;

namespace LightSwitch.Daemon;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var command = CommandLine.Parse(args);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var exception = e.ExceptionObject as Exception;
            Log.Error($"Unhandled daemon exception (terminating={e.IsTerminating})", exception);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("Unobserved daemon task exception", e.Exception);
            e.SetObserved();
        };

        try
        {
            if (command.IsOneShot)
            {
                if (!CliRunner.TryForward(command))
                {
                    CliRunner.Execute(command);
                }

                return;
            }

            using var mutex = new Mutex(true, @"Local\LightSwitch.SingleInstance", out var createdNew);
            if (!createdNew)
            {
                if (!command.Hidden)
                {
                    CliRunner.SignalShow();
                }

                return;
            }

            using var host = new DaemonHost(args);
            host.Run();
            GC.KeepAlive(mutex);
        }
        catch (Exception ex)
        {
            try
            {
                Log.Initialize(AppPaths.LogPath, "Daemon");
                Log.Error("Fatal daemon startup error", ex);
            }
            catch
            {
                // Nothing else we can do.
            }

            NativeMethods.MessageBoxW(IntPtr.Zero, $"LightSwitch 启动失败：\n{ex.Message}", "LightSwitch", 0x10);
        }
    }
}
