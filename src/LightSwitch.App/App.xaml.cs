using LightSwitch.Core;
using Microsoft.UI.Xaml;

namespace LightSwitch.App;

public partial class App : Application
{
    private MainWindow? _window;

    public SettingsHostClient Host { get; private set; } = null!;

    public App()
    {
        InitializeComponent();

        Log.Initialize(AppPaths.LogPath, "Settings");

        UnhandledException += (_, e) =>
        {
            if (e.Exception is { } exception)
            {
                Log.Error("Unhandled UI exception", exception);
            }
            else
            {
                Log.Error($"Unhandled UI exception: {e.Message}");
            }

            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var exception = e.ExceptionObject as Exception;
            Log.Error($"Unhandled exception (terminating={e.IsTerminating})", exception);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Host = new SettingsHostClient();
        var connected = await Host.ConnectAndLoadAsync();
        if (!connected)
        {
            NativeMethods.MessageBoxW(
                IntPtr.Zero,
                Host.StartupError ?? "无法连接到 LightSwitch 后台服务。",
                "LightSwitch",
                0x10);
            Host.Dispose();
            Exit();
            return;
        }

        _window = new MainWindow(Host);
        _window.ShowAndActivate();
    }
}
