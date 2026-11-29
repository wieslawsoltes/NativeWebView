using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NativeWebView.Core;

namespace NativeWebView.Sample.Desktop;

public partial class ReplaceDownloadDialog : Window
{
    public ReplaceDownloadDialog()
    {
        InitializeComponent();
    }

    internal static async Task ConfirmIfOccupiedAsync(Window owner, INativeWebViewDownloadManager downloads,
        NativeWebViewDownloadStartingEventArgs download, string destination)
    {
        if (download.Cancel || !await Task.Run(() => File.Exists(destination)) ||
            download.Item.Snapshot.State != NativeWebViewDownloadState.WaitingForDestination)
            return;

        // DownloadStarting supplies the path for both ordinary downloads and native Save As.
        // It does not tell us if the picker authorized an overwrite.
        var dialog = new ReplaceDownloadDialog();
        dialog.DestinationPathText.Text = destination;

        void OnDownloadCompleted(object? sender, NativeWebViewDownloadItemEventArgs args)
        {
            if (!ReferenceEquals(args.Item, download.Item))
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (dialog.IsVisible)
                    dialog.Close(false);
            });
        }

        downloads.DownloadCompleted += OnDownloadCompleted;
        try
        {
            if (download.Cancel || download.Item.Snapshot.State != NativeWebViewDownloadState.WaitingForDestination)
                return;

            var replace = await dialog.ShowDialog<bool>(owner);
            if (download.Item.Snapshot.State == NativeWebViewDownloadState.WaitingForDestination)
            {
                download.Cancel |= !replace;
                if (!download.Cancel)
                    download.AllowOverwrite = true;
            }
        }
        finally
        {
            downloads.DownloadCompleted -= OnDownloadCompleted;
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs args) => Close(false);

    private void OnReplace(object? sender, RoutedEventArgs args) => Close(true);
}
