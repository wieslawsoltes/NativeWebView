using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace NativeWebView.Sample.WindowsGpu;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var settings = new BenchmarkSettings(1920, 1080, 0);
        if (args.Length != 0 && !BenchmarkSettings.TryParse(args, out settings))
        {
            Console.Error.WriteLine("Usage: NativeWebView.Sample.WindowsGpu [pixel-width pixel-height seconds]");
            return 2;
        }

        return AppBuilder.Configure<BenchmarkApp>()
            .UsePlatformDetect()
            .AfterSetup(_ => ((BenchmarkApp)Application.Current!).Settings = settings)
            .StartWithClassicDesktopLifetime([]);
    }

    internal record struct BenchmarkSettings(int Width, int Height, int Seconds)
    {
        public static bool TryParse(string[] args, out BenchmarkSettings settings)
        {
            settings = default;
            if (args.Length != 3 ||
                !int.TryParse(args[0], CultureInfo.InvariantCulture, out var width) || width is < 1 or > 7680 ||
                !int.TryParse(args[1], CultureInfo.InvariantCulture, out var height) || height is < 1 or > 4320 ||
                !int.TryParse(args[2], CultureInfo.InvariantCulture, out var seconds) || seconds is < 0 or > 600)
                return false;

            settings = new BenchmarkSettings(width, height, seconds);
            return true;
        }
    }
}

internal sealed class BenchmarkApp : Application
{
    public Program.BenchmarkSettings Settings { get; set; }

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            throw new InvalidOperationException("The benchmark requires the desktop application lifetime.");
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var window = new BenchmarkWindow();
        desktop.MainWindow = window;

        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Opened += async (_, _) =>
        {
            var exitCode = 0;
            using var lifetime = new CancellationTokenSource();
            try
            {
                window.Closing += Cancel;
                await using var benchmark = new WebViewGpuBenchmark(window, window.WebViewport, Settings, message =>
                {
                    window.ReportStatus(message);
                    Console.WriteLine(message);
                });
                await benchmark.StartAsync(lifetime.Token);
                var completed = await Task.WhenAny(closing.Task, benchmark.Completion);
                if (completed == benchmark.Completion)
                    exitCode = await benchmark.Completion;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                exitCode = 1;
                Console.Error.WriteLine(ex);
                if (Settings.Seconds == 0 && !closing.Task.IsCompleted)
                {
                    window.ReportStatus(ex.Message);
                    await closing.Task;
                }
            }
            finally
            {
                window.Closing -= Cancel;
                desktop.Shutdown(exitCode);
            }

            void Cancel(object? sender, WindowClosingEventArgs args)
            {
                args.Cancel = true;
                closing.TrySetResult();
                lifetime.Cancel();
            }
        };

        base.OnFrameworkInitializationCompleted();
    }
}
