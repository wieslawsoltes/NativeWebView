using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using NativeWebView.Core;

namespace NativeWebView.Platform.Windows;

public sealed partial class WindowsNativeWebViewBackend
{
    private const string NoProgrammaticDownloadMessage = "The WebView2 navigation completed without starting a download.";

    private async Task<INativeWebViewDownloadItem> StartDownloadAsyncCore(
        Uri uri, NativeWebViewDownloadRequestOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Programmatic downloads are only supported by this backend on Windows.");
        uri = NormalizeRuntimeNavigationUri(uri);
        if (uri.Scheme == "javascript")
            throw new ArgumentException("JavaScript URLs cannot be used to start a download.", nameof(uri));

        await EnsureRuntimeInitializedAsync(cancellationToken).ConfigureAwait(true);
        var visibleCore = _coreWebView ?? throw new InvalidOperationException(ClosedDownloadMessage);
        var environment = _environment ?? throw new InvalidOperationException(ClosedDownloadMessage);
        var controllerToken = _controllerLifetime?.Token ?? throw new InvalidOperationException(ClosedDownloadMessage);
        using var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, controllerToken);
        var startToken = startCancellation.Token;
        try
        {
            await _programmaticDownloadGate.WaitAsync(startToken).ConfigureAwait(true);
            try
            {
                startToken.ThrowIfCancellationRequested();
                if (uri.Fragment.Length != 0 &&
                    Uri.TryCreate(visibleCore.Source, UriKind.Absolute, out var source) &&
                    Uri.Compare(uri, source, UriComponents.AbsoluteUri & ~UriComponents.Fragment,
                        UriFormat.UriEscaped, StringComparison.Ordinal) == 0)
                {
                    // Fragment navigation belongs to the current document and cannot start a download.
                    if (!string.Equals(uri.Fragment, source.Fragment, StringComparison.Ordinal))
                        visibleCore.Navigate(uri.AbsoluteUri);
                    throw new InvalidOperationException(NoProgrammaticDownloadMessage);
                }

                var host = _downloadTracker.ProgrammaticHost ??
                    await CreateProgrammaticDownloadHostAsync(environment, visibleCore, startToken).ConfigureAwait(true);
                var pending = new PendingProgrammaticDownload(uri, options, cancellationToken);
                using var registration = startToken.UnsafeRegister(static (state, token) =>
                    ((PendingProgrammaticDownload)state!).TrySetCanceled(token), pending);
                host.Pending = pending;
                var settled = false;
                try
                {
                    startToken.ThrowIfCancellationRequested();
                    host.Core.Settings.UserAgent = NormalizeRuntimeUserAgent(_userAgentString);
                    NavigateCore(host.Core, environment, uri);
                    var item = await pending.Task.ConfigureAwait(true);
                    settled = true;
                    return item;
                }
                finally
                {
                    if (settled)
                    {
                        host.Pending = null;
                        ReleaseIdleProgrammaticDownloadHost(host);
                    }
                    else
                    {
                        // A late attachment stays on this controller. Retire it before the next start.
                        ReleaseProgrammaticDownloadHost(host, keepDownloads: true);
                    }
                }
            }
            finally
            {
                _programmaticDownloadGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException ex) when (controllerToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(ClosedDownloadMessage, ex);
        }
    }

    private async Task<ProgrammaticDownloadHost> CreateProgrammaticDownloadHostAsync(
        CoreWebView2Environment environment, CoreWebView2 visibleCore, CancellationToken cancellationToken)
    {
        var window = CreateParkingWindow(1, 1);
        if (window == 0)
            throw new InvalidOperationException("Could not create the WebView2 download host window.");

        CoreWebView2Controller? controller = null;
        try
        {
            // Use the same environment and profile. DownloadStarting identifies its controller,
            // which keeps page downloads and programmatic requests independent even for the same URL.
            var options = _preparedControllerOptions;
            if (RequiresRuntimeControllerOptions(options))
            {
                var profile = visibleCore.Profile;
                options = options!.Clone();
                options.ProfileName = profile.ProfileName;
                options.IsInPrivateModeEnabled = profile.IsInPrivateModeEnabled;
            }
            controller = await CreateRuntimeControllerAsync(environment, window, options,
                useComposition: false, cancellationToken, allowOptionsFallback: false).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            controller.IsVisible = false;
            var core = controller.CoreWebView2;
            // Inline responses are reported as failed starts. They cannot start script-driven downloads.
            core.Settings.IsScriptEnabled = false;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.NavigationStarting += OnProgrammaticNavigationStarting;
            core.ContentLoading += OnProgrammaticContentLoading;
            core.NavigationCompleted += OnProgrammaticNavigationCompleted;
            core.SourceChanged += OnProgrammaticSourceChanged;
            core.ProcessFailed += OnProgrammaticProcessFailed;
            core.DownloadStarting += OnDownloadStarting;
            var host = new ProgrammaticDownloadHost(this, core, controller, window, core.BrowserProcessId);
            _downloadTracker.ProgrammaticHost = host;
            return host;
        }
        catch
        {
            try
            {
                controller?.Close();
            }
            catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
            {
                // The browser may have exited during creation.
            }
            finally
            {
                Win32.DestroyWindow(window);
            }
            throw;
        }
    }

