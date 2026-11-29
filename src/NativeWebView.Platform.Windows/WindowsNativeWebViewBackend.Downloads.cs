using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32.SafeHandles;
using NativeWebView.Core;

namespace NativeWebView.Platform.Windows;

public sealed partial class WindowsNativeWebViewBackend
{
    // Download events can outlive the controller. Keep their handlers independent of the view.
    private sealed class DownloadTracker
    {
        private static readonly TimeSpan RetainedDownloadIdleTimeout = TimeSpan.FromMinutes(1);
        private readonly Dictionary<CoreWebView2DownloadOperation, Download> _activeDownloads = [];
        private Dictionary<CoreWebView2, RetainedController>? _retainedControllers;
        private CoreWebView2Environment? _disposedOwnerEnvironment;

        public ProgrammaticDownloadHost? ProgrammaticHost { get; set; }

        public void Track(Download download)
        {
            var operation = download.Operation;
            _activeDownloads.Add(operation, download);
            operation.BytesReceivedChanged += OnDownloadProgress;
            operation.StateChanged += OnDownloadStateChanged;
        }

        private Download? FindRetry(CoreWebView2DownloadOperation operation, CoreWebView2 core, out List<Download>? ambiguous)
        {
            ambiguous = null;
            if (_activeDownloads.Count == 0)
                return null;

            var reason = operation.InterruptReason;
            if (reason == CoreWebView2DownloadInterruptReason.None)
                return null;

            var uri = operation.Uri;
            var bytesReceived = operation.BytesReceived;
            Download? match = null;

            // WebView2 can replace the operation on automatic retry without exposing a download ID.
            // Use the retained partial transfer and interrupt reason to distinguish it from a fresh request.
            // The previous operation can retain its old total after the server restarts the transfer.
            foreach (var download in _activeDownloads.Values)
            {
                var previous = download.Operation;
                if (!ReferenceEquals(download.Core, core) ||
                    previous.InterruptReason != reason ||
                    !string.Equals(previous.Uri, uri, StringComparison.Ordinal) ||
                    previous.BytesReceived != bytesReceived)
                {
                    continue;
                }

                if (match is null)
                    match = download;
                else
                    (ambiguous ??= [match]).Add(download);
            }

            return ambiguous is null ? match : null;
        }

        public async Task HandleRetryAsync(CoreWebView2DownloadOperation operation, CoreWebView2 core,
            CoreWebView2DownloadStartingEventArgs args)
        {
            Download? download = null;
            try
            {
                download = FindRetry(operation, core, out var ambiguous);
                if (download is null)
                {
                    // A known retry without a unique owner must never use a fresh/default destination.
                    args.Cancel = true;
                    if (ambiguous is not null)
                    {
                        foreach (var candidate in ambiguous)
                        {
                            FailDownload(candidate, "WebView2 could not distinguish this retry from another interrupted download.",
                                "ambiguous-download-retry");
                        }
                    }
                    return;
                }

                var previous = download.Operation;
                if (download.PendingRetry is not null)
                {
                    args.Cancel = true;
                    return;
                }

                var conflict = false;
                if (!download.Item.AllowOverwrite)
                {
                    if (SynchronizationContext.Current is null)
                    {
                        // A raw Win32 host without a managed dispatcher must stay on the owning STA.
                        conflict = download.HasDestinationConflict;
                    }
                    else
                    {
                        using var ended = new CancellationTokenSource();
                        download.PendingRetry = ended;
                        try
                        {
                            var destination = download.Item.Snapshot.DestinationPath;
                            conflict = await Task.Run(() => Path.Exists(destination), ended.Token)
                                .WaitAsync(ended.Token).ConfigureAwait(true);
                        }
                        catch (OperationCanceledException) when (ended.IsCancellationRequested)
                        {
                            args.Cancel = true;
                            return;
                        }
                        finally
                        {
                            download.PendingRetry = null;
                        }
                    }
                }

                if (download.IsTerminal || !ReferenceEquals(previous, download.Operation) ||
                    !_activeDownloads.TryGetValue(previous, out var current) || !ReferenceEquals(current, download))
                {
                    args.Cancel = true;
                    return;
                }
                if (conflict)
                {
                    args.Cancel = true;
                    FailDownload(download, DownloadDestinationExistsMessage, DownloadDestinationExistsCode);
                    return;
                }

                AcceptRetry(download, operation, args);
            }
            catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
            {
                CancelRetry(args);
                if (download is not null)
                    FailDownload(download, ex.Message, "download-retry-failed");
            }
        }

        private void AcceptRetry(Download download, CoreWebView2DownloadOperation operation, CoreWebView2DownloadStartingEventArgs args)
        {
            args.Handled = true;
            args.ResultFilePath = download.NativeDestinationPath;
            var previous = download.Operation;
            if (!ReferenceEquals(previous, operation))
            {
                _activeDownloads.Remove(previous);
                DetachEvents(previous);
                download.Operation = operation;
                Track(download);
            }
            UpdateState(operation);
            if (download.Item.Snapshot.State == NativeWebViewDownloadState.Canceled)
                args.Cancel = true;
        }

        private void OnDownloadProgress(object? sender, object args)
        {
            if (sender is not CoreWebView2DownloadOperation operation || !_activeDownloads.TryGetValue(operation, out var download))
                return;

            try
            {
                UpdateProgress(operation, download);
            }
            catch (Exception ex) when (IsClosedRuntimeException(ex))
            {
                // The process exit handler will finish the item.
            }
        }

