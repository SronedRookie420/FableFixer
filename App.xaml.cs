using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FableFixer;

/// <summary>
/// WPF Application entry point with global exception safety and single-file icon helpers.
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        MessageBox.Show(
            $"An unexpected error occurred in {AppMetadata.AppName}:\n\n{e.Exception.Message}\n\n" +
            "You can copy or export the log console for troubleshooting.",
            $"{AppMetadata.AppName} — Unexpected Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            MessageBox.Show(
                $"A critical application error occurred:\n\n{ex.Message}",
                $"{AppMetadata.AppName} — Critical Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
    }
}

/// <summary>
/// Loads FableFixer.ico consistently across MainWindow and all dialog windows
/// in both normal builds and PublishSingleFile=true builds, plus creator-link helper.
/// </summary>
public static class AppUiHelper
{
    private static ImageSource? _cachedIcon;

    public static ImageSource? GetAppIcon()
    {
        if (_cachedIcon != null)
            return _cachedIcon;

        try
        {
            Uri packUri = new("pack://application:,,,/FableFixer.ico", UriKind.Absolute);
            BitmapFrame frame = BitmapFrame.Create(packUri);
            if (frame.CanFreeze)
                frame.Freeze();

            _cachedIcon = frame;
            return _cachedIcon;
        }
        catch
        {
            return null;
        }
    }

    public static void ApplyWindowIcon(Window window)
    {
        ImageSource? icon = GetAppIcon();
        if (icon != null)
        {
            window.Icon = icon;
        }
    }

    /// <summary>
    /// Opens TTT's Donate or More Apps URL if configured in AppMetadata.cs,
    /// or displays a friendly placeholder notice until the URL is populated.
    /// </summary>
    public static void OpenCreatorLink(Window owner, string url, string buttonLabel, LogService? log = null)
    {
        if (AppMetadata.IsConfiguredUrl(url))
        {
            ShellHelper.OpenUrl(url, log);
            return;
        }

        MessageBox.Show(
            owner,
            $"The '{buttonLabel}' link slot is ready and reserved for {AppMetadata.Author}!\n\n" +
            $"To activate this button, open AppModels.cs and set AppMetadata.{(buttonLabel.Contains("Donate", StringComparison.OrdinalIgnoreCase) ? "DonateUrl" : "MoreAppsUrl")} to your URL before publishing.",
            $"{AppMetadata.AppName} — {buttonLabel}",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }
}