    private void ReleaseIdleProgrammaticDownloadHost(ProgrammaticDownloadHost host)
    {
        if (host.Pending is null && !_downloadTracker.HasDownloads(host.Core))
            ReleaseProgrammaticDownloadHost(host, keepDownloads: true);
    }

    private void ReleaseProgrammaticDownloadHost(ProgrammaticDownloadHost host, bool keepDownloads)
    {
        if (!ReferenceEquals(host, _downloadTracker.ProgrammaticHost))
            return;

        _downloadTracker.ProgrammaticHost = null;
        var pending = host.Pending;
        host.Pending = null;
        keepDownloads = keepDownloads && !host.BrowserExited;
        var core = host.Core;
        try
        {
            core.DownloadStarting -= OnDownloadStarting;
            core.NavigationStarting -= OnProgrammaticNavigationStarting;
            core.ContentLoading -= OnProgrammaticContentLoading;
            core.NavigationCompleted -= OnProgrammaticNavigationCompleted;
            core.SourceChanged -= OnProgrammaticSourceChanged;
            core.ProcessFailed -= OnProgrammaticProcessFailed;
            core.WebResourceRequested -= OnWebResourceRequested;
            core.RemoveWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            if (keepDownloads && pending is { AttachmentClaimed: false })
            {
                try
                {
                    // Accepted transfers can keep this controller alive after cancellation or a
                    // mode switch. Stop its unfinished navigation before parking the controller.
                    core.Stop();
                }
                catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
                {
                    // Retiring the controller still rejects its late attachment.
                }
            }
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException || IsClosedRuntimeException(ex))
        {
            Trace.TraceWarning("Could not detach events from the WebView2 download host: {0}", ex.Message);
            if (keepDownloads)
                _downloadTracker.CancelControllerDownloads(core);
            keepDownloads = false;
        }
        finally
        {
            _downloadTracker.ReleaseProgrammaticController(core, host.Controller, host.Window, keepDownloads);
        }
    }

    private PendingProgrammaticDownload? GetProgrammaticDownload(object? sender) =>
        _downloadTracker.ProgrammaticHost is { } host && ReferenceEquals(host.Core, sender) ? host.Pending : null;

    private void OnProgrammaticNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        var uri = TryCreateUri(e.Uri);
        if (GetProgrammaticDownload(sender) is not { } pending || pending.Task.IsCompleted ||
            !pending.TrackNavigation(e.NavigationId, uri, e.IsRedirected))
        {
            e.Cancel = true;
            return;
        }

