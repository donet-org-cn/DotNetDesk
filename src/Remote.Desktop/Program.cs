using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using SimdSkia.Avalonia;

namespace Remote.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => AppBuilder.Configure<DeskApp>()
        .UseSimdSkiaDesktop().StartWithClassicDesktopLifetime(args);
}
public sealed class DeskApp : Application
{
    public override void Initialize() { Styles.Add(new FluentTheme()); RequestedThemeVariant = ThemeVariant.Dark; }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.MainWindow = new SessionWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
