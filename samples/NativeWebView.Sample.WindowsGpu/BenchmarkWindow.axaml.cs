using Avalonia.Controls;
using Avalonia.Interactivity;

namespace NativeWebView.Sample.WindowsGpu;

internal sealed partial class BenchmarkWindow : Window
{
    public BenchmarkWindow() => InitializeComponent();

    public Control WebViewport => Viewport;

    public void ReportStatus(string message) => Status.Text = message;

    private void OnOverlayClick(object? sender, RoutedEventArgs args) =>
        OverlayButton.Content = "Avalonia overlay received the click";
}
