using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Web.WebView2.Core;
using NativeWebView.Core;

namespace NativeWebView.Platform.Windows;

public sealed partial class WindowsNativeWebViewBackend
{
    private static readonly TimeSpan BrowserExitNotificationTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RendererReloadCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RendererReplacementTimeout = TimeSpan.FromSeconds(2);

    private uint _browserProcessId;
    private bool _observesBrowserProcessExit;
    private BrowserStartup? _browserStartup;
    private BrowserRecovery? _browserRecovery;
    private CancellationTokenSource? _rendererLifetime;
    private ulong? _rendererNavigationId;
    private ulong? _rendererContentNavigationId;
    private RendererReload? _rendererReload;
    private long _lastRendererReload;

    internal bool IsBrowserRecovering => _browserRecovery is not null;

    private void EndRendererOperations()
    {
        CancelRendererReload();
        using var lifetime = _rendererLifetime;
        _rendererLifetime = null;
        _rendererNavigationId = null;
        _rendererContentNavigationId = null;
        lifetime?.Cancel();
    }

    private void RestoreRendererOperations(ulong navigationId)
    {
        if (_rendererLifetime is null && _rendererNavigationId == navigationId)
        {
            _rendererLifetime = new CancellationTokenSource();
            _rendererNavigationId = null;
            _rendererContentNavigationId = null;
            CancelRendererReload();
            NotifyTabFocusReady();
        }
    }

    private void BeginRendererRecovery(CoreWebView2 core)
    {
        EndRendererOperations();
        if (_lastRendererReload == 0 || Stopwatch.GetElapsedTime(_lastRendererReload) >= RendererReloadCooldown)
            ScheduleRendererReload(core);

        NavigationCompleted?.Invoke(this, new NativeWebViewNavigationCompletedEventArgs(
            _currentUrl, false, error: "renderer-process-failed"));
    }

    private void ScheduleRendererReload(CoreWebView2 core, Uri? replacementUri = null)
    {
        var reload = new RendererReload();
        if (replacementUri is not null)
            reload.SetReplacement(new RendererReplacement(replacementUri));
        _rendererReload = reload;
        _ = ReloadRendererAsync(core, reload);
    }

    private void CancelRendererReload()
    {
        var reload = _rendererReload;
        _rendererReload = null;
        reload?.SetReplacement(null);
    }

    private void ResolveRendererReplacement(RendererReplacement? replacement, Uri? uri)
    {
        if (replacement is not null && _rendererReload is { } reload &&
            ReferenceEquals(reload.Replacement, replacement) && TabRequestMatches(replacement.Uri, uri))
            reload.SetReplacement(null);
    }

    private void TrackRendererNavigation(ulong navigationId)
    {
        if (_rendererLifetime is not null)
            return;

        if (_rendererNavigationId != navigationId)
            _rendererContentNavigationId = null;
        _rendererNavigationId = navigationId;
        if (_rendererReload is { } reload)
            reload.NavigationId = navigationId;
    }

    private void ResumeRendererReload(CoreWebView2 core, ulong navigationId)
    {
        if (_rendererNavigationId != navigationId)
            return;

        _rendererNavigationId = null;
        _rendererContentNavigationId = null;
        if (_rendererReload is not { } reload || reload.NavigationId != navigationId)
            return;

        // Keep a newer request that was made while the failed navigation was in flight.
        var replacementUri = reload.Replacement?.Uri;
        CancelRendererReload();
        ScheduleRendererReload(core, replacementUri);
    }

    private async Task ReloadRendererAsync(CoreWebView2 core, RendererReload reload)
    {
        // WebView2 serializes callbacks. Reload after the process failure callback returns.
        await Task.Yield();
        var started = Stopwatch.GetTimestamp();
        while (ReferenceEquals(_rendererReload, reload) && reload.NavigationId is null && reload.Replacement is { } replacement)
        {
            // A Navigate call can return before its NavigationStarting event. Give its policy
            // decision precedence, with a fallback for requests that never start a document load.
            var remaining = RendererReplacementTimeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                break;
            try
            {
                await replacement.Decided.Task.WaitAsync(remaining).ConfigureAwait(true);
            }
            catch (TimeoutException)
            {
                break;
            }
        }

        if (_disposed || !ReferenceEquals(_rendererReload, reload) || reload.NavigationId is not null ||
            !ReferenceEquals(core, _coreWebView))
            return;

        CancelRendererReload();
        _lastRendererReload = Stopwatch.GetTimestamp();
        try
        {
            ReloadRuntime(core);
        }
        catch (Exception ex) when (IsClosedRuntimeException(ex))
        {
            // The browser-process exit handler will replace the closed controller.
        }
        catch
        {
            NavigationCompleted?.Invoke(this, new NativeWebViewNavigationCompletedEventArgs(
                _currentUrl, false, error: "renderer-process-recovery-failed"));
        }
    }

    private sealed class RendererReload
    {
        public ulong? NavigationId { get; set; }
        public RendererReplacement? Replacement { get; private set; }

        public void SetReplacement(RendererReplacement? replacement)
        {
            var previous = Replacement;
            Replacement = replacement;
            previous?.Decided.TrySetResult();
        }
    }