        private static void UpdateProgress(CoreWebView2DownloadOperation operation, Download download)
        {
            var bytes = NormalizeBytesReceived(operation.BytesReceived);
            if (download.RetainedActivity != 0 && bytes > download.Item.Snapshot.BytesReceived)
                download.RetainedActivity = Stopwatch.GetTimestamp();
            download.Item.UpdateProgress(bytes, NormalizeTotalBytes(operation.TotalBytesToReceive));
        }

        private void OnDownloadStateChanged(object? sender, object args)
        {
            if (sender is not CoreWebView2DownloadOperation operation)
                return;

            try
            {
                UpdateState(operation);
            }
            catch (Exception ex) when (IsClosedRuntimeException(ex))
            {
                // The process exit handler will finish the item.
            }
        }

        public void UpdateState(CoreWebView2DownloadOperation operation)
        {
            if (!_activeDownloads.TryGetValue(operation, out var download))
                return;

            var item = download.Item;
            UpdateProgress(operation, download);
            if (!_activeDownloads.ContainsKey(operation))
                return;

            switch (operation.State)
            {
                case CoreWebView2DownloadState.InProgress:
                    if (item.Snapshot.State != NativeWebViewDownloadState.InProgress)
                        item.MarkResumed();
                    break;
                case CoreWebView2DownloadState.Completed:
                    Release(download, deleteStagedFile: false);
                    if (download.StagedPath is not null)
                        item.RefreshActionAvailability();
                    _ = PublishDownloadAsync(download);
                    break;
                case CoreWebView2DownloadState.Interrupted:
                    var reason = operation.InterruptReason;
                    if (reason == CoreWebView2DownloadInterruptReason.UserCanceled)
                    {
                        Release(download);
                        item.MarkCanceled(reason.ToString());
                    }
                    else if (reason == CoreWebView2DownloadInterruptReason.UserPaused || operation.CanResume)
                    {
                        item.MarkPaused();
                    }
                    else
                    {
                        Release(download);
                        var description = reason.ToString();
                        item.MarkFailed(description, description);
                    }
                    break;
            }
        }

        private static async Task PublishDownloadAsync(Download download)
        {
            var item = download.Item;
            try
            {
                await download.PublishDestinationAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var conflict = await Task.Run(() => download.HasDestinationConflict).ConfigureAwait(true);
                var stagedPath = conflict ? await download.DeleteStagedFileAsync().ConfigureAwait(true) : download.StagedPath;
                var message = conflict ? DownloadDestinationExistsMessage : ex.Message;
                if (stagedPath is not null)
                    message = $"{message} Staged download path: {stagedPath}";
                item.MarkFailed(message,
                    conflict ? DownloadDestinationExistsCode : "download-destination-unavailable");
                return;
            }

            var completed = item.Snapshot;
            if (completed.TotalBytesToReceive != completed.BytesReceived)
                item.UpdateProgress(completed.BytesReceived, completed.BytesReceived);
            item.MarkCompleted();
        }

        public void Release(Download download, bool deleteStagedFile = true)
        {
            download.ClearActions();
            download.PendingRetry?.Cancel();
            var operation = download.Operation;
            if (_activeDownloads.TryGetValue(operation, out var tracked) && ReferenceEquals(download, tracked))
            {
                _activeDownloads.Remove(operation);
                DetachEvents(operation);
                ReleaseRetainedControllerIfIdle(download.Core);
                if (ProgrammaticHost is { } host && ReferenceEquals(host.Core, download.Core))
                    host.ReleaseIfIdle();
            }
            if (deleteStagedFile)
                _ = download.DeleteStagedFileAsync();
            if (_activeDownloads.Count == 0)
                StopObservingBrowserExit();
        }

        public bool TryRetainController(CoreWebView2 core, CoreWebView2Controller controller)
        {
            if (!HasDownloads(core))
                return false;

            // Closing the controller stops download callbacks even if the browser keeps transferring the file.
            var window = CreateParkingWindow(1, 1);
            if (window == 0)
                return false;

            var retained = new RetainedController(this, core, controller, window);
            if (TryRetainController(retained))
                return true;

            retained.DestroyWindow();
            return false;
        }

        public void ReleaseProgrammaticController(
            CoreWebView2 core, CoreWebView2Controller controller, nint window, bool keepDownloads)
        {
            var retained = new RetainedController(this, core, controller, window);
            if (keepDownloads && TryRetainController(retained))
                return;

            try
            {
                // Reject a late native attachment while the controller's close message is queued.
                core.DownloadStarting += OnRetainedDownloadStarting;
                if (keepDownloads)
                    CancelControllerDownloads(core);
            }
            catch (Exception ex) when (ex is COMException or NotImplementedException || IsClosedRuntimeException(ex))
            {
                // A disconnected controller cannot start another download.
            }
            finally
            {
                retained.QueueClose();
            }
        }

        private bool TryRetainController(RetainedController retained)
        {
            var core = retained.Core;
            var controller = retained.Controller;
            if (!HasDownloads(core) || !retained.StartIdleTimer())
                return false;

            try
            {
                controller.IsVisible = false;
                if (controller is CoreWebView2CompositionController composition)
                    composition.RootVisualTarget = null;
                core.DownloadStarting += OnRetainedDownloadStarting;
                if (controller.ParentWindow != retained.Window)
                    controller.ParentWindow = retained.Window;
            }
            catch (Exception ex) when (ex is COMException or NotImplementedException || IsClosedRuntimeException(ex))
            {
                DetachRetainedDownloadStarting(core);
                return false;
            }

            (_retainedControllers ??= []).Add(core, retained);
            var now = Stopwatch.GetTimestamp();
            foreach (var download in _activeDownloads.Values)
            {
                if (ReferenceEquals(download.Core, core))
                    download.RetainedActivity = now;
            }
            if (HasDownloads(core))
                _ = SuspendRetainedPageAsync(core);
            else
                ReleaseRetainedControllerIfIdle(core);
            return true;
        }