        try
        {
            var forwarded = new NativeWebViewNavigationStartedEventArgs(uri, e.IsRedirected)
            {
                AffectsDisplayedDocument = false,
            };
            NavigationStarted?.Invoke(this, forwarded);
            if (forwarded.Cancel)
            {
                e.Cancel = true;
                pending.TryCompleteWithoutDownload();
            }
        }
        catch (Exception ex)
        {
            e.Cancel = true;
            pending.TrySetException(ex);
        }
    }

    private void OnProgrammaticContentLoading(object? sender, CoreWebView2ContentLoadingEventArgs e)
    {
        if (e.IsErrorPage || GetProgrammaticDownload(sender) is not { AttachmentClaimed: false } pending ||
            pending.NavigationId != e.NavigationId || !pending.TryCompleteWithoutDownload())
            return;

        // The top-level navigation committed to an inline document. Report why the download
        // host is ending that load before WebView2 reports its final HTTP and navigation status.
        pending.ReportedInlineCommit = true;
        ReportProgrammaticNavigationCompleted(pending, isSuccess: false, error: "download-no-attachment");
    }

    private void OnProgrammaticNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (GetProgrammaticDownload(sender) is not { ReportedInlineCommit: false } pending || pending.NavigationId != e.NavigationId)
            return;

        if (!pending.AttachmentClaimed)
        {
            if (!e.IsSuccess && e.WebErrorStatus is CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.OperationCanceled)
            {
                // WebView2 can report an attachment navigation as aborted just before DownloadStarting.
                _ = FailUnclaimedDownloadAsync(pending);
            }
            else
            {
                pending.TryCompleteWithoutDownload();
            }
        }

        var statusCode = e.IsSuccess ? TryConvertHttpStatusCode(e.HttpStatusCode) : null;
        var error = e.IsSuccess ? null : e.WebErrorStatus.ToString();
        ReportProgrammaticNavigationCompleted(pending, e.IsSuccess, statusCode, error);
    }

    private void ReportProgrammaticNavigationCompleted(PendingProgrammaticDownload pending, bool isSuccess,
        int? statusCode = null, string? error = null) =>
        NavigationCompleted?.Invoke(this, new NativeWebViewNavigationCompletedEventArgs(pending.NavigationUri, isSuccess, statusCode, error)
        {
            AffectsDisplayedDocument = false,
        });

    private void OnProgrammaticSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        if (!e.IsNewDocument && GetProgrammaticDownload(sender) is { NavigationId: null, AttachmentClaimed: false } pending)
            pending.TryCompleteWithoutDownload();
    }

    private void OnProgrammaticProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (_downloadTracker.ProgrammaticHost is not { } host || !ReferenceEquals(host.Core, sender) ||
            !IsTerminalProcessFailure((int)e.ProcessFailedKind))
            return;

        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            host.BrowserExited = true;
        host.Pending?.TrySetException(new InvalidOperationException(ClosedDownloadMessage));
    }

    private static async Task FailUnclaimedDownloadAsync(PendingProgrammaticDownload pending)
    {
        await Task.Delay(DownloadStartingGracePeriod).ConfigureAwait(true);
        if (!pending.AttachmentClaimed)
            pending.TryCompleteWithoutDownload();
    }

    private sealed class ProgrammaticDownloadHost(
        WindowsNativeWebViewBackend owner, CoreWebView2 core, CoreWebView2Controller controller, nint window, uint browserProcessId)
    {
        public CoreWebView2 Core { get; } = core;
        public CoreWebView2Controller Controller { get; } = controller;
        public nint Window { get; } = window;
        public uint BrowserProcessId { get; } = browserProcessId;
        public PendingProgrammaticDownload? Pending { get; set; }
        public bool BrowserExited { get; set; }

        public void ReleaseIfIdle() => owner.ReleaseIdleProgrammaticDownloadHost(this);
    }

    private sealed class PendingProgrammaticDownload(
        Uri uri, NativeWebViewDownloadRequestOptions? options, CancellationToken cancellationToken)
    {
        private enum CompletionState
        {
            Pending,
            Completing,
            Canceled,
        }

        private readonly TaskCompletionSource<INativeWebViewDownloadItem> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _completionState;
        private Uri _navigationUri = uri;

        public ulong? NavigationId { get; private set; }
        public Uri NavigationUri => _navigationUri;
        public bool AttachmentClaimed { get; private set; }
        public bool ReportedInlineCommit { get; set; }
        public NativeWebViewDownloadRequestOptions? Options { get; } = options;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public Task<INativeWebViewDownloadItem> Task => _completion.Task;

        public bool TrackNavigation(ulong navigationId, Uri? target, bool isRedirected)
        {
            if (NavigationId is null && !isRedirected && _navigationUri.Equals(target))
                NavigationId = navigationId;
            if (NavigationId != navigationId)
                return false;

            _navigationUri = target ?? _navigationUri;
            return true;
        }

        public PendingProgrammaticDownload? ClaimAttachment(Uri? target)
        {
            if (AttachmentClaimed || Task.IsCompleted || !_navigationUri.Equals(target))
                return null;

            AttachmentClaimed = true;
            return this;
        }

        // Once accepted, the caller receives the item even if a DownloadStarted handler cancels its token.
        public bool TryCommit() =>
            Interlocked.CompareExchange(ref _completionState, (int)CompletionState.Completing, (int)CompletionState.Pending) !=
            (int)CompletionState.Canceled;

        public void TrySetResult(INativeWebViewDownloadItem item)
        {
            if (TryCommit())
                _completion.TrySetResult(item);
        }

        public bool TrySetException(Exception exception) => TryCommit() && _completion.TrySetException(exception);

        public bool TryCompleteWithoutDownload() => TrySetException(new InvalidOperationException(NoProgrammaticDownloadMessage));

        public void TrySetCanceled(CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref _completionState, (int)CompletionState.Canceled, (int)CompletionState.Pending) ==
                (int)CompletionState.Pending)
                _completion.TrySetCanceled(token);
        }
    }
}
