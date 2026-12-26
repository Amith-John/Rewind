using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Rewind.App.Demo;
using Rewind.App.Shell;
using Rewind.App.ViewModels;
using Rewind.Core.Service;

namespace Rewind.App;

public partial class App : Application
{
    /// <summary>The one place the engine is made. The real service is plugged in here.</summary>
    internal static Func<RewindService, IRewindService> CreateService = real =>
        new RewindOptions().IsElevated ? real : new WindowService(real, WindowService.StartHelper);

    private SingleInstance? _instance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is [WindowService.HelperArgument, var pipe])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            // Without the window at the other end there is nobody to tell.
            try { await WindowService.HelpAsync(pipe); }
            catch (Exception problem) when (problem is System.IO.IOException or TimeoutException or UnauthorizedAccessException) { }
            Shutdown();
            return;
        }
        // "--scheduled" is what the first version told Windows to run.
        if (e.Args.Contains("--background") || e.Args.Contains("--scheduled"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await Background.RunAsync();
            Shutdown();
            return;
        }
        // Opened from the icon near the clock, this would otherwise be as slow as the scheduled app.
        Rewind.Core.Service.DrivePriority.UseNormal();
        var options = LaunchOptions.Parse(e.Args);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Tell((args.ExceptionObject as Exception)?.Message);
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));
#pragma warning disable WPF0001 // Forcing light or dark is only for checking how the pages look.
        if (options.Theme == "light") ThemeMode = ThemeMode.Light;
        if (options.Theme == "dark") ThemeMode = ThemeMode.Dark;
#pragma warning restore WPF0001

        if (options.Screenshot is null)
        {
            try { _instance = SingleInstance.Claim(options.Demo ? "Rewind.Demo" : "Rewind"); }
            catch (UnauthorizedAccessException)
            {
                MessageBox.Show("An older Rewind window is still open. Close it, then open Rewind again.", "Rewind", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            if (_instance is null)
            {
                if (options.File is not null)
                    MessageBox.Show("Rewind is already open. Close it first, then open the file again.", "Rewind", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
        }

        try { await OpenAsync(options); }
        catch (Exception problem)
        {
            if (options.Screenshot is null) Tell(problem.Message);
            Shutdown(1);
        }
    }

    private async Task OpenAsync(LaunchOptions options)
    {
        if (!options.Demo && SignedInUser.IsSomeoneElse())
        {
            MessageBox.Show("Sign in as the person whose files you want to back up.", "Rewind");
            Shutdown();
            return;
        }

        var real = options.Demo ? null : new RewindService(new RewindOptions());
        // Only an administrator can get at the key of encrypted backups, so there the whole window needs the rights.
        if (real is not null && options.File is null && !Environment.GetCommandLineArgs().Contains(Again) && await Task.Run(real.IsKeyOutOfReach) && OpenAgainAsAdministrator())
        {
            Shutdown();
            return;
        }
        IRewindService service = options.Demo
            ? new DemoService(options.Screenshot is null ? 120 : options.Busy ? 100 : 5, options.Page is not (null or "welcome"), options.Interrupted,
                options.Page == "disconnected")
            : CreateService(real!);
        var host = new Host(service, new Dialogs(), TimeProvider.System,
            real is not null ? new ServiceFolderMemory(real) : new ForgetfulFolderMemory(), CultureInfo.CurrentCulture);
        if (options.Page is { } small && SmallWindows.Make(small) is { } alone)
        {
            MainWindow = alone;
            if (options.Screenshot is not null) (alone.ShowActivated, alone.WindowStartupLocation, alone.Left, alone.Top) = (false, WindowStartupLocation.Manual, -20000, -20000);
            alone.Show();
            if (options.Screenshot is null) return;
            alone.Left = alone.Top = -20000;
            await SaveScreenshotAsync(alone, options.Screenshot, options.Scale);
            Shutdown();
            return;
        }
        if (!options.Demo) await Task.Run(FileType.Register);
        var main = new MainViewModel(host);
        var window = new MainWindow(main);
        MainWindow = window;

        if (options.Screenshot is not null)
        {
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -20000;
        }
        if (options.Size is { } size) (window.Width, window.Height) = (size.Width, size.Height);
        window.Show();
        _instance?.Watch(window, Dispatcher);

        if (options.File is not null) await main.OpenFileAsync(options.File);
        else await main.StartAsync();
        if (options.Page is not null) await DemoPages.OpenAsync(main, options.Page, options.Busy);
        if (options.Screenshot is not null)
        {
            await SaveScreenshotAsync(window, options.Screenshot, options.Scale);
            Shutdown();
        }
    }

    private const string Again = "--again";

    /// <summary>False when the person said No. Then this window goes on without the key and says so.</summary>
    private bool OpenAgainAsAdministrator()
    {
        // Or the new window would find this one and step back.
        _instance?.Dispose();
        _instance = null;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, Again) { UseShellExecute = true, Verb = "runas" })?.Dispose();
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            _instance = SingleInstance.Claim("Rewind");
            return false;
        }
    }

    private static async Task SaveScreenshotAsync(Window window, string file, double scale)
    {
        await Task.Delay(700); // Let entrance animations finish.
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var root = (FrameworkElement)window.Content;
        var picture = new RenderTargetBitmap((int)Math.Round(root.ActualWidth * scale), (int)Math.Round(root.ActualHeight * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        picture.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(picture));
        using var stream = File.Create(file);
        png.Save(stream);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Tell(e.Exception.Message);
    }

    private static void Tell(string? detail) =>
        MessageBox.Show($"Something went wrong. You can carry on using Rewind, or close it and open it again.\n\n{detail}", "Rewind",
            MessageBoxButton.OK, MessageBoxImage.Warning);

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        base.OnExit(e);
    }
}
