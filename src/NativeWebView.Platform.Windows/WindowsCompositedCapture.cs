#if WINDOWS
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Microsoft.Win32.SafeHandles;
using NativeWebView.Core;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using WindowsVisual = Windows.UI.Composition.ContainerVisual;

namespace NativeWebView.Platform.Windows;

internal sealed class WindowsCompositedCapture : IAsyncDisposable
{
    private const int BufferCount = 2;
    // On Windows 11 24H2+ (build 26100+), leaving MinUpdateInterval at 0 triggers DWM's ~60 Hz cap;
    // 1 ms unlocks 120/144/165/240 Hz capture without phase-beating high-refresh displays.
    private const long MinimumCaptureInterval = TimeSpan.TicksPerMillisecond;
    private const long PacingTolerance = 4 * TimeSpan.TicksPerMillisecond;
    private const long MaximumCapturePacedInterval = 20 * TimeSpan.TicksPerMillisecond;
    private const int PresentationIdle = 0;
    private const int PresentationRunning = 1;
    private const int PresentationCompleted = 2;

    private static readonly long MaximumPacingTolerance = PacingTolerance * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
    private static readonly Guid GraphicsCaptureSession5 = new("67c0ea62-1f85-5061-925a-239be0ac09cb");
    private static readonly Action<Task, object?> OnSurfaceUpdateCompletedUncapped =
        static (task, state) => ((WindowsCompositedCapture)state!).OnSurfaceUpdateCompleted(task, recordCompletion: false);
    private static readonly Action<Task, object?> OnSurfaceUpdateCompletedCapped =
        static (task, state) => ((WindowsCompositedCapture)state!).OnSurfaceUpdateCompleted(task, recordCompletion: true);

    private readonly CompositionDrawingSurface _surface;
    private readonly D3D11CaptureDevice _device;
    private readonly NativeWebViewRenderStatisticsTracker _statistics;
    private readonly Action<string> _reportFailure;
    private readonly Action? _framePresented;
    private readonly Action _submitPresentationAction;
    private readonly Action _signalWakeAction;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _framesAvailable = new(0);

    private PixelSize _size;
    private IDirect3DDevice? _captureDevice;
    private D3D11CaptureDevice.SharedTexture? _texture;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private Task _worker = Task.CompletedTask;
    private ResizeRequest? _pendingResize;
    private D3D11CaptureDevice.SharedTexture? _pendingSubmitTexture;
    private Exception? _presentationError;
    private bool _pendingSubmitRecordCompletion;
    private bool _shutdownSubscribed;
    private volatile bool _stopped;
    private int _workerExited;
    private int _presentationState;
    private int _frameQueued;
    private int _wakeSignaled;
    private TimeSpan? _lastTimestamp;
    private int? _frameRateLimit;
    private long _presentationInterval;
    private long _surfaceSubmissionTimestamp;
    private long _surfaceCompletionTimestamp;
    private long _lastObservedCaptureTimestamp;
    private long _observedCaptureInterval;

    public WindowsCompositedCapture(
        PixelSize size,
        CompositionDrawingSurface surface,
        D3D11CaptureDevice device,
        NativeWebViewRenderStatisticsTracker statistics,
        Action<string> reportFailure,
        Action? framePresented = null)
    {
        _size = size;
        _surface = surface;
        _device = device;
        _statistics = statistics;
        _reportFailure = reportFailure;
        _framePresented = framePresented;
        _submitPresentationAction = SubmitPresentationOnUiThread;
        _signalWakeAction = SignalWake;
    }