        public bool HasDownloads(CoreWebView2 core)
        {
            foreach (var download in _activeDownloads.Values)
            {
                if (ReferenceEquals(download.Core, core))
                    return true;
            }
            return false;
        }

        private static async Task SuspendRetainedPageAsync(CoreWebView2 core)
        {
            try
            {
                await core.TrySuspendAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is COMException or NotImplementedException || IsClosedRuntimeException(ex))
            {
                // WebView2 can continue tracking downloads when page suspension is unavailable.
            }
        }

        private async void OnRetainedDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
        {
            if (sender is not CoreWebView2 core)
                return;

            CoreWebView2Deferral? deferral = null;
            try
            {
                if (e.DownloadOperation is { InterruptReason: not CoreWebView2DownloadInterruptReason.None } operation)
                {
                    deferral = e.GetDeferral();
                    if (SynchronizationContext.Current is not null)
                        await Task.Yield();
                    await HandleRetryAsync(operation, core, e).ConfigureAwait(true);
                }
                else
                {
                    e.Cancel = true;
                }
            }
            catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
            {
                CancelRetry(e);
            }
            finally
            {
                try
                {
                    deferral?.Complete();
                }
                catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
                {
                    // The retained controller can close while its retry is deferred.
                }
            }
        }

        private static void CancelRetry(CoreWebView2DownloadStartingEventArgs args)
        {
            try
            {
                args.Cancel = true;
            }
            catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
            {
                // The controller may already be disconnected.
            }
        }

        public void CancelControllerDownloads(CoreWebView2 core)
        {
            if (!HasDownloads(core))
                return;

            foreach (var download in _activeDownloads.Values.ToArray())
            {
                if (!ReferenceEquals(download.Core, core))
                    continue;
                try
                {
                    download.Cancel();
                }
                catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
                {
                    Release(download);
                    if (!download.IsTerminal)
                        download.Item.MarkFailed(ClosedDownloadMessage, "controller-closed");
                }
            }
        }

        private void ReleaseRetainedControllerIfIdle(CoreWebView2 core)
        {
            if (_retainedControllers is null || !_retainedControllers.TryGetValue(core, out var retained) || HasDownloads(core))
                return;

            _retainedControllers.Remove(core);
            retained.QueueClose();
        }

        private void ExpireIdleDownloads(RetainedController retained)
        {
            if (_retainedControllers?.GetValueOrDefault(retained.Core) != retained)
                return;

            var nextCheck = RetainedDownloadIdleTimeout;
            var now = Stopwatch.GetTimestamp();
            foreach (var download in _activeDownloads.Values.ToArray())
            {
                if (!ReferenceEquals(download.Core, retained.Core))
                    continue;

                var remaining = RetainedDownloadIdleTimeout - Stopwatch.GetElapsedTime(download.RetainedActivity, now);
                if (remaining <= TimeSpan.Zero)
                {
                    FailDownload(download, "The hidden WebView2 download timed out after a minute without progress.",
                        "retained-download-idle-timeout");
                }
                else if (remaining < nextCheck)
                {
                    nextCheck = remaining;
                }
            }

            if (_retainedControllers?.GetValueOrDefault(retained.Core) == retained && !retained.ScheduleIdleCheck(nextCheck))
                CancelControllerDownloads(retained.Core);
        }

        private void FailDownload(Download download, string message, string errorCode)
        {
            if (!_activeDownloads.TryGetValue(download.Operation, out var tracked) || !ReferenceEquals(tracked, download))
                return;

            Release(download, deleteStagedFile: false);
            try
            {
                download.Operation.Cancel();
            }
            catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
            {
                // The operation can already be disconnected or replaced by WebView2.
            }
            finally
            {
                _ = download.DeleteStagedFileAsync();
            }
            if (!download.IsTerminal)
                download.Item.MarkFailed(message, errorCode);
        }

        private void DetachRetainedDownloadStarting(CoreWebView2 core)
        {
            try
            {
                core.DownloadStarting -= OnRetainedDownloadStarting;
            }
            catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
            {
                // The controller can already be disconnected.
            }
        }

        private void DetachEvents(CoreWebView2DownloadOperation operation)
        {
            try
            {
                try
                {
                    operation.BytesReceivedChanged -= OnDownloadProgress;
                }
                finally
                {
                    operation.StateChanged -= OnDownloadStateChanged;
                }
            }
            catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
            {
                // Native download events can already be disconnected.
            }
        }

        public void ObserveAfterOwnerDisposal(CoreWebView2Environment? environment)
        {
            if (_activeDownloads.Count == 0)
                return;

            if (environment is not null)
            {
                try
                {
                    environment.BrowserProcessExited += OnBrowserProcessExited;
                    _disposedOwnerEnvironment = environment;
                    return;
                }
                catch (Exception ex) when (ex is COMException or NotImplementedException || IsClosedRuntimeException(ex))
                {
                    // The environment no longer provides an exit notification.
                }
            }

            FailDownloads(null, "WebView2 could no longer track this download.", "browser-process-disconnected");
        }

        private void OnBrowserProcessExited(object? sender, CoreWebView2BrowserProcessExitedEventArgs e)
        {
            if (ReferenceEquals(sender, _disposedOwnerEnvironment))
                BrowserExited(e.BrowserProcessId);
        }

        public void BrowserExited(uint browserProcessId) =>
            FailDownloads(browserProcessId, "The WebView2 browser exited before the download completed.", "browser-process-exited");

