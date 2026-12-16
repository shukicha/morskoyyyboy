using Avalonia;
using System;

namespace SeaBattle.Client;

// Точка входа кроссплатформенного клиента (Linux / Windows / macOS) на Avalonia.
internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
