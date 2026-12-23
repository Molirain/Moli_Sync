using System;
using Avalonia;
using MoliSync.Client.Services;

namespace MoliSync.Client;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        WindowsUpdater.ScheduleStartupCleanup(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