    private sealed class RendererReplacement(Uri uri)
    {
        public Uri Uri { get; } = uri;
        public TaskCompletionSource Decided { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void ObserveRuntimeEnvironment(CoreWebView2Environment environment)
    {
        _environment = environment;
        try
        {
            environment.BrowserProcessExited += OnBrowserProcessExited;
            _observesBrowserProcessExit = true;
        }
        catch (NotImplementedException)
        {
            // Older WebView2 runtimes can report the failure through ProcessFailed alone.
        }
    }

    private void ReleaseRuntimeEnvironment()
    {
        var environment = _environment;
        _environment = null;
        if (!_observesBrowserProcessExit || environment is null)
            return;

        _observesBrowserProcessExit = false;
        try
        {
            environment.BrowserProcessExited -= OnBrowserProcessExited;
        }
        catch (Exception ex) when (IsClosedRuntimeException(ex))
        {
            // The environment has already disconnected from the old browser.
        }
    }

    private void OnBrowserProcessExited(object? sender, CoreWebView2BrowserProcessExitedEventArgs e)
    {
        if (!ReferenceEquals(sender, _environment) || !OperatingSystem.IsWindows())
            return;

        if (e.BrowserProcessExitKind == CoreWebView2BrowserProcessExitKind.Failed ||
            _browserStartup?.ProcessId == e.BrowserProcessId)
            BeginBrowserRecovery(e.BrowserProcessId, exitObserved: true);

        _downloadTracker.BrowserExited(e.BrowserProcessId);
    }

    [SupportedOSPlatform("windows")]
    private void BeginBrowserRecovery(uint processId, bool exitObserved)
    {
        if (_disposed || processId == 0)
            return;

        if (_browserStartup is { } startup && startup.ProcessId == processId)
        {
            if (exitObserved || !_observesBrowserProcessExit)
                startup.ProcessExited.TrySetResult();
            if (!startup.HasExited)
            {
                startup.HasExited = true;
                _controllerLifetime?.Cancel();
            }
            return;
        }

        if (_browserRecovery is { } pending && pending.ProcessId == processId)
        {
            if (exitObserved)
                pending.ProcessExited.TrySetResult();
            return;
        }

        if (_browserProcessId != processId || !IsRuntimeReady())
            return;

        var recovery = new BrowserRecovery(processId);
        _browserRecovery = recovery;
        if (exitObserved || !_observesBrowserProcessExit)
            recovery.ProcessExited.TrySetResult();

        var url = _navigationReplayState.ReplayUri ?? _currentUrl;
        try
        {
#if WINDOWS
            _compositedPresenter?.InvalidateBrowserController();
#endif
            // The closed controller cannot supply navigation state. The replay state already owns the URL.
            DestroyRuntimeController(browserProcessExited: true);
            _downloadTracker.BrowserExited(processId);
        }
        finally
        {
            _ = RecoverBrowserAsync(recovery);
        }

        NavigationCompleted?.Invoke(this, new NativeWebViewNavigationCompletedEventArgs(url, false, error: "browser-process-failed"));
    }

    [SupportedOSPlatform("windows")]
    private async Task RecoverBrowserAsync(BrowserRecovery recovery)
    {
        Exception? failure = null;
        try
        {
            // WebView2 may deliver the environment event first. Recreate after the native callback returns.
            await Task.Yield();
            await WaitForBrowserExitAsync(recovery.ProcessExited.Task).ConfigureAwait(true);

            await _runtimeGate.WaitAsync().ConfigureAwait(true);
            try
            {
                if (_disposed || !ReferenceEquals(_browserRecovery, recovery) || !HasRuntimeAttachment)
                    return;

                ReleaseRuntimeEnvironment();
                await InitializeAttachedRuntimeAsync(CancellationToken.None, reportInitializationFailure: false).ConfigureAwait(true);
            }
            finally
            {
                _runtimeGate.Release();
            }
        }
        catch (Exception ex)
        {
            if (!_disposed && ReferenceEquals(_browserRecovery, recovery))
                failure = ex;
        }
        finally
        {
            if (ReferenceEquals(_browserRecovery, recovery))
                _browserRecovery = null;
            recovery.Completed.TrySetResult();
        }

        if (failure is not null)
        {
#if WINDOWS
            _compositedPresenter?.ReportBrowserRecoveryFailure(failure.Message);
#endif
            NavigationCompleted?.Invoke(this, new NativeWebViewNavigationCompletedEventArgs(
                _navigationReplayState.ReplayUri ?? _currentUrl, false, error: "browser-process-recovery-failed"));
        }
    }

    private static async Task WaitForBrowserExitAsync(Task exitNotification, CancellationToken cancellationToken = default)
    {
        try
        {
            await exitNotification.WaitAsync(BrowserExitNotificationTimeout, cancellationToken).ConfigureAwait(true);
        }
        catch (TimeoutException)
        {
            // The normal controller initialization retries handle an old runtime that missed the notification.
        }
    }

    private async Task WaitForRuntimeMutationAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_browserRecovery is { } recovery)
                await recovery.Completed.Task.WaitAsync(cancellationToken).ConfigureAwait(true);

            await _runtimeGate.WaitAsync(cancellationToken).ConfigureAwait(true);
            if (_browserRecovery is null)
                return;

            _runtimeGate.Release();
        }
    }

    private void CancelBrowserRecovery()
    {
        var recovery = _browserRecovery;
        _browserRecovery = null;
        recovery?.ProcessExited.TrySetResult();
        recovery?.Completed.TrySetResult();
    }

    internal static bool IsClosedRuntimeException(Exception exception)
    {
        var hresult = exception.InnerException is COMException inner ? inner.HResult : exception.HResult;
        return hresult is unchecked((int)0x8007139F) // ERROR_INVALID_STATE from a closed WebView2 controller
            or unchecked((int)0x80010108) // RPC_E_DISCONNECTED
            or unchecked((int)0x800706BA); // RPC_S_SERVER_UNAVAILABLE
    }

    private sealed class BrowserStartup(uint processId)
    {
        public uint ProcessId { get; } = processId;
        public bool HasExited { get; set; }
        public TaskCompletionSource ProcessExited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class BrowserRecovery(uint processId)
    {
        public uint ProcessId { get; } = processId;
        public TaskCompletionSource ProcessExited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