        private void FailDownloads(uint? browserProcessId, string message, string errorCode)
        {
            foreach (var download in _activeDownloads.Values.ToArray())
            {
                if (browserProcessId is not null && download.BrowserProcessId != browserProcessId)
                    continue;

                Release(download);
                if (!download.IsTerminal)
                    download.Item.MarkFailed(message, errorCode);
            }
        }

        private void StopObservingBrowserExit()
        {
            if (_disposedOwnerEnvironment is not { } environment)
                return;

            _disposedOwnerEnvironment = null;
            try
            {
                environment.BrowserProcessExited -= OnBrowserProcessExited;
            }
            catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
            {
                // The environment can already be disconnected.
            }
        }

        internal sealed class RetainedController(
            DownloadTracker tracker, CoreWebView2 core, CoreWebView2Controller controller, nint window)
        {
            private const nuint IdleTimerId = 1;
            private GCHandle _selfHandle;
            private bool _closing;

            public CoreWebView2 Core { get; } = core;
            public CoreWebView2Controller Controller => controller;
            public nint Window => window;

            public bool StartIdleTimer()
            {
                AttachToWindow();
                return ScheduleIdleCheck(RetainedDownloadIdleTimeout);
            }

            private void AttachToWindow()
            {
                if (_selfHandle.IsAllocated)
                    return;

                _selfHandle = GCHandle.Alloc(this);
                Win32.SetWindowLongPtr(window, Win32.WindowLongIndex.GWLP_USERDATA, GCHandle.ToIntPtr(_selfHandle));
            }

            public bool ScheduleIdleCheck(TimeSpan delay) =>
                Win32.SetTimer(window, IdleTimerId, (uint)Math.Ceiling(delay.TotalMilliseconds), 0) != 0;

            public void QueueClose()
            {
                AttachToWindow();
                _closing = true;
                Win32.KillTimer(window, IdleTimerId);
                // StateChanged may finish the last download. Close on the owning STA after the callback returns.
                if (!Win32.PostMessage(window, Win32.WindowMessage.CloseRetainedDownloadController, 0, 0))
                    Close();
            }

            public bool ProcessMessage(uint message, nint wParam)
            {
                if (message == Win32.WindowMessage.WM_TIMER && (nuint)wParam == IdleTimerId)
                {
                    if (!_closing)
                    {
                        try
                        {
                            tracker.ExpireIdleDownloads(this);
                        }
                        catch (Exception ex)
                        {
                            // Download event handlers can throw. The window procedure must return to Win32.
                            Trace.TraceError("Retained WebView2 download idle check failed: {0}", ex);
                        }
                    }
                    return true;
                }

                if (message == Win32.WindowMessage.CloseRetainedDownloadController && _closing)
                {
                    Close();
                    return true;
                }

                return false;
            }

            private void Close()
            {
                try
                {
                    tracker.DetachRetainedDownloadStarting(Core);
                    controller.Close();
                }
                catch (Exception ex) when (ex is COMException || IsClosedRuntimeException(ex))
                {
                    // The browser process can exit before a retained controller is closed.
                }
                finally
                {
                    DestroyWindow();
                }
            }

            public void DestroyWindow()
            {
                Win32.KillTimer(window, IdleTimerId);
                Win32.SetWindowLongPtr(window, Win32.WindowLongIndex.GWLP_USERDATA, 0);
                if (_selfHandle.IsAllocated)
                    _selfHandle.Free();
                Win32.DestroyWindow(window);
            }
        }

        private static async Task RetryStageFileOperationAsync(Action operation)
        {
            // Scanners and indexers can temporarily deny rename or deletion. Keep those
            // operations off the owning STA and retry only the Windows sharing errors.
            for (var delay = 50; ; delay *= 2)
            {
                try
                {
                    operation();
                    return;
                }
                catch (IOException ex) when (delay <= 1600 &&
                    ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                }
            }
        }

        internal sealed class Download
        {
            private readonly DownloadTracker _tracker;
            private readonly NativeWebViewDownloadNativeOperation _actions;
            private CancellationTokenSource? _destinationSelection;
            private Task<DownloadStage?>? _stagePreparation;
            private DownloadStage? _stage;
            private Task<string?>? _stagedFileCleanup;

            public Download(
                DownloadTracker tracker,
                CoreWebView2DownloadOperation operation,
                CoreWebView2 core,
                uint browserProcessId,
                NativeWebViewDownloadManager manager,
                Uri uri,
                NativeWebViewDownloadRequestOptions options,
                CancellationTokenSource destinationSelection,
                out NativeWebViewDownloadStartingEventArgs starting)
            {
                _tracker = tracker;
                Operation = operation;
                Core = core;
                BrowserProcessId = browserProcessId;
                _destinationSelection = destinationSelection;
                _actions = new NativeWebViewDownloadNativeOperation
                {
                    PauseAsync = PauseAsync,
                    ResumeAsync = ResumeAsync,
                    CancelAsync = CancelAsync,
                };
                starting = manager.CreateDownloadStarting(uri, options, _actions);
                Item = (NativeWebViewDownloadManager.NativeWebViewDownloadItem)starting.Item;
            }

            public CoreWebView2DownloadOperation Operation { get; set; }

            public CoreWebView2 Core { get; }

            public uint BrowserProcessId { get; }

            public long RetainedActivity { get; set; }

            public CancellationTokenSource? PendingRetry { get; set; }

            public NativeWebViewDownloadManager.NativeWebViewDownloadItem Item { get; }

            public bool IsTerminal => Item.Snapshot.State is
                NativeWebViewDownloadState.Completed or NativeWebViewDownloadState.Canceled or NativeWebViewDownloadState.Failed;

            public bool HasDestinationConflict => !Item.AllowOverwrite && Path.Exists(Item.Snapshot.DestinationPath);

