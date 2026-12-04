using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using SimdSkia.Avalonia;

namespace Remote.Host;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (OperatingSystem.IsLinux())
        {
            if (LinuxDesktopAccess.EnvironmentError() is { } error)
            { Console.Error.WriteLine(error); Environment.ExitCode = 2; return; }
            LinuxDesktop.Initialize();
        }
        else WindowsDesktop.ConfigureDpi();
        AppBuilder.Configure<HostApp>().UseSimdSkiaDesktop().StartWithClassicDesktopLifetime(args);
    }
}

public sealed class HostApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime app)
            app.MainWindow = new HostWindow(app.Args?.Contains("--start", StringComparer.Ordinal) == true);
        base.OnFrameworkInitializationCompleted();
    }
}
