#if WINDOWS
using System.Diagnostics;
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

internal sealed class WindowsCompositedCapture(
    PixelSize size,
    CompositionDrawingSurface surface,
    D3D11CaptureDevice device,
    NativeWebViewRenderStatisticsTracker statistics,
    Action<string> reportFailure,
    Action? framePresented = null) : IAsyncDisposable
{
    private const int BufferCount = 2;
    private const long MinimumCaptureInterval = 8 * TimeSpan.TicksPerMillisecond;
    private const long PacingTolerance = 4 * TimeSpan.TicksPerMillisecond;
    private const long MaximumCapturePacedInterval = 2 * MinimumCaptureInterval + PacingTolerance;
    private static readonly long MaximumPacingTolerance = PacingTolerance * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
    private static readonly Guid GraphicsCaptureSession5 = new("67c0ea62-1f85-5061-925a-239be0ac09cb");

    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _framesAvailable = new(0);
    private IDirect3DDevice? _captureDevice;
    private D3D11CaptureDevice.SharedTexture? _texture;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private Task _worker = Task.CompletedTask;
    private int _frameQueued;
    private TimeSpan? _lastTimestamp;
    private int? _frameRateLimit;
    private long _presentationInterval;
    private long _surfaceSubmissionTimestamp;
    private long _surfaceCompletionTimestamp;
    private long _lastObservedCaptureTimestamp;
    private long _observedCaptureInterval;

    public async Task StartAsync(WindowsVisual visual, ICompositionGpuInterop interop, CancellationToken cancellationToken)
    {
        _captureDevice = device.CreateCaptureDevice();
        _texture = device.CreateSharedTexture(size, interop);
        await _texture.Image.ImportCompleted.WaitAsync(cancellationToken);
        if (_stop.IsCancellationRequested)
            return;

        _item = GraphicsCaptureItem.CreateFromVisual(visual);
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_captureDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized,
            BufferCount, new SizeInt32(size.Width, size.Height));
        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = false;
        TrySetCaptureInterval(_session, MinimumCaptureInterval);
        _item.Closed += OnCaptureClosed;
        _pool.FrameArrived += OnFrameArrived;
        _worker = Task.Run(ProcessFramesAsync);
        _session.StartCapture();
    }

    internal void Stop() => _stop.Cancel();

    internal void SetFrameRateLimit(int? framesPerSecond)
    {
        if (_frameRateLimit == framesPerSecond)
            return;

        _frameRateLimit = framesPerSecond;
        // A minimum capture interval can skip an extra display refresh when its periods nearly coincide.
        // Keep capture responsive and pace the surface submissions against the requested interval.
        var interval = framesPerSecond is { } limit ? (TimeSpan.TicksPerSecond + limit - 1) / limit : 0;
        if (Interlocked.Exchange(ref _presentationInterval, interval) != interval && _framesAvailable.CurrentCount == 0)
            _framesAvailable.Release();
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

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_stop.IsCancellationRequested)
            return;

        statistics.MarkCompositedCaptureNotification();
        if (Interlocked.Exchange(ref _frameQueued, 1) == 0)
            _framesAvailable.Release();
    }

    private void OnCaptureClosed(GraphicsCaptureItem sender, object args) => NotifyFailure("The browser capture session closed.");

    private void NotifyFailure(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_stop.IsCancellationRequested)
                reportFailure(message);
        });
    }

    private async Task ProcessFramesAsync()
    {
        var cancellationToken = _stop.Token;
        Func<Task> present = () => PresentAsync(recordCompletion: false);
        Func<Task> presentCapped = () => PresentAsync(recordCompletion: true);
        PacingTimer? pacingTimer = null;
        Direct3D11CaptureFrame? pendingFrame = null;
        Task? presentation = null;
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
                await _framesAvailable.WaitAsync(wakeTimeout, cancellationToken).ConfigureAwait(false);
                wakeTimeout = Timeout.Infinite;
                cancellationToken.ThrowIfCancellationRequested();

                if (presentation is { IsCompleted: true } completed)
                {
                    presentation = null;
                    await ObservePresentationAsync(completed).ConfigureAwait(false);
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
                    var spacingStart = followCaptureCadence ? lastSubmission : lastPresentation;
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
                // stays checked out and no second copy can start until the update completes.
                if (pendingFrame is null || presentation is not null)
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
                    // pool buffer available, but copy into the shared texture only at the submission deadline.
                    pacingTimer ??= new PacingTimer(_framesAvailable);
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
                try
                {
                    copied = TryCopyFrame(frame);
                }
                finally
                {
                    frame.Dispose();
                    if (!copied)
                        statistics.MarkCompositedDroppedFrames(1);
                }
                if (!copied)
                    continue;

                if (interval != 0)
                {
                    // Maintain cadence across small delays without catching up in a burst after a stall.
                    var scheduledAt = interval == lastInterval ? nextSubmission : submittedAt;
                    nextSubmission = Math.Max(scheduledAt + period, submittedAt + minimumSpacing);
                    var capturedAt = _lastTimestamp.GetValueOrDefault().Ticks;
                    var scheduledCapture = interval == lastInterval ? nextCaptureTime : capturedAt;
                    nextCaptureTime = Math.Max(scheduledCapture + interval, capturedAt + interval - interval / 4);
                }
                submittedInterval = interval;
                presentation = Dispatcher.UIThread.InvokeAsync(interval == 0 ? present : presentCapped, DispatcherPriority.Render);
                _ = presentation.ContinueWith(static (_, state) =>
                {
                    ((SemaphoreSlim)state!).Release();
                }, _framesAvailable, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            NotifyFailure(ex.Message);
        }
        finally
        {
            pendingFrame?.Dispose();
            pacingTimer?.Dispose();
            if (presentation is not null)
            {
                try
                {
                    await ObservePresentationAsync(presentation).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    NotifyFailure(ex.Message);
                }
            }
        }
    }

    private static long GetPeriod(long interval) => interval * Stopwatch.Frequency / TimeSpan.TicksPerSecond;

    private async Task ObservePresentationAsync(Task presentation)
    {
        try
        {
            await presentation.ConfigureAwait(false);
        }
        catch
        {
            statistics.MarkCompositedDroppedFrames(1);
            throw;
        }
    }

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
                statistics.MarkCompositedThrottledFrames(replaced);
            else
                statistics.MarkCompositedDroppedFrames(replaced);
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

    private bool TryCopyFrame(Direct3D11CaptureFrame frame)
    {
        var contentSize = frame.ContentSize;
        var timestamp = frame.SystemRelativeTime;
        if (contentSize.Width != size.Width || contentSize.Height != size.Height || timestamp == _lastTimestamp)
            return false;

        if (!device.CopyFrame(frame.Surface, _texture!))
            return false;
        _lastTimestamp = timestamp;
        return true;
    }

    private async Task PresentAsync(bool recordCompletion)
    {
        if (_stop.IsCancellationRequested)
        {
            statistics.MarkCompositedDroppedFrames(1);
            return;
        }

        // The compositor consumes the shared texture before the producer can reuse it.
        if (recordCompletion)
            Volatile.Write(ref _surfaceSubmissionTimestamp, Stopwatch.GetTimestamp());
        await _texture!.UpdateSurfaceAsync(surface).ConfigureAwait(!recordCompletion);
        if (recordCompletion)
            Volatile.Write(ref _surfaceCompletionTimestamp, Stopwatch.GetTimestamp());
        statistics.MarkCompositedFrame();
        if (framePresented is not null)
        {
            if (Dispatcher.UIThread.CheckAccess())
                framePresented();
            else
                await Dispatcher.UIThread.InvokeAsync(framePresented, DispatcherPriority.Render).GetTask().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var stop = _stop;
        using var captureDevice = _captureDevice as IDisposable;
        try
        {
            using var pool = _pool;
            using var session = _session;
            stop.Cancel();
            await _worker;
            if (_item is not null)
                _item.Closed -= OnCaptureClosed;
            if (pool is not null)
                pool.FrameArrived -= OnFrameArrived;
        }
        finally
        {
            if (_texture is not null)
                await _texture.DisposeAsync();
        }
    }

    private sealed class PacingTimer : WaitHandle
    {
        private const uint CreateWaitableTimerHighResolution = 2;
        private const uint TimerModifyState = 2;
        private const uint Synchronize = 0x00100000;
        private readonly SemaphoreSlim _wake;
        private readonly RegisteredWaitHandle? _registration;
        private int _elapsed;

        public PacingTimer(SemaphoreSlim wake)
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
            _wake.Release();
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