            public string NativeDestinationPath => _stage?.FilePath ?? Item.Snapshot.DestinationPath!;

            public async Task<string?> PrepareNativeDestinationAsync(CancellationToken cancellationToken)
            {
                var destination = Item.Snapshot.DestinationPath!;
                if (Item.AllowOverwrite)
                    return destination;
                var id = Item.Snapshot.Id;
                if (SynchronizationContext.Current is null)
                {
                    // A raw Win32 host without a managed dispatcher must stay on the owning STA.
                    _stage = DownloadStage.Create(destination, id, cancellationToken);
                    return _stage?.FilePath;
                }

                // Keep the task until it settles so cancellation can release the native deferral
                // immediately and still clean up a folder created by a slow filesystem call.
                _stagePreparation = Task.Run(() => DownloadStage.Create(destination, id, cancellationToken), cancellationToken);
                _stage = await _stagePreparation.WaitAsync(cancellationToken).ConfigureAwait(true);
                _stagePreparation = null;
                return _stage?.FilePath;
            }

            public string? StagedPath => _stage?.FilePath;

            public async Task PublishDestinationAsync()
            {
                if (_stage is not { } stage)
                    return;

                var destination = Item.Snapshot.DestinationPath!;
                await stage.MoveToAsync(destination).ConfigureAwait(false);
                if (stage.OwnedDirectory is not null)
                    await DeleteStageAsync(stage).ConfigureAwait(false);
                _stage = null;
            }

            public Task<string?> DeleteStagedFileAsync()
            {
                if (_stagedFileCleanup is not null)
                    return _stagedFileCleanup;

                var stage = _stage;
                var preparation = _stagePreparation;
                _stage = null;
                _stagePreparation = null;
                return _stagedFileCleanup = DeleteStageAfterPreparationAsync(stage, preparation);
            }

            private static async Task<string?> DeleteStageAfterPreparationAsync(DownloadStage? stage, Task<DownloadStage?>? preparation)
            {
                if (stage is null && preparation is not null)
                {
                    try
                    {
                        stage = await preparation.ConfigureAwait(false);
                    }
                    catch (Exception) when (preparation.IsCanceled || preparation.IsFaulted)
                    {
                        // Preparation did not create a staging directory.
                    }
                }
                return stage is null ? null : await DeleteStageAsync(stage).ConfigureAwait(false);
            }

            private static async Task<string?> DeleteStageAsync(DownloadStage stage)
            {
                try
                {
                    await Task.Run(() => RetryStageFileOperationAsync(stage.Delete)).ConfigureAwait(false);
                    return null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning("Could not remove the staged WebView2 download at {0}: {1}", stage.FilePath, ex.Message);
                    return stage.FilePath;
                }
            }

            public void EndDestinationSelection() => _destinationSelection = null;

            public void ClearActions()
            {
                _actions.PauseAsync = null;
                _actions.ResumeAsync = null;
                _actions.CancelAsync = null;
            }

            private Task<NativeWebViewDownloadActionResult> PauseAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Operation.Pause();
                if (!IsTerminal && Item.Snapshot.State != NativeWebViewDownloadState.Paused)
                    Item.MarkPaused();
                return Task.FromResult(NativeWebViewDownloadActionResult.Success());
            }

            private Task<NativeWebViewDownloadActionResult> ResumeAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Operation.CanResume)
                    return Task.FromResult(NativeWebViewDownloadActionResult.Unsupported("This WebView2 download cannot be resumed."));

