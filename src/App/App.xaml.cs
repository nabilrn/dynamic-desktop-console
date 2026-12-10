using System.IO;
using System.Security.Principal;
using System.Windows;

namespace Ddc;

public partial class ConsoleApp : Application
{
    Mutex? instance;
    EventWaitHandle? activate;
    RegisteredWaitHandle? wait;
    public static string Root =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DynamicDesktopConsole"
        );

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Contains("--webview-probe"))
        {
            base.OnStartup(e);
            MainWindow = new ProbeWindow(e.Args.Contains("--shared-profile"));
            MainWindow.Show();
            return;
        }
        string key = @"Local\DynamicDesktopConsole-" + WindowsIdentity.GetCurrent().User!.Value;
        activate = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-activate");
        instance = new Mutex(true, key, out bool first);
        if (!first)
        {
            activate.Set();
            Shutdown();
            return;
        }
        base.OnStartup(e);
        var controller = new Controller();
        MainWindow = controller;
        wait = ThreadPool.RegisterWaitForSingleObject(
            activate,
            (_, _) =>
                Dispatcher.BeginInvoke(() =>
                {
                    if (controller.WindowState == WindowState.Minimized)
                        controller.WindowState = WindowState.Normal;
                    controller.Activate();
                }),
            null,
            -1,
            false
        );
        controller.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        wait?.Unregister(null);
        activate?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}