    public async Task StartAsync(WindowsVisual visual, ICompositionGpuInterop interop, CancellationToken cancellationToken)
    {
        _captureDevice = _device.CreateCaptureDevice();
        var texture = await CreateAndImportTextureAsync(_size, interop, cancellationToken);
        if (_stopped)
        {
            await texture.DisposeAsync();
            return;
        }

        _texture = texture;
        _item = GraphicsCaptureItem.CreateFromVisual(visual);
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_captureDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized,
            BufferCount, new SizeInt32(_size.Width, _size.Height));
        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = false;
        TrySetCaptureInterval(_session, MinimumCaptureInterval);
        Dispatcher.UIThread.ShutdownStarted += OnDispatcherShutdownStarted;
        _shutdownSubscribed = true;
        _item.Closed += OnCaptureClosed;
        _pool.FrameArrived += OnFrameArrived;
        _worker = Task.Run(ProcessFramesAsync);
        _session.StartCapture();
    }

    internal async Task<bool> ResizeAsync(PixelSize newSize, ICompositionGpuInterop interop, CancellationToken cancellationToken)
    {
        if (_pool is null || _captureDevice is null || _stopped || Volatile.Read(ref _workerExited) != 0)
            return false;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        D3D11CaptureDevice.SharedTexture newTexture;
        try
        {
            // Pre-create and import the new shared texture while the existing capture continues presenting.
            newTexture = await CreateAndImportTextureAsync(newSize, interop, linked.Token);
        }
        catch (OperationCanceledException) when (_stopped && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (_stopped || Volatile.Read(ref _workerExited) != 0)
        {
            await newTexture.DisposeAsync();
            return false;
        }

        var request = new ResizeRequest(newSize, newTexture);
        if (Interlocked.Exchange(ref _pendingResize, request) is { } previous)
            previous.Completion.TrySetCanceled();
        SignalWake();

        // Guard against the worker exiting between the check above and publishing _pendingResize.
        if (Volatile.Read(ref _workerExited) != 0 &&
            ReferenceEquals(Interlocked.CompareExchange(ref _pendingResize, null, request), request))
        {
            await newTexture.DisposeAsync();
            return false;
        }

        var handedOff = false;
        try
        {
            var oldTexture = await request.Completion.Task.WaitAsync(linked.Token);
            handedOff = true;
            await oldTexture.DisposeAsync();
            return true;
        }
        catch (OperationCanceledException) when (_stopped && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (!handedOff)
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _pendingResize, null, request), request))
                {
                    await newTexture.DisposeAsync();
                }
                else
                {
                    try
                    {
                        var oldTexture = await request.Completion.Task;
                        await oldTexture.DisposeAsync();
                    }
                    catch (Exception)
                    {
                        await newTexture.DisposeAsync();
                    }
                }
            }
        }
    }

    internal void Stop()
    {
        _stopped = true;
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal void SetFrameRateLimit(int? framesPerSecond)
    {
        if (_frameRateLimit == framesPerSecond || _stopped)
            return;

        _frameRateLimit = framesPerSecond;
        // A minimum capture interval can skip an extra display refresh when its periods nearly coincide.
        // Keep capture responsive and pace the surface submissions against the requested interval.
        var interval = framesPerSecond is { } limit ? (TimeSpan.TicksPerSecond + limit - 1) / limit : 0;
        if (Interlocked.Exchange(ref _presentationInterval, interval) != interval)
            SignalWake();
    }

    private async Task<D3D11CaptureDevice.SharedTexture> CreateAndImportTextureAsync(
        PixelSize size, ICompositionGpuInterop interop, CancellationToken cancellationToken)
    {
        var texture = _device.CreateSharedTexture(size, interop);
        try
        {
            await texture.Image.ImportCompleted.WaitAsync(cancellationToken);
            return texture;
        }
        catch
        {
            await texture.DisposeAsync();
            throw;
        }
    }

    private static unsafe bool TrySetCaptureInterval(GraphicsCaptureSession session, long interval)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            return false;

        // IGraphicsCaptureSession5 exposes MinUpdateInterval without raising the project's Windows SDK floor.
        var nativeSession = ((IWinRTObject)session).NativeObject;
        var result = Marshal.QueryInterface(nativeSession.ThisPtr, in GraphicsCaptureSession5, out var versionedSession);
        GC.KeepAlive(nativeSession);
        if (result != 0)
            return false;

        try
        {
            // IInspectable occupies slots 0–5, followed by the property getter and setter.
            var setInterval = (delegate* unmanaged[Stdcall]<nint, long, int>)(*(nint**)versionedSession)[7];
            return setInterval(versionedSession, interval) == 0;
        }
        finally
        {
            Marshal.Release(versionedSession);
        }
    }

    private void SignalWake()
    {
        if (Interlocked.Exchange(ref _wakeSignaled, 1) == 0)
            _framesAvailable.Release();
    }

    private void OnDispatcherShutdownStarted(object? sender, EventArgs args)
    {
        // Unblock worker teardown if a posted UI submission is dropped when the dispatcher shuts down.
        if (Interlocked.Exchange(ref _pendingSubmitTexture, null) is not null)
            CompletePresentation(error: null);
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_stopped)
            return;

        _statistics.MarkCompositedCaptureNotification();
        if (Interlocked.Exchange(ref _frameQueued, 1) == 0)
            SignalWake();
    }

    private void OnCaptureClosed(GraphicsCaptureItem sender, object args) => NotifyFailure("The browser capture session closed.");

    private void NotifyFailure(string message)
    {
        if (_stopped)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_stopped)
                _reportFailure(message);
        });
    }

    private async Task ProcessFramesAsync()
    {
        var cancellationToken = _stop.Token;
        PacingTimer? pacingTimer = null;
        Direct3D11CaptureFrame? pendingFrame = null;
        ResizeRequest? activeResize = null;
        Exception? workerError = null;
        var presentationInFlight = false;
        int wakeTimeout = Timeout.Infinite;
        long armedDeadline = 0;
        long nextSubmission = 0;
        long nextCaptureTime = 0;
        long lastSubmission = 0;
        long lastPresentation = 0;
        long lastInterval = 0;
        long submittedAt = 0;
        long submittedInterval = 0;
        var presentationDelayed = false;

        try
        {
            while (true)
            {
                var acquired = await _framesAvailable.WaitAsync(wakeTimeout, cancellationToken).ConfigureAwait(false);
                if (acquired)
                    Interlocked.Exchange(ref _wakeSignaled, 0);
                wakeTimeout = Timeout.Infinite;
                cancellationToken.ThrowIfCancellationRequested();

                if (Volatile.Read(ref _presentationState) == PresentationCompleted)
                {
                    presentationInFlight = false;
                    var error = _presentationError;
                    _presentationError = null;
                    Volatile.Write(ref _presentationState, PresentationIdle);
                    if (error is not null)
                        ExceptionDispatchInfo.Capture(error).Throw();

                    if (submittedInterval != 0)
                    {
                        var submittedPeriod = GetPeriod(submittedInterval);
                        var minimum = 3 * submittedPeriod / 4;
                        var pacingTolerance = Math.Min(submittedPeriod - minimum, MaximumPacingTolerance);
                        lastSubmission = Volatile.Read(ref _surfaceSubmissionTimestamp);
                        var completedAt = Volatile.Read(ref _surfaceCompletionTimestamp);
                        // Small delays at several stages can add up to a missed presentation interval.
                        var missedCadence = submittedInterval == lastInterval && lastPresentation != 0 &&
                            completedAt - lastPresentation >= submittedPeriod + submittedPeriod / 2;
                        lastPresentation = completedAt;
                        presentationDelayed = lastSubmission - submittedAt >= minimum ||
                            lastPresentation - lastSubmission >= submittedPeriod + pacingTolerance || missedCadence;
                        if (lastPresentation - submittedAt >= 2 * submittedPeriod)
                            nextSubmission = lastPresentation + submittedPeriod;
                    }
                    lastInterval = submittedInterval;
                }

                // If a resize is queued, let any in-flight presentation finish before recreating the pool and swapping the texture.
                activeResize ??= Interlocked.Exchange(ref _pendingResize, null);
                if (activeResize is not null)
                {
                    if (Interlocked.Exchange(ref _frameQueued, 0) != 0)
                        DrainFrames(ref pendingFrame, isCapped: false, waitingForDeadline: false);

                    if (presentationInFlight)
                        continue;

                    pendingFrame?.Dispose();
                    pendingFrame = null;
                    _lastTimestamp = null;
                    armedDeadline = 0;

                    // Recreate the pool before swapping ownership so a failure leaves the previous texture owned by _texture.
                    _pool!.Recreate(_captureDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized,
                        BufferCount, new SizeInt32(activeResize.NewSize.Width, activeResize.NewSize.Height));
                    var oldTexture = _texture!;
                    _texture = activeResize.Texture;
                    _size = activeResize.NewSize;
                    var completedResize = activeResize;
                    activeResize = null;
                    completedResize.Completion.TrySetResult(oldTexture);
                    continue;
                }

                var interval = Volatile.Read(ref _presentationInterval);
                var period = GetPeriod(interval);
                var minimumSpacing = 3 * period / 4;
                var tolerance = Math.Min(period - minimumSpacing, MaximumPacingTolerance);
                var nearCaptureRate = _observedCaptureInterval >= interval - interval / 3;
                // At high rates there is little time to queue the next compositor update.
                // Leave that time when capture is close to the cap and the pipeline is on schedule.
                var followCaptureCadence = interval <= MaximumCapturePacedInterval && nearCaptureRate && !presentationDelayed;
                var deadline = 0L;
                if (interval != 0 && interval == lastInterval)
                {
                    var scheduled = nearCaptureRate ? nextSubmission - tolerance : nextSubmission;
                    // When on schedule, pace against the prior submission so normal render-loop wait
                    // (~1 VSync) doesn't push e.g. a 30 FPS cap down to 20 FPS. After a stall or missed
                    // cadence, space from the previous completion instead.
                    var spacingStart = presentationDelayed ? lastPresentation : lastSubmission;
                    deadline = Math.Max(scheduled, spacingStart + minimumSpacing);
                }
                var now = interval != 0 ? Stopwatch.GetTimestamp() : 0;
                if (Interlocked.Exchange(ref _frameQueued, 0) != 0)
                    DrainFrames(ref pendingFrame, interval != 0, deadline > now);

                if (interval == 0 && lastInterval != 0)
                {
                    _lastObservedCaptureTimestamp = 0;
                    _observedCaptureInterval = 0;
                }

                if (interval == 0 && pacingTimer is not null)
                {
                    pacingTimer.Dispose();
                    pacingTimer = null;
                    armedDeadline = 0;
                }

                // Keep draining while Avalonia holds the texture. Only the latest captured buffer
                // stays checked out and no second copy starts until the update completes.
                if (pendingFrame is null || presentationInFlight)
                    continue;

                if (interval != 0)
                {
                    now = Stopwatch.GetTimestamp();
                    // When capture closely matches the limit, its timestamps define the frame
                    // cadence without inheriting delays from dispatching preceding frames.
                    if (interval == lastInterval && followCaptureCadence &&
                        _observedCaptureInterval >= interval - interval / 16 &&
                        pendingFrame.SystemRelativeTime.Ticks >= nextCaptureTime - interval / 24)
                        deadline = 0;
                }

                if (deadline > now)
                {
                    // Frame arrivals also wake the worker during the wait. Replace the held frame to keep a
                    // pool buffer available, and copy into the shared texture only at the submission deadline.
                    pacingTimer ??= new PacingTimer(_signalWakeAction);
                    if (pacingTimer.TakeElapsedSignal())
                        armedDeadline = 0;
                    var remaining = Stopwatch.GetElapsedTime(now, deadline).Ticks;
                    if (armedDeadline != deadline)
                    {
                        if (pacingTimer.TrySchedule(remaining))
                            armedDeadline = deadline;
                        else
                            wakeTimeout = (int)((remaining + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond);
                    }
                    continue;
                }

                var frame = pendingFrame;
                pendingFrame = null;
                submittedAt = interval != 0 ? Stopwatch.GetTimestamp() : 0;
                var copied = false;
                var frameTimestamp = default(TimeSpan);
                try
                {
                    copied = TryCopyFrame(frame, _texture!, out frameTimestamp);
                }
                finally
                {
                    frame.Dispose();
                    if (!copied)
                        _statistics.MarkCompositedDroppedFrames(1);
                }
                if (!copied)
                    continue;

                if (interval != 0)
                {
                    // Maintain cadence across small delays without catching up in a burst after a stall.
                    var scheduledAt = interval == lastInterval ? nextSubmission : submittedAt;
                    nextSubmission = Math.Max(scheduledAt + period, submittedAt + minimumSpacing);
                    var capturedAt = frameTimestamp.Ticks;
                    var scheduledCapture = interval == lastInterval ? nextCaptureTime : capturedAt;
                    nextCaptureTime = Math.Max(scheduledCapture + interval, capturedAt + interval - interval / 4);
                }

                submittedInterval = interval;
                _pendingSubmitRecordCompletion = interval != 0;
                Volatile.Write(ref _presentationState, PresentationRunning);
                Interlocked.Exchange(ref _pendingSubmitTexture, _texture);
                presentationInFlight = true;
                Dispatcher.UIThread.Post(_submitPresentationAction, DispatcherPriority.Render);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            workerError = ex;
            NotifyFailure(ex.Message);
        }
        finally
        {
            Volatile.Write(ref _workerExited, 1);
            pendingFrame?.Dispose();
            pacingTimer?.Dispose();
            AbortResize(activeResize, workerError);
            AbortResize(Interlocked.Exchange(ref _pendingResize, null), workerError);

            // Wait for any in-flight presentation so Avalonia finishes consuming the shared texture before disposal.
            while (Volatile.Read(ref _presentationState) == PresentationRunning)
            {
                await _framesAvailable.WaitAsync().ConfigureAwait(false);
                Interlocked.Exchange(ref _wakeSignaled, 0);
            }
            if (Volatile.Read(ref _presentationState) == PresentationCompleted)
            {
                var error = _presentationError;
                _presentationError = null;
                Volatile.Write(ref _presentationState, PresentationIdle);
                if (error is not null)
                    NotifyFailure(error.Message);
            }
        }
    }

    private static void AbortResize(ResizeRequest? request, Exception? error)
    {
        if (request is null)
            return;

        if (error is not null)
            request.Completion.TrySetException(error);
        else
            request.Completion.TrySetCanceled();
    }

    private static long GetPeriod(long interval) => interval * Stopwatch.Frequency / TimeSpan.TicksPerSecond;

    private void DrainFrames(ref Direct3D11CaptureFrame? pendingFrame, bool isCapped, bool waitingForDeadline)
    {
        var paced = isCapped && (waitingForDeadline || pendingFrame is not null);
        var replaced = 0;
        for (var i = 0; i < BufferCount && _pool!.TryGetNextFrame() is { } frame; i++)
        {
            if (isCapped)
                ObserveCaptureInterval(frame.SystemRelativeTime.Ticks);
            var previous = pendingFrame;
            pendingFrame = frame;
            if (previous is not null)
            {
                previous.Dispose();
                replaced++;
            }
        }
        if (replaced != 0)
        {
            if (paced)
                _statistics.MarkCompositedThrottledFrames(replaced);
            else
                _statistics.MarkCompositedDroppedFrames(replaced);
        }
    }

    private void ObserveCaptureInterval(long timestamp)
    {
        if (timestamp <= _lastObservedCaptureTimestamp)
            return;

        var previous = _lastObservedCaptureTimestamp;
        _lastObservedCaptureTimestamp = timestamp;
        if (previous == 0)
            return;

        var sample = timestamp - previous;
        if (_observedCaptureInterval == 0)
            _observedCaptureInterval = sample;
        else
        {
            // Smooth capture jitter and bound the influence of gaps with no new content.
            var boundedSample = Math.Min(sample, _observedCaptureInterval * 4);
            _observedCaptureInterval += (boundedSample - _observedCaptureInterval) / 8;
        }
    }

    private bool TryCopyFrame(Direct3D11CaptureFrame frame, D3D11CaptureDevice.SharedTexture destination, out TimeSpan timestamp)
    {
        var contentSize = frame.ContentSize;
        timestamp = frame.SystemRelativeTime;
        if (contentSize.Width != _size.Width || contentSize.Height != _size.Height || timestamp == _lastTimestamp)
            return false;

        if (!_device.CopyFrame(frame.Surface, destination))
            return false;
        _lastTimestamp = timestamp;
        return true;
    }

    private void SubmitPresentationOnUiThread()
    {
        var texture = Interlocked.Exchange(ref _pendingSubmitTexture, null);
        if (texture is null)
            return;

        var recordCompletion = _pendingSubmitRecordCompletion;
        if (_stopped)
        {
            _statistics.MarkCompositedDroppedFrames(1);
            CompletePresentation(error: null);
            return;
        }

        // The compositor consumes the shared texture before the producer can reuse it.
        if (recordCompletion)
            Volatile.Write(ref _surfaceSubmissionTimestamp, Stopwatch.GetTimestamp());

        Task updateTask;
        try
        {
            updateTask = texture.UpdateSurfaceAsync(_surface);
        }
        catch (Exception ex)
        {
            _statistics.MarkCompositedDroppedFrames(1);
            CompletePresentation(ex);
            return;
        }

        if (updateTask.IsCompleted)
        {
            OnSurfaceUpdateCompleted(updateTask, recordCompletion);
            return;
        }

        _ = updateTask.ContinueWith(
            recordCompletion ? OnSurfaceUpdateCompletedCapped : OnSurfaceUpdateCompletedUncapped,
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void OnSurfaceUpdateCompleted(Task updateTask, bool recordCompletion)
    {
        if (updateTask.IsFaulted)
        {
            _statistics.MarkCompositedDroppedFrames(1);
            CompletePresentation(updateTask.Exception?.GetBaseException() ?? new InvalidOperationException("Surface update failed."));
            return;
        }

        if (updateTask.IsCanceled)
        {
            _statistics.MarkCompositedDroppedFrames(1);
            CompletePresentation(new TaskCanceledException(updateTask));
            return;
        }

        if (recordCompletion)
            Volatile.Write(ref _surfaceCompletionTimestamp, Stopwatch.GetTimestamp());
        _statistics.MarkCompositedFrame();
        if (_framePresented is not null)
        {
            if (Dispatcher.UIThread.CheckAccess())
                _framePresented();
            else
                Dispatcher.UIThread.Post(_framePresented, DispatcherPriority.Render);
        }
        CompletePresentation(error: null);
    }

    private void CompletePresentation(Exception? error)
    {
        _presentationError = error;
        Volatile.Write(ref _presentationState, PresentationCompleted);
        SignalWake();
    }

    public async ValueTask DisposeAsync()
    {
        _stopped = true;
        using var stop = _stop;
        using var captureDevice = _captureDevice as IDisposable;
        try
        {
            using var pool = _pool;
            using var session = _session;
            if (_item is not null)
                _item.Closed -= OnCaptureClosed;
            if (pool is not null)
                pool.FrameArrived -= OnFrameArrived;
            stop.Cancel();
            await _worker;
        }
        finally
        {
            if (_shutdownSubscribed)
            {
                _shutdownSubscribed = false;
                Dispatcher.UIThread.ShutdownStarted -= OnDispatcherShutdownStarted;
            }

            var texture = _texture;
            _texture = null;
            if (texture is not null)
                await texture.DisposeAsync();
        }
    }

    private sealed class ResizeRequest(PixelSize newSize, D3D11CaptureDevice.SharedTexture texture)
    {
        public PixelSize NewSize { get; } = newSize;
        public D3D11CaptureDevice.SharedTexture Texture { get; } = texture;
        public TaskCompletionSource<D3D11CaptureDevice.SharedTexture> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PacingTimer : WaitHandle
    {
        private const uint CreateWaitableTimerHighResolution = 2;
        private const uint TimerModifyState = 2;
        private const uint Synchronize = 0x00100000;
        private readonly Action _wake;
        private readonly RegisteredWaitHandle? _registration;
        private int _elapsed;

        public PacingTimer(Action wake)
        {
            _wake = wake;
            // A high-resolution timer avoids rounding a 30 FPS interval to the next system tick.
            SafeWaitHandle = CreateWaitableTimerExW(0, null, CreateWaitableTimerHighResolution, TimerModifyState | Synchronize);
            if (!SafeWaitHandle.IsInvalid)
            {
                _registration = ThreadPool.UnsafeRegisterWaitForSingleObject(this,
                    static (state, _) => ((PacingTimer)state!).OnElapsed(), this, Timeout.Infinite, executeOnlyOnce: false);
            }
        }

        private void OnElapsed()
        {
            Volatile.Write(ref _elapsed, 1);
            _wake();
        }

        public bool TakeElapsedSignal() => Interlocked.Exchange(ref _elapsed, 0) != 0;

        public bool TrySchedule(long ticks)
        {
            // Negative due times are relative and use the same 100 ns units as TimeSpan.
            var dueTime = -ticks;
            return _registration is not null && SetWaitableTimer(SafeWaitHandle, in dueTime, 0, 0, 0, false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _registration?.Unregister(null);
            base.Dispose(disposing);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint desiredAccess);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWaitableTimer(
            SafeWaitHandle timer, in long dueTime, int period, nint completionRoutine, nint completionArgument, [MarshalAs(UnmanagedType.Bool)] bool resume);
    }
}
#endif