                Operation.Resume();
                if (RetainedActivity != 0)
                    RetainedActivity = Stopwatch.GetTimestamp();
                if (!IsTerminal && Item.Snapshot.State != NativeWebViewDownloadState.InProgress)
                    Item.MarkResumed();
                return Task.FromResult(NativeWebViewDownloadActionResult.Success());
            }

            private Task<NativeWebViewDownloadActionResult> CancelAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Cancel();
                return Task.FromResult(NativeWebViewDownloadActionResult.Success());
            }

            public void Cancel()
            {
                if (_destinationSelection is { } selection)
                {
                    // DownloadStarting still owns the native deferral and will set its Cancel flag.
                    ClearActions();
                    try
                    {
                        if (!IsTerminal)
                            Item.MarkCanceled("Download was canceled before it started.");
                    }
                    finally
                    {
                        selection.Cancel();
                    }
                    return;
                }

                var retryPending = PendingRetry is not null;
                try
                {
                    Operation.Cancel();
                }
                catch (Exception ex) when (retryPending && (ex is COMException || IsClosedRuntimeException(ex)))
                {
                    // The deferred retry will cancel its replacement when this item is released.
                }
                _tracker.Release(this);
                if (!IsTerminal)
                    Item.MarkCanceled("Download was canceled.");
            }
        }

        private sealed class DownloadStage(string filePath, string? ownedDirectory = null)
        {
            private const int MaxStagedExtensionLength = 64;
            private const int MaxCompactDirectoryNameLength = 8;
            private const int ReservationAttempts = 64;
            private const int ErrorAccessDenied = 5;
            private const int ErrorFileExists = 80;
            private const int ErrorAlreadyExists = 183;
            private const int HResultDirectoryNotEmpty = unchecked((int)0x80070091);
            private const uint FileObject = 1;
            private const uint DaclSecurityInformation = 0x00000004;
            private const uint LabelSecurityInformation = 0x00000010;
            private const uint PublicationSecurityInformation = DaclSecurityInformation | LabelSecurityInformation;
            private const uint AutoInheritDacl = 1;
            private const uint AutoInheritSacl = 2;
            private const ushort DaclAutoInheritRequested = 0x0100;
            private const ushort SaclAutoInheritRequested = 0x0200;
            private const ushort DaclAutoInherited = 0x0400;
            private const ushort SaclAutoInherited = 0x0800;
            private const uint ReadData = 0x00000001;
            private const uint WriteData = 0x00000002;
            private const uint ReadAttributes = 0x00000080;
            private const uint DeleteAccess = 0x00010000;
            private const uint ReadControl = 0x00020000;
            private const uint WriteDac = 0x00040000;
            private const uint WriteOwner = 0x00080000;
            private const uint CreateNew = 1;
            private const uint OpenExisting = 3;
            private const uint OpenReparsePoint = 0x00200000;
            private const uint BackupSemantics = 0x02000000;
            private const uint DeleteOnClose = 0x04000000;
            private const int FileIdInfoClass = 18;
            private const uint SetCompressionControl = 0x0009C040;
            private const ushort NoCompression = 0;
            private const ushort DefaultCompression = 1;
            private const string PartialDownloadSuffix = ".crdownload";
            private const string ShortDirectoryNames = "0123456789abcdefghijklmnopqrstuvwxyz";

            public string FilePath { get; } = filePath;
            public string? OwnedDirectory { get; } = ownedDirectory;

            public static DownloadStage? Create(string destination, Guid id, CancellationToken cancellationToken)
            {
                if (Path.Exists(destination))
                    return null;
                cancellationToken.ThrowIfCancellationRequested();

                // Keep ordinary extensions for native file-type checks and bound unusually long extensions.
                var extension = Path.GetExtension(destination);
                if (extension.Length > MaxStagedExtensionLength)
                    extension = ".tmp";
                var parent = Path.GetDirectoryName(destination)!;
                var path = Path.Join(parent, $".nativewebview-{id:N}{extension}");
                if (path.Length <= Math.Max(destination.Length, MaxLegacyPathLength - PartialDownloadSuffix.Length))
                    return new DownloadStage(path);

                // The destination directory may be too deep to fit both a folder and a file
                // with the original extension. Use a nearer ancestor within the volume if necessary.
                var fileName = "d" + extension;
                var pathBudget = Math.Max(destination.Length, MaxLegacyPathLength);
                Directory.CreateDirectory(parent);
                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException();

                using var identity = WindowsIdentity.GetCurrent();
                var stageOwner = identity.User ?? throw new IOException("Could not determine the owner of the staging folder.");
                var permissions = CreatePrivateStagePermissions(stageOwner);
                var descriptor = GCHandle.Alloc(permissions, GCHandleType.Pinned);
                try
                {
                    var security = new DirectorySecurityAttributes(descriptor.AddrOfPinnedObject());
                    for (string? candidate = parent; candidate is not null;)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var nameLength = Math.Min(MaxCompactDirectoryNameLength,
                            pathBudget - Path.Join(candidate, "x", fileName).Length + 1);
                        if (nameLength > 0 &&
                            ReserveDirectory(candidate, destination, fileName, nameLength, in security, cancellationToken) is { } stage)
                            return stage;

                        var ancestor = Path.GetDirectoryName(candidate);
                        if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0 &&
                            (ancestor is null || !AreOnSameVolume(candidate, ancestor)))
                            break;
                        candidate = ancestor;
                    }
                }
                finally
                {
                    descriptor.Free();
                }

                throw new IOException($"Could not reserve a staging folder for '{destination}'.");
            }

            private static DownloadStage? ReserveDirectory(string parent, string destination, string fileName, int nameLength,
                in DirectorySecurityAttributes security, CancellationToken cancellationToken)
            {
                var start = Random.Shared.Next(ShortDirectoryNames.Length);
                var attempts = nameLength == 1 ? ShortDirectoryNames.Length : ReservationAttempts;
                for (var attempt = 0; attempt < attempts; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = nameLength == 1
                        ? ShortDirectoryNames[(start + attempt) % ShortDirectoryNames.Length].ToString()
                        : Guid.NewGuid().ToString("N")[..nameLength];
                    var directory = Path.Join(parent, name);
                    if (string.Equals(directory, destination, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var path = Path.Join(directory, fileName);
                    // Reserve the directory and leave the transfer file absent. WebView2 owns
                    // any intermediate names inside the directory until the transfer settles.
                    if (CreateDirectoryW(ToExtendedPath(directory), in security))
                        return new DownloadStage(path, directory);
                    var error = Marshal.GetLastPInvokeError();
                    if (error == ErrorAccessDenied)
                        return null;
                    if (error is not (ErrorFileExists or ErrorAlreadyExists))
                        throw FileOperationError(error);
                }

                return null;
            }

            public Task MoveToAsync(string destination) => Task.Run(() => RetryStageFileOperationAsync(() => MoveTo(destination)));

            private void MoveTo(string destination)
            {
                if (OwnedDirectory is null)
                {
                    File.Move(FilePath, destination, overwrite: false);
                    return;
                }

                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException();

                if (Path.Exists(destination))
                    throw FileOperationError(ErrorAlreadyExists);

                var sourcePath = ToExtendedPath(FilePath);
                var destinationDirectory = Path.GetDirectoryName(destination)!;
                MatchStageCompression(sourcePath, destinationDirectory);

                // Keep the rights to restore the private security after a failed rename.
                using var file = OpenStageFile(sourcePath, ReadControl | WriteDac | WriteOwner);
                var error = GetSecurityInfo(file, FileObject, PublicationSecurityInformation, 0, 0,
                    0, out var privateLabel, out var privateDescriptor);
                if (error != 0)
                    throw FileOperationError(error);

                try
                {
                    var applied = ApplyDestinationFileSecurity(file, destinationDirectory, privateLabel != 0);
                    // Publish by rename on the same volume without replacing an existing file.
                    if (MoveFileExW(sourcePath, ToExtendedPath(destination), flags: 0))
                        return;

                    var moveError = Marshal.GetLastPInvokeError();
                    // Keep the file private and recoverable while waiting for a retry or reporting failure.
                    if (!SetKernelObjectSecurity(file, applied, privateDescriptor))
                        Trace.TraceWarning("Could not restore the staging permissions for WebView2 download at {0}: {1}",
                            FilePath, new Win32Exception(Marshal.GetLastPInvokeError()).Message);
                    throw FileOperationError(moveError);
                }
                finally
                {
                    _ = LocalFree(privateDescriptor);
                }
            }

            [SupportedOSPlatform("windows")]
            private static byte[] CreatePrivateStagePermissions(SecurityIdentifier owner)
            {
                var stageAcl = new RawAcl(GenericAcl.AclRevision, 1);
                stageAcl.InsertAce(0, new CommonAce(AceFlags.ObjectInherit | AceFlags.ContainerInherit, AceQualifier.AccessAllowed,
                    (int)FileSystemRights.FullControl, owner, isCallback: false, opaque: null));
                var stage = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected,
                    owner: null, group: null, systemAcl: null, discretionaryAcl: stageAcl);
                var result = new byte[stage.BinaryLength];
                stage.GetBinaryForm(result, 0);
                return result;
            }

            private static void MatchStageCompression(string sourcePath, string destinationDirectory)
            {
                var destinationCompressed = (ReadDestinationAttributes(destinationDirectory) & FileAttributes.Compressed) != 0;
                var stageCompressed = (File.GetAttributes(sourcePath) & FileAttributes.Compressed) != 0;
                if (stageCompressed == destinationCompressed)
                    return;

                // Change compression before applying the destination ACL, while the private stage is writable.
                // A sharing retry can use the converted file without processing its data again.
                using var file = OpenStageFile(sourcePath, ReadData | WriteData);
                var format = destinationCompressed ? DefaultCompression : NoCompression;
                if (!DeviceIoControl(file, SetCompressionControl, in format, sizeof(ushort), 0, 0, out _, 0))
                    throw FileOperationError(Marshal.GetLastPInvokeError());
            }

            private static FileAttributes ReadDestinationAttributes(string directory)
            {
                using var folder = OpenDestinationDirectory(directory, ReadAttributes);
                if (!folder.IsInvalid)
                    return File.GetAttributes(folder);

                var error = Marshal.GetLastPInvokeError();
                if (error != ErrorAccessDenied)
                    throw FileOperationError(error);

                using var probe = CreateDestinationProbe(directory, ReadAttributes);
                return File.GetAttributes(probe);
            }

            // Follow directory junctions and symlinks for both compression and security inheritance.
            private static SafeFileHandle OpenDestinationDirectory(string directory, uint access) =>
                CreateFileW(ToExtendedPath(directory), access, FileShare.ReadWrite | FileShare.Delete,
                    0, OpenExisting, BackupSemantics, 0);

            private static bool AreOnSameVolume(string directory, string ancestor)
            {
                using var target = OpenDestinationDirectory(directory, ReadAttributes);
                using var parent = OpenDestinationDirectory(ancestor, ReadAttributes);
                var size = (uint)Marshal.SizeOf<FileIdInformation>();
                return !target.IsInvalid && !parent.IsInvalid &&
                    GetFileInformationByHandleEx(target, FileIdInfoClass, out var targetInfo, size) &&
                    GetFileInformationByHandleEx(parent, FileIdInfoClass, out var parentInfo, size) &&
                    targetInfo.VolumeSerialNumber == parentInfo.VolumeSerialNumber;
            }

            private static SafeFileHandle OpenStageFile(string path, uint access)
            {
                var file = CreateFileW(path, access, FileShare.ReadWrite | FileShare.Delete,
                    0, OpenExisting, OpenReparsePoint, 0);
                if (!file.IsInvalid)
                    return file;

                var error = Marshal.GetLastPInvokeError();
                file.Dispose();
                throw FileOperationError(error);
            }

            [SupportedOSPlatform("windows")]
            private static uint ApplyDestinationFileSecurity(SafeFileHandle stage, string destinationDirectory, bool hadLabel)
            {
                using var directory = OpenDestinationDirectory(destinationDirectory, ReadControl);
                nint parent = 0;
                var error = directory.IsInvalid ? Marshal.GetLastPInvokeError() :
                    GetSecurityInfo(directory, FileObject, PublicationSecurityInformation, 0, 0, 0, out _, out parent);
                if (error == ErrorAccessDenied)
                    return ApplySecurityFromNewFile(stage, destinationDirectory, hadLabel);
                if (error != 0)
                    throw FileOperationError(error);
                try
                {
                    // Derive the inherited access rules and mandatory label for a file created here.
                    using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                    var mapping = new FileAccessMapping();
                    if (!CreatePrivateObjectSecurityEx(parent, 0, out var child, 0, false, AutoInheritDacl | AutoInheritSacl,
                            identity.AccessToken, in mapping))
                        throw FileOperationError(Marshal.GetLastPInvokeError());

                    try
                    {
                        return ApplyStageSecurity(stage, child, hadLabel);
                    }
                    finally
                    {
                        _ = DestroyPrivateObjectSecurity(ref child);
                    }
                }
                finally
                {
                    _ = LocalFree(parent);
                }
            }

            private static uint ApplySecurityFromNewFile(SafeFileHandle stage, string destinationDirectory, bool hadLabel)
            {
                // A folder can allow file creation while denying READ_CONTROL. Read the inherited
                // security through the creation handle before publishing the stage by rename.
                using var file = CreateDestinationProbe(destinationDirectory, ReadControl);
                var error = GetSecurityInfo(file, FileObject, PublicationSecurityInformation, 0, 0, 0, out _, out var descriptor);
                if (error != 0)
                    throw FileOperationError(error);
                try
                {
                    return ApplyStageSecurity(stage, descriptor, hadLabel);
                }
                finally
                {
                    _ = LocalFree(descriptor);
                }
            }

            private static SafeFileHandle CreateDestinationProbe(string directory, uint access)
            {
                var path = Path.Join(directory, $".nativewebview-{Guid.NewGuid():N}.tmp");
                var file = CreateFileW(ToExtendedPath(path), access | DeleteAccess, FileShare.None, 0, CreateNew, DeleteOnClose, 0);
                if (!file.IsInvalid)
                    return file;

                var error = Marshal.GetLastPInvokeError();
                file.Dispose();
                throw FileOperationError(error);
            }

            private static uint ApplyStageSecurity(SafeFileHandle stage, nint descriptor, bool hadLabel)
            {
                if (!GetSecurityDescriptorControl(descriptor, out var flags, out _))
                    throw FileOperationError(Marshal.GetLastPInvokeError());
                // Preserve propagation of later folder changes for both parts of the descriptor.
                ushort inherit = (flags & DaclAutoInherited) != 0 ? DaclAutoInheritRequested : (ushort)0;
                if ((flags & SaclAutoInherited) != 0)
                    inherit |= SaclAutoInheritRequested;
                if (inherit != 0 && !SetSecurityDescriptorControl(descriptor, inherit, inherit))
                    throw FileOperationError(Marshal.GetLastPInvokeError());

                if (!GetSecurityDescriptorSacl(descriptor, out var hasSacl, out var label, out _))
                    throw FileOperationError(Marshal.GetLastPInvokeError());
                var information = hadLabel || (hasSacl && label != 0) ? PublicationSecurityInformation : DaclSecurityInformation;
                // Apply the derived descriptor directly. SetSecurityInfo would inherit from the staging folder.
                if (!SetKernelObjectSecurity(stage, information, descriptor))
                    throw FileOperationError(Marshal.GetLastPInvokeError());
                return information;
            }

            public void Delete()
            {
                if (OwnedDirectory is null)
                {
                    File.Delete(FilePath);
                    return;
                }

                try
                {
                    try
                    {
                        Directory.Delete(OwnedDirectory);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException { HResult: HResultDirectoryNotEmpty })
                    {
                        Directory.Delete(OwnedDirectory, recursive: true);
                    }
                }
                catch (DirectoryNotFoundException)
                {
                    // WebView2 or the filesystem has already removed the directory.
                }
            }

            private static string ToExtendedPath(string path)
            {
                if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
                    return path;
                return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
            }

            private static IOException FileOperationError(int error) =>
                new(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);

            [StructLayout(LayoutKind.Sequential)]
            private readonly struct DirectorySecurityAttributes(nint descriptor)
            {
                private readonly uint _length = (uint)Marshal.SizeOf<DirectorySecurityAttributes>();
                private readonly nint _descriptor = descriptor;
                private readonly int _inheritHandle = 0;
            }

            [StructLayout(LayoutKind.Sequential)]
            private readonly struct FileIdInformation
            {
                public readonly ulong VolumeSerialNumber;
                public readonly Guid FileId;
            }

            [SupportedOSPlatform("windows")]
            [StructLayout(LayoutKind.Sequential)]
            private readonly struct FileAccessMapping()
            {
                private readonly uint _read = 0x00120089;
                private readonly uint _write = 0x00120116;
                private readonly uint _execute = 0x001200A0;
                private readonly uint _all = (uint)FileSystemRights.FullControl;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool CreateDirectoryW(string path, in DirectorySecurityAttributes securityAttributes);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint securityAttributes,
                uint creationDisposition, uint flagsAndAttributes, nint templateFile);

            [DllImport("kernel32.dll", ExactSpelling = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
                out FileIdInformation information, uint informationSize);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool DeviceIoControl(SafeFileHandle file, uint controlCode, in ushort input, uint inputSize,
                nint output, uint outputSize, out uint bytesReturned, nint overlapped);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool MoveFileExW(string existingPath, string newPath, uint flags);

            [DllImport("kernel32.dll", ExactSpelling = true)]
            private static extern nint LocalFree(nint memory);

            [DllImport("advapi32.dll", ExactSpelling = true)]
            private static extern int GetSecurityInfo(SafeFileHandle file, uint objectType, uint information, nint owner, nint group,
                nint dacl, out nint sacl, out nint descriptor);

            [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetSecurityDescriptorSacl(nint descriptor, [MarshalAs(UnmanagedType.Bool)] out bool present,
                out nint sacl, [MarshalAs(UnmanagedType.Bool)] out bool defaulted);

            [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetSecurityDescriptorControl(nint descriptor, out ushort flags, out uint revision);

            [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool SetSecurityDescriptorControl(nint descriptor, ushort mask, ushort flags);

            [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool SetKernelObjectSecurity(SafeFileHandle file, uint information, nint descriptor);

            [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool CreatePrivateObjectSecurityEx(nint parent, nint creator, out nint child, nint objectType,
                [MarshalAs(UnmanagedType.Bool)] bool isContainer, uint autoInheritFlags, SafeAccessTokenHandle token, in FileAccessMapping mapping);

            [DllImport("advapi32.dll", ExactSpelling = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool DestroyPrivateObjectSecurity(ref nint descriptor);
        }
    }
}
