using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using NativeWebView.Core;
using NativeWebView.Interop;

namespace NativeWebView.Platform.Windows;

public sealed partial class WindowsNativeWebViewBackend
    : INativeWebViewBackend,
      INativeWebViewFrameSource,
      INativeWebViewPlatformHandleProvider,
      INativeWebViewInstanceConfigurationTarget,
      INativeWebViewNativeControlAttachment,
      INativeWebViewTabNavigation,
      INativeWebViewFaviconProvider,
      INativeWebViewSnapshotProvider,
      INativeWebViewStatusTextProvider,
      INativeWebViewZoomFactorProvider,
      INativeWebViewContextMenuBackend,
      INativeWebViewNavigationSourceBackend
{
    private const string ContextMenuCaptureScript = """
        (() => {
            if (globalThis.__nativeWebViewContextTargetInitialized) return;
            globalThis.__nativeWebViewContextTargetInitialized = true;
            document.addEventListener('contextmenu', event => {
                const path = typeof event.composedPath === 'function' ? event.composedPath() : [];
                const candidate = path.find(element => element instanceof HTMLInputElement ||
                    element instanceof HTMLTextAreaElement ||
                    element instanceof HTMLElement && element.isContentEditable) ?? event.target;
                globalThis.__nativeWebViewContextTarget = candidate instanceof HTMLInputElement ||
                    candidate instanceof HTMLTextAreaElement ||
                    candidate instanceof HTMLElement && candidate.isContentEditable ? candidate : null;
            }, true);
        })();
        """;
    private const int EInvalidArgHResult = unchecked((int)0x80070057);
    private const string ClosedDownloadMessage = "The WebView2 controller closed before the download started.";
    private const string DownloadDestinationExistsMessage = "The download destination already exists.";
    private const string DownloadDestinationExistsCode = "download-destination-exists";
    private const int MaxLegacyPathLength = 259;
    private static readonly TimeSpan DownloadStartingGracePeriod = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TransientReparentNavigationSuppressionWindow = TimeSpan.FromMilliseconds(750);
    internal const string ControllerOptionsFallbackOriginalExceptionDataKey =
        "NativeWebView.Windows.ControllerOptionsFallbackOriginalException";
    private static readonly TimeSpan[] ControllerCreationRetryDelays =
    [
        TimeSpan.FromMilliseconds(150),
        TimeSpan.FromMilliseconds(350),
        TimeSpan.FromMilliseconds(750),
    ];
    private static readonly NativePlatformHandle PlaceholderPlatformHandle = new(0x1001, "HWND");
    private static readonly NativePlatformHandle PlaceholderViewHandle = new(0x1002, "ICoreWebView2");
    private static readonly NativePlatformHandle PlaceholderControllerHandle = new(0x1003, "ICoreWebView2Controller");
    private static readonly Lock WindowClassGate = new();
    private static readonly Win32.WndProc ChildWindowProcDelegate = ChildWindowProc;

    private static ushort _childWindowClassAtom;

    private readonly SemaphoreSlim _runtimeGate = new(1, 1);
    private readonly SemaphoreSlim _programmaticDownloadGate = new(1, 1);
    private readonly List<Uri> _history = [];
    private readonly INativeWebViewCommandManager _commandManager = NativeWebViewBackendSupport.NoopCommandManagerInstance;
    private readonly INativeWebViewCookieManager _cookieManager = NativeWebViewBackendSupport.NoopCookieManagerInstance;
    private readonly NativeWebViewDownloadManager _downloadManager;
    private readonly DownloadTracker _downloadTracker = new();
    private readonly HashSet<CoreWebView2Frame> _frames = [];
    private readonly RuntimeNavigationReplayState _navigationReplayState = new();
    private readonly ContextMenuIconStreamStore _contextMenuIconStreams = new();
    private readonly List<NativeWebViewContextMenuItem> _cachedContextMenuDescriptors = [];
    private readonly List<CoreWebView2ContextMenuItem> _cachedContextMenuItems = [];
    private readonly Dictionary<CoreWebView2ContextMenuItem, string> _cachedContextMenuCommandIds = [];

    private TaskCompletionSource<bool> _attachmentTcs = CreatePendingAttachmentSource();
    private NativeWebViewInstanceConfiguration _instanceConfiguration = new();

    private CoreWebView2Environment? _environment;
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _coreWebView;
    private CancellationTokenSource? _controllerLifetime;
    private CompositionAttachment? _compositionAttachment;
    private NativeWebViewEnvironmentOptions? _preparedEnvironmentOptions;
    private NativeWebViewControllerOptions? _preparedControllerOptions;

    private Uri? _currentUrl;
    private Uri? _pendingScriptNavigation;
    private long _documentVersion;
    private bool _documentVersionAdvancedBySourceChange;
    private InitialDocumentLoad? _initialDocumentLoad;

    private GCHandle _selfHandle;
    private nint _parentWindowHandle;
    private nint _childWindowHandle;
    private nint _parkingWindowHandle;
    private nint _viewComHandle;
    private nint _controllerComHandle;
    private int _lastAttachedWidth = 1;
    private int _lastAttachedHeight = 1;

    private int _historyIndex = -1;

    private bool _isStubInitialized;
    private bool _hasInitializedRuntime;
    private bool _isRuntimeInitialized;
    private bool _tabDocumentReady;
    private Uri? _tabRequestedUri;
    private ulong? _tabDocumentNavigationId;
    private bool _coreInitializedRaised;
    private bool _runtimeInitializationRequested;
    private bool _disposed;
    private int _disposeState;

    private bool _canGoBack;
    private bool _canGoForward;
    private bool _isDevToolsEnabled;
    private bool _isContextMenuEnabled;
    private bool _isStatusBarEnabled;
    private bool _isZoomControlEnabled;

    private double _zoomFactor;
    private DateTimeOffset _suppressSameUrlNavigationUntilUtc;
    private HashSet<ulong>? _suppressedReparentNavigations;
    private string? _headerString;
    private string? _userAgentString;
    private int _snapshotGeneration;
    private string? _statusText;
    private NativeWebViewContextMenuTarget? _activeContextMenuTarget;

    public WindowsNativeWebViewBackend()
    {
        Platform = NativeWebViewPlatform.Windows;
        Features = WindowsPlatformFeatures.Instance;
        _downloadManager = new NativeWebViewDownloadManager(StartDownloadAsyncCore);
        _zoomFactor = 1.0;
        _isDevToolsEnabled = Features.Supports(NativeWebViewFeature.DevTools);
        _isContextMenuEnabled = Features.Supports(NativeWebViewFeature.ContextMenu);
        _isStatusBarEnabled = Features.Supports(NativeWebViewFeature.StatusBar);
        _isZoomControlEnabled = Features.Supports(NativeWebViewFeature.ZoomControl);
    }

    public NativeWebViewPlatform Platform { get; }

    public IWebViewPlatformFeatures Features { get; }

    public Uri? CurrentUrl => _currentUrl;

    // The backend remains initialized while switching its native controller.
    public bool IsInitialized => !_disposed && (Volatile.Read(ref _hasInitializedRuntime) || _isStubInitialized);

    public bool CanGoBack => _canGoBack;

    public bool CanGoForward => _canGoForward;

    public bool IsDevToolsEnabled
    {
        get => _isDevToolsEnabled;
        set
        {
            EnsureNotDisposed();
            _isDevToolsEnabled = value;
            ApplyRuntimeSettings();
        }
    }

    public bool IsContextMenuEnabled
    {
        get => _isContextMenuEnabled;
        set
        {
            EnsureNotDisposed();
            _isContextMenuEnabled = value;
            ApplyRuntimeSettings();
        }
    }

    public bool IsStatusBarEnabled
    {
        get => _isStatusBarEnabled;
        set
        {
            EnsureNotDisposed();
            _isStatusBarEnabled = value;
            ApplyRuntimeSettings();
        }
    }

    public bool IsZoomControlEnabled
    {
        get => _isZoomControlEnabled;
        set
        {
            EnsureNotDisposed();
            _isZoomControlEnabled = value;
            ApplyRuntimeSettings();
        }
    }

    public double ZoomFactor => _zoomFactor;

    public string? HeaderString => _headerString;

    public string? UserAgentString => _userAgentString;

    public string? StatusText => _statusText;

    public event EventHandler<CoreWebViewInitializedEventArgs>? CoreWebView2Initialized;

    public event EventHandler<NativeWebViewNavigationStartedEventArgs>? NavigationStarted;

    public event EventHandler<NativeWebViewNavigationCompletedEventArgs>? NavigationCompleted;

    public event EventHandler<NativeWebViewMessageReceivedEventArgs>? WebMessageReceived;

    public event EventHandler<NativeWebViewOpenDevToolsRequestedEventArgs>? OpenDevToolsRequested;

    public event EventHandler<NativeWebViewDestroyRequestedEventArgs>? DestroyRequested;

#pragma warning disable CS0067
    public event EventHandler<NativeWebViewRequestCustomChromeEventArgs>? RequestCustomChrome;

    public event EventHandler<NativeWebViewRequestParentWindowPositionEventArgs>? RequestParentWindowPosition;

    public event EventHandler<NativeWebViewBeginMoveDragEventArgs>? BeginMoveDrag;

    public event EventHandler<NativeWebViewBeginResizeDragEventArgs>? BeginResizeDrag;
#pragma warning restore CS0067

    public event EventHandler<NativeWebViewNewWindowRequestedEventArgs>? NewWindowRequested;

    public event EventHandler<NativeWebViewResourceRequestedEventArgs>? WebResourceRequested;

    public event EventHandler<NativeWebViewContextMenuRequestedEventArgs>? ContextMenuRequested;

    public event EventHandler<NativeWebViewContextMenuCommandInvokedEventArgs>? ContextMenuCommandInvoked;

    public event EventHandler<NativeWebViewStatusTextChangedEventArgs>? StatusTextChanged;

    public event EventHandler<NativeWebViewZoomFactorChangedEventArgs>? ZoomFactorChanged;
    private event EventHandler<NativeWebViewTabFocusRequestedEventArgs>? TabFocusRequested;
    private event EventHandler? TabFocusReady;

    event EventHandler<NativeWebViewTabFocusRequestedEventArgs>? INativeWebViewTabNavigation.TabFocusRequested
    {
        add => TabFocusRequested += value;
        remove => TabFocusRequested -= value;
    }

    event EventHandler? INativeWebViewTabNavigation.TabFocusReady
    {
        add => TabFocusReady += value;
        remove => TabFocusReady -= value;
    }

    public event EventHandler<NativeWebViewNavigationHistoryChangedEventArgs>? NavigationHistoryChanged;

    private event EventHandler? NavigationSourceChanged;

    event EventHandler? INativeWebViewNavigationSourceBackend.NavigationSourceChanged
    {
        add => NavigationSourceChanged += value;
        remove => NavigationSourceChanged -= value;
    }

    public event EventHandler<CoreWebViewEnvironmentRequestedEventArgs>? CoreWebView2EnvironmentRequested;

    public event EventHandler<CoreWebViewControllerOptionsRequestedEventArgs>? CoreWebView2ControllerOptionsRequested;

    public event EventHandler<NativeWebViewFaviconChangedEventArgs>? FaviconChanged;

    public void ApplyInstanceConfiguration(NativeWebViewInstanceConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        NativeWebViewProxyPlatformSupportMatrix.ValidateNoProxy(Platform, configuration.EnvironmentOptions.Proxy);
        EnsureNotDisposed();

        _instanceConfiguration = configuration.Clone();

        if (!_coreInitializedRaised)
        {
            _preparedEnvironmentOptions = null;
            _preparedControllerOptions = null;
        }
    }

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.EmbeddedView, nameof(InitializeAsync));

        if (OperatingSystem.IsWindows())
        {
            _runtimeInitializationRequested = true;

            if (HasRuntimeAttachment)
            {
                await EnsureRuntimeInitializedAsync(cancellationToken).ConfigureAwait(true);
                return;
            }
        }

        EnsureStubInitialized();
    }

    public void Navigate(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        if (!Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out var uri))
        {
            throw new ArgumentException($"Invalid URL: {url}", nameof(url));
        }

        Navigate(uri);
    }

    public void Navigate(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.EmbeddedView, nameof(Navigate));

        if (OperatingSystem.IsWindows())
        {
            uri = NormalizeRuntimeNavigationUri(uri);
            if (uri.Scheme == "javascript")
            {
                NavigateScriptUrl(uri);
                return;
            }

            _pendingScriptNavigation = null;
        }

        if (ShouldUseRuntimePath())
        {
            _runtimeInitializationRequested = true;
            var navigation = SetPendingRuntimeNavigation(uri);
            if (navigation.IsRuntimeReady)
            {
                NavigateRuntimeIfCurrent(navigation);
            }
            else
            {
                _ = TryInitializeRuntimeInBackgroundAsync();
            }

            return;
        }

        if (OperatingSystem.IsWindows())
        {
            _currentUrl = uri;
            _ = _navigationReplayState.SetRequested(uri, isRuntimeReady: false);
            _runtimeInitializationRequested = true;
            return;
        }

        NavigateFallback(uri);
    }

    public void Reload()
    {
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.EmbeddedView, nameof(Reload));

        if (ShouldUseRuntimePath())
        {
            if (IsRuntimeReady())
            {
                CancelRendererReload();
                ReloadRuntime(_coreWebView!);
            }
            else if (_currentUrl is not null)
            {
                _ = SetPendingRuntimeNavigation(_currentUrl);
                _ = TryInitializeRuntimeInBackgroundAsync();
            }

            return;
        }

        if (_currentUrl is null)
        {
            return;
        }

        NavigationStarted?.Invoke(this, new NativeWebViewNavigationStartedEventArgs(_currentUrl, isRedirected: false));
        NavigationCompleted?.Invoke(this, new NativeWebViewNavigationCompletedEventArgs(_currentUrl, isSuccess: true, httpStatusCode: 200));
    }

    public void Stop()
    {
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.EmbeddedView, nameof(Stop));

        if (IsRuntimeReady())
        {
            _coreWebView!.Stop();
        }
    }

    public void GoBack()
    {
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.EmbeddedView, nameof(GoBack));

        if (ShouldUseRuntimePath())
        {
            if (IsRuntimeReady() && _coreWebView!.CanGoBack)
            {
                _coreWebView.GoBack();
            }

            return;
        }

        if (!CanGoBack)
        {
            return;
        }

        _historyIndex--;
        _currentUrl = _history[_historyIndex];
        UpdateHistorySnapshot(_historyIndex > 0, _historyIndex < _history.Count - 1);
        NavigationCompleted?.Invoke(this, new NativeWebViewNavigationCompletedEventArgs(_currentUrl, isSuccess: true, httpStatusCode: 200));
    }

    public void GoForward()
    {
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.EmbeddedView, nameof(GoForward));

        if (ShouldUseRuntimePath())
        {
            if (IsRuntimeReady() && _coreWebView!.CanGoForward)
            {
                _coreWebView.GoForward();
            }

            return;
        }

        if (!CanGoForward)
        {
            return;
        }

        _historyIndex++;
        _currentUrl = _history[_historyIndex];
        UpdateHistorySnapshot(_historyIndex > 0, _historyIndex < _history.Count - 1);
        NavigationCompleted?.Invoke(this, new NativeWebViewNavigationCompletedEventArgs(_currentUrl, isSuccess: true, httpStatusCode: 200));
    }

    public async Task<string?> ExecuteScriptAsync(string script, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.ScriptExecution, nameof(ExecuteScriptAsync));

        if (ShouldUseRuntimePath())
        {
            await EnsureRuntimeInitializedAsync(cancellationToken).ConfigureAwait(true);
            if (_coreWebView is not { } core || _rendererLifetime is not { } lifetime)
                return null;

            var rendererToken = lifetime.Token;
            using var scriptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, rendererToken);
            try
            {
                scriptCancellation.Token.ThrowIfCancellationRequested();
                var result = await core.ExecuteScriptAsync(script).WaitAsync(scriptCancellation.Token).ConfigureAwait(true);
                scriptCancellation.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (OperationCanceledException) when (rendererToken.IsCancellationRequested)
            {
                return null;
            }
        }

        EnsureStubInitialized();
        return "null";
    }

    public async Task<NativeWebViewFavicon?> GetFaviconAsync(
        NativeWebViewFaviconFormat format = NativeWebViewFaviconFormat.Original,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.Favicon, nameof(GetFaviconAsync));

        if (!ShouldUseRuntimePath())
        {
            return null;
        }

        await EnsureRuntimeInitializedAsync(cancellationToken).ConfigureAwait(true);
        var core = _coreWebView;
        if (core is null)
            return null;

        var faviconUri = TryCreateFaviconUri();

        if (format == NativeWebViewFaviconFormat.Original &&
            NativeWebViewFaviconSupport.IsSvgFaviconUri(faviconUri))
        {
            var svgFavicon = await NativeWebViewFaviconSupport.DownloadFaviconAsync(
                faviconUri,
                NativeWebViewFaviconFormat.Original,
                (_preparedEnvironmentOptions ?? _instanceConfiguration.EnvironmentOptions).Proxy?.NoProxy == true,
                cancellationToken).ConfigureAwait(true);
            if (svgFavicon is not null)
            {
                return svgFavicon;
            }
        }

        var resolvedFormat = format == NativeWebViewFaviconFormat.Original
            ? NativeWebViewFaviconFormat.Png
            : format;
        return ReferenceEquals(core, _coreWebView)
            ? await GetRuntimeFaviconAsync(core, faviconUri, resolvedFormat, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public NativeWebViewSnapshotCapture BeginCaptureSnapshot(CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsRuntimeReady())
            return NativeWebViewSnapshotCapture.FromResult(null);

        var completion = CaptureSnapshotAsync(cancellationToken);
        return new NativeWebViewSnapshotCapture(Task.CompletedTask, completion);
    }

    public async Task<NativeWebViewSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var coreWebView = _coreWebView;
        if (coreWebView is null || !_isRuntimeInitialized || _rendererLifetime is not { } lifetime)
            return null;

        using var captureCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        var generation = Volatile.Read(ref _snapshotGeneration);
        try
        {
            // WebView2 retains the managed stream while writing. Leave it open if the caller stops waiting.
            var stream = new MemoryStream();
            await coreWebView
                .CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream)
                .WaitAsync(captureCancellation.Token)
                .ConfigureAwait(true);
            captureCancellation.Token.ThrowIfCancellationRequested();
            if (!IsSnapshotCaptureCurrent(
                    _disposed,
                    generation,
                    Volatile.Read(ref _snapshotGeneration),
                    ReferenceEquals(coreWebView, _coreWebView)))
            {
                return null;
            }

            return stream.Length == 0 ? null : new NativeWebViewSnapshot(stream.ToArray());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsSnapshotCaptureCurrent(
        bool isDisposed,
        int captureGeneration,
        int currentGeneration,
        bool isSameWebView) =>
        !isDisposed && captureGeneration == currentGeneration && isSameWebView;

    public async Task PostWebMessageAsJsonAsync(string message, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.WebMessageChannel, nameof(PostWebMessageAsJsonAsync));
        var jsonMessage = NativeWebViewBackendSupport.NormalizeJsonMessagePayload(message);

        if (ShouldUseRuntimePath())
        {
            await EnsureRuntimeInitializedAsync(cancellationToken).ConfigureAwait(true);
            _coreWebView!.PostWebMessageAsJson(jsonMessage);
            return;
        }

        EnsureStubInitialized();
        WebMessageReceived?.Invoke(this, new NativeWebViewMessageReceivedEventArgs(message: null, json: jsonMessage));
    }

    public async Task PostWebMessageAsStringAsync(string message, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.WebMessageChannel, nameof(PostWebMessageAsStringAsync));

        if (ShouldUseRuntimePath())
        {
            await EnsureRuntimeInitializedAsync(cancellationToken).ConfigureAwait(true);
            _coreWebView!.PostWebMessageAsString(message);
            return;
        }

        EnsureStubInitialized();
        WebMessageReceived?.Invoke(this, new NativeWebViewMessageReceivedEventArgs(message, json: null));
    }

    public void OpenDevToolsWindow()
    {
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.DevTools, nameof(OpenDevToolsWindow));

        if (ShouldUseRuntimePath() && IsRuntimeReady() && _isDevToolsEnabled)
        {
            _coreWebView!.OpenDevToolsWindow();
        }

        OpenDevToolsRequested?.Invoke(this, new NativeWebViewOpenDevToolsRequestedEventArgs());
    }

    public async Task<NativeWebViewPrintResult> PrintAsync(
        NativeWebViewPrintSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotDisposed();

        if (!Features.Supports(NativeWebViewFeature.Printing))
        {
            return new NativeWebViewPrintResult(NativeWebViewPrintStatus.NotSupported);
        }

        if (ShouldUseRuntimePath())
        {
            if (_browserRecovery is null && _initialDocumentLoad is null)
                await EnsureRuntimeInitializedAsync(cancellationToken).ConfigureAwait(true);
            if (_browserRecovery is not null || _initialDocumentLoad is not null ||
                _coreWebView is not { } core || _rendererLifetime is not { } lifetime)
                return new NativeWebViewPrintResult(NativeWebViewPrintStatus.Failed, "The WebView2 document is unavailable for printing.");

            var rendererToken = lifetime.Token;
            using var printCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, rendererToken);
            var printToken = printCancellation.Token;
            try
            {
                printToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(settings?.OutputPath))
                {
                    var documentVersion = _documentVersion;
                    var fullPath = Path.GetFullPath(settings.OutputPath!);
                    var directory = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        // Raw Win32 hosts without a managed synchronization context must stay on the owning STA.
                        if (SynchronizationContext.Current is null)
                            Directory.CreateDirectory(directory);
                        else
                            await Task.Run(() => Directory.CreateDirectory(directory), printToken)
                                .WaitAsync(printToken).ConfigureAwait(true);
                    }

                    printToken.ThrowIfCancellationRequested();
                    var nativeSettings = CreatePrintSettings(settings);
                    printToken.ThrowIfCancellationRequested();
                    if (_documentVersion != documentVersion)
                        return new NativeWebViewPrintResult(NativeWebViewPrintStatus.Failed, "The WebView2 document changed before PDF export started.");
                    var printed = await core.PrintToPdfAsync(fullPath, nativeSettings)
                        .WaitAsync(printToken).ConfigureAwait(true);
                    printToken.ThrowIfCancellationRequested();
                    return printed
                        ? new NativeWebViewPrintResult(NativeWebViewPrintStatus.Success)
                        : new NativeWebViewPrintResult(NativeWebViewPrintStatus.Failed, $"Failed to write PDF to '{fullPath}'.");
                }

                var status = await core.PrintAsync(CreatePrintSettings(settings)).WaitAsync(printToken).ConfigureAwait(true);
                printToken.ThrowIfCancellationRequested();
                return status == CoreWebView2PrintStatus.Succeeded
                    ? new NativeWebViewPrintResult(NativeWebViewPrintStatus.Success)
                    : new NativeWebViewPrintResult(NativeWebViewPrintStatus.Failed, status.ToString());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (OperationCanceledException) when (rendererToken.IsCancellationRequested)
            {
                return new NativeWebViewPrintResult(NativeWebViewPrintStatus.Failed, "The WebView2 renderer stopped before printing completed.");
            }
            catch (Exception ex)
            {
                return new NativeWebViewPrintResult(NativeWebViewPrintStatus.Failed, ex.Message);
            }
        }

        EnsureStubInitialized();
        return new NativeWebViewPrintResult(NativeWebViewPrintStatus.Success);
    }

    public async Task<bool> ShowPrintUiAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotDisposed();

        if (!Features.Supports(NativeWebViewFeature.PrintUi))
        {
            return false;
        }

        if (ShouldUseRuntimePath())
        {
            await EnsureRuntimeInitializedAsync(cancellationToken).ConfigureAwait(true);

            try
            {
                _coreWebView!.ShowPrintUI();
                return true;
            }
            catch
            {
                return false;
            }
        }

        EnsureStubInitialized();
        return true;
    }

    public void SetZoomFactor(double zoomFactor)
    {
        EnsureNotDisposed();

        if (!NativeWebViewZoomFactor.IsValid(zoomFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(zoomFactor), zoomFactor, "Zoom factor must be finite and greater than zero.");
        }

        UpdateZoomFactor(zoomFactor);

        if (IsRuntimeReady())
        {
            _controller!.ZoomFactor = zoomFactor;
        }
    }

    public void SetUserAgent(string? userAgent)
    {
        EnsureNotDisposed();
        _userAgentString = userAgent;
        ApplyRuntimeSettings();
    }

    public void SetHeader(string? header)
    {
        EnsureNotDisposed();
        _headerString = header;
    }

    public bool TryGetCommandManager(out INativeWebViewCommandManager? commandManager)
    {
        EnsureNotDisposed();

        if (Features.Supports(NativeWebViewFeature.CommandManager))
        {
            commandManager = _commandManager;
            return true;
        }

        commandManager = null;
        return false;
    }

    public bool TryGetCookieManager(out INativeWebViewCookieManager? cookieManager)
    {
        EnsureNotDisposed();

        if (Features.Supports(NativeWebViewFeature.CookieManager))
        {
            cookieManager = _cookieManager;
            return true;
        }

        cookieManager = null;
        return false;
    }

    public bool TryGetDownloadManager(out INativeWebViewDownloadManager? downloadManager)
    {
        EnsureNotDisposed();

        if (Features.Supports(NativeWebViewFeature.Downloads))
        {
            downloadManager = _downloadManager;
            return true;
        }

        downloadManager = null;
        return false;
    }

    public void MoveFocus(NativeWebViewFocusMoveDirection direction)
    {
        EnsureNotDisposed();
        EnsureFeature(NativeWebViewFeature.EmbeddedView, nameof(MoveFocus));

        if (IsRuntimeReady())
            TryMoveRuntimeFocus(_controller!, direction, requireVisible: false);
    }

    bool INativeWebViewTabNavigation.IsTabFocusControllerReady
    {
        get
        {
#if WINDOWS
            if (_compositedPresenter is { } presenter && !presenter.InitialModeApplied.IsCompleted)
                return false;
#endif
            return IsRuntimeReady();
        }
    }

    bool INativeWebViewTabNavigation.TryMoveTabFocus(NativeWebViewFocusMoveDirection direction, bool waitForDocument) =>
        IsRuntimeReady() && CanMoveTabFocusIntoDocument && (!waitForDocument || _tabDocumentReady) &&
        TryMoveRuntimeFocus(_controller!, direction, requireVisible: true);

    private bool CanMoveTabFocusIntoDocument =>
        _rendererLifetime is not null && (_tabDocumentReady || (_tabRequestedUri is null && _tabDocumentNavigationId is null));

    private static bool TryMoveRuntimeFocus(CoreWebView2Controller controller, NativeWebViewFocusMoveDirection direction,
        bool requireVisible)
    {
        try
        {
            if (requireVisible && !controller.IsVisible)
                return false;

            controller.MoveFocus(direction switch
            {
                NativeWebViewFocusMoveDirection.Next => CoreWebView2MoveFocusReason.Next,
                NativeWebViewFocusMoveDirection.Previous => CoreWebView2MoveFocusReason.Previous,
                _ => CoreWebView2MoveFocusReason.Programmatic,
            });
            return true;
        }
        catch (Exception ex) when (IsClosedRuntimeException(ex))
        {
            // Native focus can reach a disconnected controller before the process-exit callback.
            return false;
        }
    }

    private void OnMoveFocusRequested(object? sender, CoreWebView2MoveFocusRequestedEventArgs args)
    {
        if (!ReferenceEquals(sender, _controller) || TabFocusRequested is not { } handler)
            return;

        var hostWindow = Win32.GetAncestor(_parentWindowHandle, Win32.RootAncestor);
        var nativeFocus = Win32.GetFocus();
        if (hostWindow == 0 || nativeFocus == 0 || Win32.GetAncestor(nativeFocus, Win32.RootAncestor) != hostWindow)
            return;

        var direction = args.Reason == CoreWebView2MoveFocusReason.Previous
            ? NativeWebViewFocusMoveDirection.Previous
            : NativeWebViewFocusMoveDirection.Next;
        var request = new NativeWebViewTabFocusRequestedEventArgs(direction);
        handler(this, request);
        if (!request.Handled)
            return;

        args.Handled = true;
        // Avalonia controls share the root HWND. Restore keyboard input if the browser still owns it.
        if (nativeFocus != hostWindow && Win32.GetFocus() == nativeFocus)
            Win32.SetFocus(hostWindow);
    }

    public bool SupportsRenderMode(NativeWebViewRenderMode renderMode)
    {
        return renderMode == NativeWebViewRenderMode.Embedded &&
            Features.Supports(NativeWebViewFeature.EmbeddedView);
    }

    public Task<NativeWebViewRenderFrame?> CaptureFrameAsync(
        NativeWebViewRenderMode renderMode,
        NativeWebViewRenderFrameRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(request);

        return Task.FromResult<NativeWebViewRenderFrame?>(null);
    }

    public bool TryGetPlatformHandle(out NativePlatformHandle handle)
    {
        handle = _childWindowHandle != IntPtr.Zero
            ? new NativePlatformHandle(_childWindowHandle, "HWND")
            : PlaceholderPlatformHandle;
        return true;
    }

    public bool TryGetViewHandle(out NativePlatformHandle handle)
    {
        handle = _viewComHandle != IntPtr.Zero
            ? new NativePlatformHandle(_viewComHandle, "ICoreWebView2")
            : PlaceholderViewHandle;
        return true;
    }

    public bool TryGetControllerHandle(out NativePlatformHandle handle)
    {
        handle = _controllerComHandle != IntPtr.Zero
            ? new NativePlatformHandle(_controllerComHandle, "ICoreWebView2Controller")
            : PlaceholderControllerHandle;
        return true;
    }

    public NativePlatformHandle AttachToNativeParent(NativePlatformHandle parentHandle)
    {
        EnsureNotDisposed();

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows native control attachment can only run on Windows.");
        }

        if (parentHandle.Handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Parent native handle is invalid.");
        }

        if (!string.Equals(parentHandle.HandleDescriptor, "HWND", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Windows native control attachment requires an HWND parent, but received '{parentHandle.HandleDescriptor}'.");
        }

        if (_compositionAttachment is not null && _childWindowHandle == 0)
            throw new InvalidOperationException("The Windows browser is already attached to a composition visual.");

        if (_childWindowHandle != IntPtr.Zero)
        {
            if (_parentWindowHandle == parentHandle.Handle)
            {
                ShowPreservedChildWindow();
                return new NativePlatformHandle(_childWindowHandle, "HWND");
            }

            ReparentPreservedChildWindow(parentHandle.Handle);
            return new NativePlatformHandle(_childWindowHandle, "HWND");
        }

        EnsureChildWindowClassRegistered();

        var instanceHandle = Win32.GetModuleHandle(null);
        var childHandle = Win32.CreateWindowEx(
            0,
            Win32.ChildWindowClassName,
            string.Empty,
            Win32.WindowStyles.WS_CHILD |
            Win32.WindowStyles.WS_VISIBLE |
            Win32.WindowStyles.WS_CLIPSIBLINGS |
            Win32.WindowStyles.WS_CLIPCHILDREN,
            0,
            0,
            1,
            1,
            parentHandle.Handle,
            IntPtr.Zero,
            instanceHandle,
            IntPtr.Zero);

        if (childHandle == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"Failed to create Windows child host window. Win32 error: {Marshal.GetLastWin32Error()}.");
        }

        _parentWindowHandle = parentHandle.Handle;
        _childWindowHandle = childHandle;
        _attachmentTcs.TrySetResult(true);

        if (_selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }

        _selfHandle = GCHandle.Alloc(this);
        Win32.SetWindowLongPtr(childHandle, Win32.WindowLongIndex.GWLP_USERDATA, GCHandle.ToIntPtr(_selfHandle));
        ResizeChildWindowToParent();
        UpdateControllerBounds();

        if (_runtimeInitializationRequested)
        {
            _ = TryInitializeRuntimeInBackgroundAsync();
        }

        return new NativePlatformHandle(childHandle, "HWND");
    }

    public void DetachFromNativeParent()
    {
        EnsureNotDisposed();
        DetachFromNativeParentCore(preserveRuntime: false);
    }

    // Used by the Windows GPU sample while the composition presenter is being qualified.
    [SupportedOSPlatform("windows")]
    internal async Task<CoreWebView2> InitializeCompositionAsync(
        nint parentWindow, object rootVisual, Size pixelSize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(rootVisual);
        ArgumentOutOfRangeException.ThrowIfZero(parentWindow);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelSize.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelSize.Height);
        if (HasRuntimeAttachment)
            throw new InvalidOperationException("The Windows browser is already attached to a host.");

        _compositionAttachment = new CompositionAttachment(parentWindow, rootVisual, pixelSize);
        _attachmentTcs.TrySetResult(true);
        await InitializeAsync(cancellationToken).ConfigureAwait(true);
        return _coreWebView!;
    }

    public void DetachFromNativeParent(bool preserveRuntime)
    {
        EnsureNotDisposed();
        DetachFromNativeParentCore(preserveRuntime);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        _disposed = true;
        _pendingScriptNavigation = null;
        _downloadManager.CloseDownloadStarter();
        _downloadTracker.ObserveAfterOwnerDisposal(_environment);
        try
        {
            DetachFromNativeParentCore(preserveRuntime: false);
        }
        catch
        {
            // Best-effort shutdown for native resources.
        }

        ReleaseComHandle(ref _viewComHandle);
        ReleaseComHandle(ref _controllerComHandle);

        ReleaseRuntimeEnvironment();
        _coreWebView = null;
        _controller = null;
        _preparedEnvironmentOptions = null;
        _preparedControllerOptions = null;
        _contextMenuIconStreams.Dispose();

        DestroyRequested?.Invoke(this, new NativeWebViewDestroyRequestedEventArgs("Disposed"));
    }

    private void DetachFromNativeParentCore(bool preserveRuntime)
    {
        if (preserveRuntime && _childWindowHandle != IntPtr.Zero)
        {
            HidePreservedChildWindow();
            _parentWindowHandle = IntPtr.Zero;
            _attachmentTcs = CreatePendingAttachmentSource();
            return;
        }

        try
        {
            try
            {
                SyncNavigationSnapshotFromRuntime();
            }
            finally
            {
                DestroyRuntimeController();
            }
        }
        finally
        {
            CancelBrowserRecovery();
            Volatile.Write(ref _hasInitializedRuntime, false);

            if (_childWindowHandle != IntPtr.Zero)
            {
                Win32.SetWindowLongPtr(_childWindowHandle, Win32.WindowLongIndex.GWLP_USERDATA, IntPtr.Zero);

                if (Win32.IsWindow(_childWindowHandle))
                {
                    Win32.DestroyWindow(_childWindowHandle);
                }
            }

            DestroyParkingWindow();

            if (_selfHandle.IsAllocated)
            {
                _selfHandle.Free();
            }

            _childWindowHandle = IntPtr.Zero;
            _parentWindowHandle = IntPtr.Zero;
            _attachmentTcs = CreatePendingAttachmentSource();
            ClearCompositionAttachment();
        }
    }

    private void ReparentPreservedChildWindow(nint parentWindowHandle)
    {
        if (_childWindowHandle == IntPtr.Zero)
        {
            return;
        }

        SuppressTransientSameUrlNavigation();
        _ = Win32.SetParent(_childWindowHandle, parentWindowHandle);

        _parentWindowHandle = parentWindowHandle;
        _attachmentTcs.TrySetResult(true);
        ShowPreservedChildWindow();
        ResizeChildWindowToParent();
        UpdateControllerBounds();
    }

    private void HidePreservedChildWindow()
    {
        SyncNavigationSnapshotFromRuntime();

        // Keep the child HWND parented while detached so WebView2 does not rebuild the page.
        var parkingWindowHandle = EnsureParkingWindow();
        if (parkingWindowHandle == IntPtr.Zero)
        {
            _ = Win32.ShowWindow(_childWindowHandle, Win32.ShowWindowCommand.Hide);
            return;
        }

        ResizeParkingWindow();
        _ = Win32.SetParent(_childWindowHandle, parkingWindowHandle);
        _ = Win32.SetWindowPos(
            _childWindowHandle,
            IntPtr.Zero,
            0,
            0,
            _lastAttachedWidth,
            _lastAttachedHeight,
            Win32.SetWindowPosFlags.NoZOrder | Win32.SetWindowPosFlags.NoActivate);
    }

    private void ShowPreservedChildWindow()
    {
        SuppressTransientSameUrlNavigation();
        _ = Win32.ShowWindow(_childWindowHandle, Win32.ShowWindowCommand.Show);
        ResizeChildWindowToParent();
        UpdateControllerBounds();
    }

    private nint EnsureParkingWindow()
    {
        if (_parkingWindowHandle != IntPtr.Zero && Win32.IsWindow(_parkingWindowHandle))
        {
            return _parkingWindowHandle;
        }

        _parkingWindowHandle = CreateParkingWindow(_lastAttachedWidth, _lastAttachedHeight);
        return _parkingWindowHandle;
    }

    private static nint CreateParkingWindow(int width, int height)
    {
        EnsureChildWindowClassRegistered();
        return Win32.CreateWindowEx(
            0,
            Win32.ChildWindowClassName,
            string.Empty,
            Win32.WindowStyles.WS_POPUP |
            Win32.WindowStyles.WS_CLIPSIBLINGS |
            Win32.WindowStyles.WS_CLIPCHILDREN,
            -32000,
            -32000,
            width,
            height,
            IntPtr.Zero,
            IntPtr.Zero,
            Win32.GetModuleHandle(null),
            IntPtr.Zero);
    }

    private void ResizeParkingWindow()
    {
        if (_parkingWindowHandle == IntPtr.Zero || !Win32.IsWindow(_parkingWindowHandle))
        {
            return;
        }

        _ = Win32.SetWindowPos(
            _parkingWindowHandle,
            IntPtr.Zero,
            -32000,
            -32000,
            _lastAttachedWidth,
            _lastAttachedHeight,
            Win32.SetWindowPosFlags.NoZOrder | Win32.SetWindowPosFlags.NoActivate);
    }

    private void DestroyParkingWindow()
    {
        if (_parkingWindowHandle == IntPtr.Zero)
        {
            return;
        }

        if (Win32.IsWindow(_parkingWindowHandle))
        {
            Win32.DestroyWindow(_parkingWindowHandle);
        }

        _parkingWindowHandle = IntPtr.Zero;
    }

    private void ResizeChildWindowToParent()
    {
        if (_childWindowHandle == IntPtr.Zero || _parentWindowHandle == IntPtr.Zero)
        {
            return;
        }

        if (!Win32.GetClientRect(_parentWindowHandle, out var rect))
        {
            return;
        }

        var width = Math.Max(1, rect.Right - rect.Left);
        var height = Math.Max(1, rect.Bottom - rect.Top);
        _lastAttachedWidth = width;
        _lastAttachedHeight = height;
        _ = Win32.SetWindowPos(
            _childWindowHandle,
            IntPtr.Zero,
            0,
            0,
            width,
            height,
            Win32.SetWindowPosFlags.NoZOrder | Win32.SetWindowPosFlags.NoActivate | Win32.SetWindowPosFlags.ShowWindow);
    }

    private static TaskCompletionSource<bool> CreatePendingAttachmentSource()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static IntPtr ChildWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        var userData = Win32.GetWindowLongPtr(hwnd, Win32.WindowLongIndex.GWLP_USERDATA);
        if (userData != IntPtr.Zero)
        {
            var handle = GCHandle.FromIntPtr(userData);
            if (handle.IsAllocated)
            {
                var target = handle.Target;
                if (target is WindowsNativeWebViewBackend backend)
                    return backend.ProcessChildWindowMessage(hwnd, message, wParam, lParam);
                if (target is DownloadTracker.RetainedController retained && retained.ProcessMessage(message, wParam))
                    return IntPtr.Zero;
            }
        }

        return Win32.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private IntPtr ProcessChildWindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (message)
            {
                // The Composited presenter applies its viewport after the resize settles.
                case Win32.WindowMessage.WM_SIZE when _compositionAttachment is null:
                    UpdateControllerBounds();
                    break;

                case Win32.WindowMessage.WM_SETFOCUS:
                    if (IsRuntimeReady())
                    {
                        _controller!.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
                    }

                    break;
            }
        }
        catch (Exception ex) when (IsClosedRuntimeException(ex))
        {
            // The browser can disconnect before WebView2 delivers the process-exit event.
        }

        return Win32.DefWindowProc(hwnd, message, wParam, lParam);
    }

    [SupportedOSPlatform("windows")]
    private async Task TryInitializeRuntimeInBackgroundAsync()
    {
        try
        {
            await EnsureRuntimeInitializedAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch
        {
            // Explicit InitializeAsync should surface failures. Background warmup is best effort.
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task EnsureRuntimeInitializedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

#if WINDOWS
        // Wait outside the runtime gate. The presenter needs it to select the initial controller.
        while (_compositedPresenter is { } presenter && !presenter.InitialModeApplied.IsCompleted)
            await presenter.InitialModeApplied.WaitAsync(cancellationToken).ConfigureAwait(true);
#endif
        if (IsRuntimeReady())
        {
            return;
        }

        await WaitForRuntimeMutationAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            EnsureNotDisposed();
            if (!IsRuntimeReady())
            {
                await WaitForAttachmentAsync(cancellationToken).ConfigureAwait(true);
                await InitializeAttachedRuntimeAsync(cancellationToken).ConfigureAwait(true);
            }
        }
        finally
        {
            _runtimeGate.Release();
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task InitializeAttachedRuntimeAsync(CancellationToken cancellationToken, bool reportInitializationFailure = true)
    {
        try
        {
            if (!await TryInitializeAttachedRuntimeAsync(cancellationToken, retryOnBrowserExit: true).ConfigureAwait(true))
                await TryInitializeAttachedRuntimeAsync(cancellationToken, retryOnBrowserExit: false).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            try
            {
                DestroyRuntimeController();
            }
            catch (Exception cleanupException)
            {
                ex.Data["NativeWebView.RuntimeInitializationCleanupException"] = cleanupException;
            }

            if (reportInitializationFailure)
                RaiseInitializedIfNeeded(success: false, initializationException: ex, nativeObject: null);
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task<bool> TryInitializeAttachedRuntimeAsync(CancellationToken cancellationToken, bool retryOnBrowserExit)
    {
        EnsureNotDisposed();
        EnsurePreparedInitializationOptions();
        cancellationToken.ThrowIfCancellationRequested();

        var environment = _environment;
        if (environment is null)
        {
            environment = await CreateRuntimeEnvironmentAsync(_preparedEnvironmentOptions!).ConfigureAwait(true);
            EnsureNotDisposed();
            ObserveRuntimeEnvironment(environment);
        }

        var composition = _compositionAttachment;
        var controllerParentWindow = composition?.ParentWindow ?? _childWindowHandle;
        if (controllerParentWindow == IntPtr.Zero)
            throw new InvalidOperationException("Cannot initialize WebView2 without an attached HWND.");

        _controller = await CreateRuntimeControllerAsync(environment, controllerParentWindow,
            _preparedControllerOptions, composition is not null, cancellationToken).ConfigureAwait(true);
        EnsureNotDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var core = _coreWebView = _controller.CoreWebView2;
        _controllerLifetime = new CancellationTokenSource();
        _rendererLifetime = new CancellationTokenSource();
        var startup = _browserStartup = new BrowserStartup(core.BrowserProcessId);
        using var initialization = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _controllerLifetime.Token);
        var initializationToken = initialization.Token;
        try
        {
            core.ProcessFailed += OnProcessFailed;
            if (_controller is CoreWebView2CompositionController compositionController && composition is not null)
            {
                compositionController.RootVisualTarget = composition.RootVisual;
                compositionController.ShouldDetectMonitorScaleChanges = false;
                compositionController.RasterizationScale = composition.RasterizationScale;
                compositionController.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
                compositionController.IsVisible = composition.InitiallyVisible;
            }

            await RegisterDocumentStartScriptsAsync(core, initializationToken).ConfigureAwait(true);
            initializationToken.ThrowIfCancellationRequested();
            EnsureNotDisposed();
            CaptureRuntimeHandles();
            AttachRuntimeEvents();
            ApplyRuntimeSettings();
            UpdateControllerBounds();
            SyncNavigationSnapshotFromRuntime(updatePendingNavigation: false);
            initializationToken.ThrowIfCancellationRequested();
            _browserProcessId = startup.ProcessId;
            _browserStartup = null;
            var pendingNavigation = PublishRuntimeReady();
            RunPendingScriptNavigation(core, environment);
            if (pendingNavigation.Uri is { } requested)
            {
                var originalSource = TryCreateUri(core.Source);
                if (!TabRequestMatches(requested, originalSource, UriComponents.AbsoluteUri & ~UriComponents.Fragment))
                    _initialDocumentLoad = new InitialDocumentLoad(originalSource);
                NavigateRuntimeIfCurrent(pendingNavigation);
            }

            Volatile.Write(ref _hasInitializedRuntime, true);
            RaiseInitializedIfNeeded(success: true, initializationException: null, nativeObject: core);
            NotifyTabFocusReady();
#if WINDOWS
            _compositedPresenter?.Update();
#endif
            return true;
        }
        catch (Exception ex) when (startup.HasExited)
        {
            // Cancellation can resume registration inside a WebView2 process-exit callback.
            await Task.Yield();
            try
            {
                DestroyRuntimeController(browserProcessExited: true);
                if (retryOnBrowserExit)
                    await WaitForBrowserExitAsync(startup.ProcessExited.Task, cancellationToken).ConfigureAwait(true);
            }
            finally
            {
                if (ReferenceEquals(environment, _environment))
                    ReleaseRuntimeEnvironment();
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (retryOnBrowserExit && !_disposed && ReferenceEquals(composition, _compositionAttachment) &&
                controllerParentWindow == (composition?.ParentWindow ?? _childWindowHandle))
                return false;

            throw new InvalidOperationException("The WebView2 browser process exited during initialization.", ex);
        }
        finally
        {
            _browserStartup = null;
        }
    }

    private async Task RegisterDocumentStartScriptsAsync(CoreWebView2 core, CancellationToken cancellationToken)
    {
        await RegisterAsync(ContextMenuCaptureScript).ConfigureAwait(true);
        if (_instanceConfiguration.DocumentStartScripts.Any(
                static script => script.FrameScope == NativeWebViewScriptFrameScope.MainFrame))
        {
            var id = await RegisterAsync(WindowsDocumentStartScriptSourceBuilder.MainFrameBootstrapSource).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("WebView2 did not register the main-frame script bootstrap.");
        }

        foreach (var script in _instanceConfiguration.DocumentStartScripts)
        {
            var id = await RegisterAsync(WindowsDocumentStartScriptSourceBuilder.Build(script)).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("WebView2 did not register a requested document-start script.");
        }

        Task<string> RegisterAsync(string source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return core.AddScriptToExecuteOnDocumentCreatedAsync(source).WaitAsync(cancellationToken);
        }
    }

    private async Task WaitForAttachmentAsync(CancellationToken cancellationToken)
    {
        if (HasRuntimeAttachment)
        {
            return;
        }

        if (!cancellationToken.CanBeCanceled)
        {
            await _attachmentTcs.Task.ConfigureAwait(true);
            return;
        }

        var cancellationSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
            cancellationSource);

        var completed = await Task.WhenAny(_attachmentTcs.Task, cancellationSource.Task).ConfigureAwait(true);
        if (completed == cancellationSource.Task)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        await _attachmentTcs.Task.ConfigureAwait(true);
    }

    private void EnsurePreparedInitializationOptions()
    {
        if (_preparedEnvironmentOptions is not null)
        {
            return;
        }

        var environmentOptions = new NativeWebViewEnvironmentOptions();
        var controllerOptions = new NativeWebViewControllerOptions();
        _instanceConfiguration.ApplyEnvironmentOptions(environmentOptions);
        _instanceConfiguration.ApplyControllerOptions(controllerOptions);

        if (Features.Supports(NativeWebViewFeature.EnvironmentOptions))
        {
            CoreWebView2EnvironmentRequested?.Invoke(this, new CoreWebViewEnvironmentRequestedEventArgs(environmentOptions));
        }

        if (Features.Supports(NativeWebViewFeature.ControllerOptions))
        {
            CoreWebView2ControllerOptionsRequested?.Invoke(this, new CoreWebViewControllerOptionsRequestedEventArgs(controllerOptions));
        }

        NativeWebViewProxyPlatformSupportMatrix.ValidateNoProxy(Platform, environmentOptions.Proxy);
        _preparedEnvironmentOptions = environmentOptions.Clone();
        _preparedControllerOptions = controllerOptions.Clone();
    }

    private void EnsureStubInitialized()
    {
        if (_isStubInitialized)
        {
            return;
        }

        EnsurePreparedInitializationOptions();
        _isStubInitialized = true;
        RaiseInitializedIfNeeded(success: true, initializationException: null, nativeObject: null);
    }

    private void RaiseInitializedIfNeeded(bool success, Exception? initializationException, object? nativeObject)
    {
        if (_coreInitializedRaised)
        {
            return;
        }

        _coreInitializedRaised = true;
        CoreWebView2Initialized?.Invoke(this, new CoreWebViewInitializedEventArgs(success, initializationException, nativeObject));
    }

    [SupportedOSPlatformGuard("windows")]
    private bool ShouldUseRuntimePath()
    {
        return OperatingSystem.IsWindows() && HasRuntimeAttachment;
    }

    private bool HasRuntimeAttachment => _childWindowHandle != IntPtr.Zero || _compositionAttachment is not null;

    private sealed record CompositionAttachment(nint ParentWindow, object RootVisual, Size PixelSize, double RasterizationScale = 1,
        bool InitiallyVisible = true);

    private void ClearCompositionAttachment()
    {
        _compositionAttachment = null;
#if WINDOWS
        DisposeCompositionVisual();
#endif
    }

    private bool IsRuntimeReady()
    {
        return IsRuntimeReady(
            Volatile.Read(ref _isRuntimeInitialized),
            _coreWebView is not null,
            _controller is not null);
    }

    internal static bool IsRuntimeReady(bool isRuntimeInitialized, bool hasCoreWebView, bool hasController) =>
        isRuntimeInitialized && hasCoreWebView && hasController;

    private PendingRuntimeNavigation SetPendingRuntimeNavigation(Uri uri)
    {
        _currentUrl = uri;
        var request = _navigationReplayState.SetRequested(uri, IsRuntimeReady());
        return new PendingRuntimeNavigation(request.Uri, request.Version, request.IsRuntimeReady);
    }

    [SupportedOSPlatform("windows")]
    private void NavigateScriptUrl(Uri uri)
    {
        _runtimeInitializationRequested = true;
        if (IsRuntimeReady())
        {
            NavigateCore(_coreWebView!, _environment, uri);
            return;
        }

        // Commands queued before attachment run once on the next ready controller.
        _pendingScriptNavigation = uri;
        if (ShouldUseRuntimePath())
            _ = TryInitializeRuntimeInBackgroundAsync();
    }

    private void RunPendingScriptNavigation(CoreWebView2 core, CoreWebView2Environment environment)
    {
        if (_pendingScriptNavigation is not { } uri)
            return;

        _pendingScriptNavigation = null;
        try
        {
            NavigateCore(core, environment, uri);
        }
        catch (Exception ex) when (ex is ArgumentException or COMException || IsClosedRuntimeException(ex))
        {
            Trace.TraceWarning("Could not run a queued WebView2 script navigation: {0}", ex.Message);
        }
    }

    private PendingRuntimeNavigation PublishRuntimeReady()
    {
        Volatile.Write(ref _isRuntimeInitialized, true);
        var request = _navigationReplayState.PublishRuntimeReady();
        return new PendingRuntimeNavigation(request.Uri, request.Version, request.IsRuntimeReady);
    }

    private void NavigateRuntimeIfCurrent(PendingRuntimeNavigation navigation)
    {
        var request = new RuntimeNavigationRequest(
            navigation.Uri,
            navigation.Version,
            navigation.IsRuntimeReady);
        if (!_navigationReplayState.IsCurrent(request, _disposed, IsRuntimeReady()))
            return;

        NavigateCore(request);
    }

    private void NavigateFallback(Uri uri)
    {
        EnsureStubInitialized();

        var started = new NativeWebViewNavigationStartedEventArgs(uri, isRedirected: false);
        NavigationStarted?.Invoke(this, started);
        if (started.Cancel)
        {
            return;
        }

        if (_historyIndex < _history.Count - 1)
        {
            _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        }

        _history.Add(uri);
        _historyIndex = _history.Count - 1;
        _currentUrl = uri;
        _navigationReplayState.TryUpdateReached(uri);
        UpdateHistorySnapshot(_historyIndex > 0, _historyIndex < _history.Count - 1);
        NavigationCompleted?.Invoke(this, new NativeWebViewNavigationCompletedEventArgs(uri, isSuccess: true, httpStatusCode: 200));
    }

    private void UpdateHistorySnapshot(bool canGoBack, bool canGoForward)
    {
        var changed = _canGoBack != canGoBack || _canGoForward != canGoForward;
        _canGoBack = canGoBack;
        _canGoForward = canGoForward;

        if (changed)
        {
            NavigationHistoryChanged?.Invoke(this, new NativeWebViewNavigationHistoryChangedEventArgs(_canGoBack, _canGoForward));
        }
    }

    private void NavigateCore(RuntimeNavigationRequest request)
    {
        if (_coreWebView is not { } core)
        {
            return;
        }

        // Record the request before WebView2 assigns a navigation ID. A replacement
        // can be requested from inside the first NavigationStarting callback. A fragment
        // change in the current document may have no navigation ID.
        var uri = request.Uri!;
        var pendingInitialLoad = _initialDocumentLoad;
        var hasFragment = uri.IsAbsoluteUri && uri.Fragment.Length != 0;
        var currentSource = !_tabDocumentReady || pendingInitialLoad is not null || hasFragment ? TryCreateUri(core.Source) : null;
        var matchesCurrentDocument = TabRequestMatches(uri, currentSource, UriComponents.AbsoluteUri & ~UriComponents.Fragment);
        var isFragmentNavigation = matchesCurrentDocument && (hasFragment || currentSource!.Fragment.Length != 0);
        var alreadyAtFragment = hasFragment && matchesCurrentDocument && TabRequestMatches(uri, currentSource);
        var selectsOriginalDocument = matchesCurrentDocument && pendingInitialLoad?.IsOriginalDocument(uri) == true;
        var waitForTabDocument = !_tabDocumentReady && !isFragmentNavigation;
        var previousRequest = _tabRequestedUri;
        var previousNavigationId = _tabDocumentNavigationId;
        if (waitForTabDocument)
        {
            _tabRequestedUri = uri;
            _tabDocumentNavigationId = null;
        }

        var initialLoad = isFragmentNavigation ? null : pendingInitialLoad;
        var previousInitialRequest = initialLoad?.RequestedUri;
        var previousInitialNavigation = initialLoad?.NavigationId;
        if (initialLoad is not null)
        {
            initialLoad.RequestedUri = uri;
            initialLoad.NavigationId = null;
        }

        var reload = _rendererReload;
        var previousReplacement = reload?.Replacement;
        var replacement = reload is null ? null : new RendererReplacement(uri);
        reload?.SetReplacement(replacement);
        try
        {
            NavigateCore(core, _environment, uri);
            if (alreadyAtFragment)
                _navigationReplayState.SettleSameDocumentRequestIfCurrent(request);
            if (selectsOriginalDocument && ReferenceEquals(_initialDocumentLoad, pendingInitialLoad))
                _initialDocumentLoad = null;
        }
        catch
        {
            if (waitForTabDocument && ReferenceEquals(_tabRequestedUri, uri))
            {
                _tabRequestedUri = previousRequest;
                _tabDocumentNavigationId = previousNavigationId;
            }
            if (initialLoad is not null && ReferenceEquals(initialLoad.RequestedUri, uri))
            {
                initialLoad.RequestedUri = previousInitialRequest;
                initialLoad.NavigationId = previousInitialNavigation;
            }
            if (reload is not null && ReferenceEquals(reload.Replacement, replacement))
                reload.SetReplacement(previousReplacement is { } previous ? new RendererReplacement(previous.Uri) : null);
            throw;
        }
    }

    private void NavigateCore(CoreWebView2 core, CoreWebView2Environment? environment, Uri uri)
    {
        var navigationTarget = uri.IsAbsoluteUri
            ? uri.AbsoluteUri
            : uri.ToString();

        if (!string.IsNullOrWhiteSpace(_headerString) &&
            environment is not null &&
            (uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            var request = environment.CreateWebResourceRequest(
                navigationTarget,
                "GET",
                null,
                _headerString);
            core.NavigateWithWebResourceRequest(request);
            return;
        }

        core.Navigate(navigationTarget);
    }

    private void ApplyRuntimeSettings()
    {
        if (_coreWebView is null || _controller is null)
        {
            return;
        }

        var settings = _coreWebView.Settings;
        settings.AreDevToolsEnabled = _isDevToolsEnabled;
        settings.AreDefaultContextMenusEnabled = _isContextMenuEnabled;
        settings.IsStatusBarEnabled = _isStatusBarEnabled;
        settings.IsZoomControlEnabled = _isZoomControlEnabled;
        settings.IsWebMessageEnabled = true;
        var policy = GetBrowserPolicy();
        settings.IsScriptEnabled = policy.JavaScript;
        settings.IsPasswordAutosaveEnabled = policy.PasswordAutosave;
        settings.IsGeneralAutofillEnabled = policy.GeneralAutofill;
        settings.UserAgent = NormalizeRuntimeUserAgent(_userAgentString);

        if (_zoomFactor > 0)
        {
            _controller.ZoomFactor = _zoomFactor;
        }
    }

    internal (bool JavaScript, bool PasswordAutosave, bool GeneralAutofill) GetBrowserPolicy()
    {
        var options = _preparedControllerOptions ?? _instanceConfiguration.ControllerOptions;
        return (options.IsJavaScriptEnabled, options.IsPasswordAutosaveEnabled && !options.IsInPrivateModeEnabled,
            options.IsGeneralAutofillEnabled);
    }

    internal static string NormalizeRuntimeUserAgent(string? userAgent)
    {
        return userAgent ?? string.Empty;
    }

    private void AttachRuntimeEvents()
    {
        if (_coreWebView is null || _controller is null)
        {
            return;
        }

        _coreWebView.NavigationStarting += OnNavigationStarting;
        _coreWebView.SourceChanged += OnSourceChanged;
        _coreWebView.ContentLoading += OnContentLoading;
        _coreWebView.DOMContentLoaded += OnDocumentLoaded;
        _coreWebView.NavigationCompleted += OnNavigationCompleted;
        _coreWebView.WebMessageReceived += OnWebMessageReceived;
        _coreWebView.HistoryChanged += OnHistoryChanged;
        _coreWebView.FaviconChanged += OnFaviconChanged;
        _coreWebView.StatusBarTextChanged += OnStatusBarTextChanged;
        _coreWebView.DownloadStarting += OnDownloadStarting;
        _coreWebView.NewWindowRequested += OnNewWindowRequested;
        _coreWebView.ContextMenuRequested += OnContextMenuRequested;
        _coreWebView.FrameCreated += OnFrameCreated;
        _coreWebView.WindowCloseRequested += OnWindowCloseRequested;
        _coreWebView.WebResourceRequested += OnWebResourceRequested;
        _coreWebView.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        _controller.ZoomFactorChanged += OnZoomFactorChanged;
        _controller.MoveFocusRequested += OnMoveFocusRequested;
        SetStatusText(_coreWebView.StatusBarText);
    }

    private void DetachRuntimeEvents(CoreWebView2? coreWebView, CoreWebView2Controller? controller)
    {
        if (coreWebView is not null)
        {
            coreWebView.ProcessFailed -= OnProcessFailed;
            coreWebView.NavigationStarting -= OnNavigationStarting;
            coreWebView.SourceChanged -= OnSourceChanged;
            coreWebView.ContentLoading -= OnContentLoading;
            coreWebView.DOMContentLoaded -= OnDocumentLoaded;
            coreWebView.NavigationCompleted -= OnNavigationCompleted;
            coreWebView.WebMessageReceived -= OnWebMessageReceived;
            coreWebView.HistoryChanged -= OnHistoryChanged;
            coreWebView.FaviconChanged -= OnFaviconChanged;
            coreWebView.StatusBarTextChanged -= OnStatusBarTextChanged;
            coreWebView.DownloadStarting -= OnDownloadStarting;
            coreWebView.NewWindowRequested -= OnNewWindowRequested;
            coreWebView.ContextMenuRequested -= OnContextMenuRequested;
            coreWebView.FrameCreated -= OnFrameCreated;
            coreWebView.WindowCloseRequested -= OnWindowCloseRequested;
            coreWebView.WebResourceRequested -= OnWebResourceRequested;

            try
            {
                coreWebView.RemoveWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            }
            catch
            {
                // Ignore teardown failures from optional filters.
            }
        }

        if (controller is not null)
        {
            controller.ZoomFactorChanged -= OnZoomFactorChanged;
            controller.MoveFocusRequested -= OnMoveFocusRequested;
        }

        foreach (var frame in _frames.ToArray())
            UntrackLiveFrame(frame);
    }

    private void DestroyRuntimeController(bool browserProcessExited = false)
    {
        Interlocked.Increment(ref _snapshotGeneration);
        Volatile.Write(ref _isRuntimeInitialized, false);
        _tabDocumentReady = false;
        _tabRequestedUri = null;
        _tabDocumentNavigationId = null;
        _initialDocumentLoad = null;
        _documentVersionAdvancedBySourceChange = false;
        _browserProcessId = 0;
        _suppressSameUrlNavigationUntilUtc = default;
        _suppressedReparentNavigations = null;
        _navigationReplayState.RuntimeDestroyed();
        var controller = _controller;
        var coreWebView = _coreWebView;
        using var lifetime = _controllerLifetime;
        _controllerLifetime = null;
        _controller = null;
        _coreWebView = null;
        _lastRendererReload = 0;
        EndRendererOperations();
        lifetime?.Cancel();
        if (_downloadTracker.ProgrammaticHost is { } programmatic)
            ReleaseProgrammaticDownloadHost(programmatic, keepDownloads: !browserProcessExited);
        if (controller is null && coreWebView is null)
        {
            return;
        }

        Exception? detachException = null;
        try
        {
            try
            {
                DetachRuntimeEvents(coreWebView, controller);
            }
            catch (Exception ex)
            {
                detachException = ex;
            }

            ReleaseComHandle(ref _viewComHandle);
            ReleaseComHandle(ref _controllerComHandle);

            if (controller is not null &&
                (browserProcessExited || coreWebView is null || detachException is not null ||
                 !_downloadTracker.TryRetainController(coreWebView, controller)))
            {
                try
                {
                    if (!browserProcessExited && coreWebView is not null)
                        _downloadTracker.CancelControllerDownloads(coreWebView);
                }
                finally
                {
                    try
                    {
                        controller.Close();
                    }
                    catch
                    {
                        // Best-effort shutdown.
                    }
                }
            }
        }
        finally
        {
            _frames.Clear();
            _activeContextMenuTarget = null;
            ClearCachedContextMenuItems();
            _contextMenuIconStreams.Reset();
            SetStatusText(null);
            UpdateHistorySnapshot(canGoBack: false, canGoForward: false);
        }

        if (detachException is not null && !browserProcessExited)
            throw detachException;
    }

    [SupportedOSPlatform("windows")]
    private void CaptureRuntimeHandles()
    {
        ReleaseComHandle(ref _viewComHandle);
        ReleaseComHandle(ref _controllerComHandle);

        if (_coreWebView is not null)
        {
            _viewComHandle = Marshal.GetIUnknownForObject(_coreWebView);
        }

        if (_controller is not null)
        {
            _controllerComHandle = Marshal.GetIUnknownForObject(_controller);
        }
    }

    private void UpdateControllerBounds()
    {
        if (_controller is null)
            return;

        if (_compositionAttachment is { } composition)
        {
            _controller.Bounds = new Rectangle(Point.Empty, composition.PixelSize);
            return;
        }

        if (_childWindowHandle == IntPtr.Zero)
        {
            return;
        }

        if (!Win32.GetClientRect(_childWindowHandle, out var rect))
        {
            return;
        }

        var width = Math.Max(1, rect.Right - rect.Left);
        var height = Math.Max(1, rect.Bottom - rect.Top);
        _controller.Bounds = new Rectangle(0, 0, width, height);
    }

    private void SyncNavigationSnapshotFromRuntime(bool updatePendingNavigation = true)
    {
        if (_coreWebView is null)
        {
            return;
        }

        _currentUrl = TryCreateUri(_coreWebView.Source) ?? _currentUrl;
        if (updatePendingNavigation)
            _navigationReplayState.TryUpdateReached(_currentUrl);
        UpdateHistorySnapshot(_coreWebView.CanGoBack, _coreWebView.CanGoForward);
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (_disposed || _coreWebView is not { } core || !ReferenceEquals(sender, core))
            return;

        var kind = e.ProcessFailedKind;
        if (!IsTerminalProcessFailure((int)kind))
            return;

        if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited && OperatingSystem.IsWindows())
            BeginBrowserRecovery(_browserStartup?.ProcessId ?? _browserProcessId, exitObserved: false);
        else if (kind == CoreWebView2ProcessFailedKind.RenderProcessExited && IsRuntimeReady())
            BeginRendererRecovery(core);
    }

    // Use the native enum value at this boundary without requiring consumers to reference WebView2.
    internal static bool IsTerminalProcessFailure(int kind) =>
        kind is (int)CoreWebView2ProcessFailedKind.BrowserProcessExited or (int)CoreWebView2ProcessFailedKind.RenderProcessExited;

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (sender is not CoreWebView2 core || !ReferenceEquals(core, _coreWebView))
            return;

        _activeContextMenuTarget = null;
        var uri = TryCreateUri(e.Uri);
        var replacement = _rendererReload?.Replacement;
        _navigationReplayState.TrackNavigationStarted(e.NavigationId, uri, e.IsRedirected);

        if (!_tabDocumentReady && !e.IsRedirected &&
            (_tabRequestedUri is not { IsAbsoluteUri: true } requested || TabRequestMatches(requested, uri)))
        {
            _tabRequestedUri = null;
            _tabDocumentNavigationId = e.NavigationId;
        }

        if (ShouldSuppressTransientSameUrlNavigation(core, uri, e))
        {
            e.Cancel = true;
            (_suppressedReparentNavigations ??= []).Add(e.NavigationId);
            ResolveRendererReplacement(replacement, uri);
            ResumeRendererReload(core, e.NavigationId);
            return;
        }

        var initialLoad = _initialDocumentLoad;
        if (initialLoad is not null && !e.IsRedirected &&
            (initialLoad.RequestedUri is not { IsAbsoluteUri: true } initialRequest || TabRequestMatches(initialRequest, uri)))
        {
            initialLoad.RequestedUri = null;
            initialLoad.NavigationId = e.NavigationId;
        }

        var forwarded = new NativeWebViewNavigationStartedEventArgs(uri, e.IsRedirected);
        NavigationStarted?.Invoke(this, forwarded);
        e.Cancel = forwarded.Cancel;
        if (e.Cancel)
        {
            if (initialLoad is not null && initialLoad.NavigationId == e.NavigationId)
                initialLoad.NavigationId = null;
            ResolveRendererReplacement(replacement, uri);
            ResumeRendererReload(core, e.NavigationId);
            return;
        }

        if (!e.IsRedirected)
            _documentVersionAdvancedBySourceChange = false;
        TrackRendererNavigation(e.NavigationId);
        ResolveRendererReplacement(replacement, uri);
    }

    private void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        if (sender is not CoreWebView2 core || !ReferenceEquals(core, _coreWebView))
            return;

        if (e.IsNewDocument)
        {
            // WebView2 can already print this document before it raises ContentLoading.
            _documentVersion++;
            _documentVersionAdvancedBySourceChange = true;
            if (_initialDocumentLoad is { HasCommittedDocument: false } initialLoad &&
                TryCreateUri(core.Source) is { } source && !initialLoad.IsOriginalDocument(source))
                initialLoad.HasCommittedDocument = true;
            return;
        }

        var uri = TryCreateUri(core.Source);
        if (uri is { IsAbsoluteUri: true } && _navigationReplayState.TryUpdateSameDocumentReached(uri, out var completedRequest))
        {
            UpdateCurrentNavigationSource(uri);
            // An explicit request can select the original document after a canceled startup.
            if (completedRequest && _initialDocumentLoad?.IsOriginalDocument(uri) == true)
                _initialDocumentLoad = null;
        }

        ResolveRendererReplacement(_rendererReload?.Replacement, uri);
        if (_tabRequestedUri is not { } requested || !TabRequestMatches(requested, uri))
            return;

        // Fragment navigation can change the URL without a new navigation ID.
        _tabRequestedUri = null;
        NotifyTabFocusReady();
    }

    private static bool TabRequestMatches(Uri requested, Uri? nativeUri, UriComponents components = UriComponents.AbsoluteUri) =>
        nativeUri is { IsAbsoluteUri: true } && requested.IsAbsoluteUri &&
        Uri.Compare(requested, nativeUri, components, UriFormat.SafeUnescaped, StringComparison.Ordinal) == 0;

    private void UpdateCurrentNavigationSource(Uri uri)
    {
        _currentUrl = uri;
        NavigationSourceChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnContentLoading(object? sender, CoreWebView2ContentLoadingEventArgs e)
    {
        if (sender is not CoreWebView2 core || !ReferenceEquals(core, _coreWebView))
            return;

        // A same-URL reload can commit a new document without a SourceChanged event.
        if (!_documentVersionAdvancedBySourceChange)
            _documentVersion++;
        _documentVersionAdvancedBySourceChange = false;
        if (_initialDocumentLoad is { } initialLoad && initialLoad.NavigationId == e.NavigationId)
            initialLoad.HasCommittedDocument = true;
        if (_rendererNavigationId == e.NavigationId)
            _rendererContentNavigationId = e.NavigationId;
        if (TryCreateUri(core.Source) is { IsAbsoluteUri: true } source &&
            _navigationReplayState.TryUpdateCommitted(e.NavigationId, source))
            UpdateCurrentNavigationSource(source);
    }

    private void OnDocumentLoaded(object? sender, CoreWebView2DOMContentLoadedEventArgs e)
    {
        if (!ReferenceEquals(sender, _coreWebView))
            return;

        if (_initialDocumentLoad?.NavigationId == e.NavigationId)
            _initialDocumentLoad = null;
        RestoreRendererOperations(e.NavigationId);
        if (_tabDocumentNavigationId == e.NavigationId)
            FinishTabNavigation(documentReady: true);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (sender is not CoreWebView2 core || !ReferenceEquals(core, _coreWebView))
            return;

        SyncNavigationSnapshotFromRuntime(updatePendingNavigation: false);
        _navigationReplayState.CompleteNavigation(e.NavigationId, _currentUrl);
        if (_initialDocumentLoad is { } initialLoad && initialLoad.NavigationId == e.NavigationId)
        {
            if (e.IsSuccess)
                _initialDocumentLoad = null;
            initialLoad.NavigationId = null;
        }
        if (_tabDocumentNavigationId == e.NavigationId)
            FinishTabNavigation(documentReady: e.IsSuccess);
        if (_suppressedReparentNavigations?.Remove(e.NavigationId) == true)
            return;

        var uri = _currentUrl ?? TryCreateUri(_coreWebView?.Source);
        if (e.IsSuccess && _rendererContentNavigationId == e.NavigationId)
            RestoreRendererOperations(e.NavigationId);
        else
            ResumeRendererReload(core, e.NavigationId);
        var statusCode = e.IsSuccess ? TryConvertHttpStatusCode(e.HttpStatusCode) : null;
        var error = e.IsSuccess ? null : e.WebErrorStatus.ToString();
        NavigationCompleted?.Invoke(this, new NativeWebViewNavigationCompletedEventArgs(uri, e.IsSuccess, statusCode, error));
    }

    private void FinishTabNavigation(bool documentReady)
    {
        _tabDocumentNavigationId = null;
        _tabDocumentReady = documentReady;
        NotifyTabFocusReady();
    }

    private void NotifyTabFocusReady()
    {
        if (IsRuntimeReady() && CanMoveTabFocusIntoDocument)
            TabFocusReady?.Invoke(this, EventArgs.Empty);
    }

    private void OnFaviconChanged(object? sender, object? e)
    {
        FaviconChanged?.Invoke(this, new NativeWebViewFaviconChangedEventArgs(TryCreateFaviconUri()));
    }

    private readonly record struct PendingRuntimeNavigation(
        Uri? Uri,
        int Version,
        bool IsRuntimeReady);

    private sealed class InitialDocumentLoad(Uri? originalSource)
    {
        public Uri? RequestedUri { get; set; }
        public ulong? NavigationId { get; set; }
        public bool HasCommittedDocument { get; set; }

        public bool IsOriginalDocument(Uri uri) => !HasCommittedDocument &&
            TabRequestMatches(uri, originalSource, UriComponents.AbsoluteUri & ~UriComponents.Fragment);
    }

    private void OnStatusBarTextChanged(object? sender, object e)
    {
        _ = sender;
        _ = e;
        SetStatusText(_coreWebView?.StatusBarText);
    }

    private void SetStatusText(string? statusText)
    {
        var normalized = NativeWebViewStatusTextNormalizer.Normalize(statusText);
        if (string.Equals(_statusText, normalized, StringComparison.Ordinal))
            return;

        _statusText = normalized;
        StatusTextChanged?.Invoke(this, new NativeWebViewStatusTextChangedEventArgs(normalized));
    }

    private void SuppressTransientSameUrlNavigation()
    {
        if (!IsRuntimeReady())
            return;

        // WebView2 can emit a same-URL navigation while a preserved HWND is reparented.
        // Treat that as native-host churn, not page navigation.
        _suppressSameUrlNavigationUntilUtc = DateTimeOffset.UtcNow.Add(TransientReparentNavigationSuppressionWindow);
    }

    private void ReloadRuntime(CoreWebView2 core)
    {
        _suppressSameUrlNavigationUntilUtc = default;
        core.Reload();
    }

    private bool ShouldSuppressTransientSameUrlNavigation(CoreWebView2 core, Uri? uri, CoreWebView2NavigationStartingEventArgs navigation)
    {
        // WebView2 marks host API navigations as user initiated, even without a user gesture.
        if (DateTimeOffset.UtcNow > _suppressSameUrlNavigationUntilUtc || uri is not { IsAbsoluteUri: true } ||
            navigation.IsRedirected || navigation.IsUserInitiated)
        {
            return false;
        }

        // The managed URL may already contain the next requested page.
        return TryCreateUri(core.Source) is { IsAbsoluteUri: true } source &&
            string.Equals(uri.AbsoluteUri, source.AbsoluteUri,
                uri.IsFile && source.IsFile ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? message = null;

        try
        {
            message = e.TryGetWebMessageAsString();
        }
        catch
        {
            // The payload was not a simple string message.
        }

        WebMessageReceived?.Invoke(this, new NativeWebViewMessageReceivedEventArgs(message, e.WebMessageAsJson));
    }

    private void OnHistoryChanged(object? sender, object e)
    {
        if (_coreWebView is null)
        {
            return;
        }

        UpdateHistorySnapshot(_coreWebView.CanGoBack, _coreWebView.CanGoForward);
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (sender is not CoreWebView2 core || _controllerLifetime is not { } lifetime)
            return;

        var isPageDownload = ReferenceEquals(core, _coreWebView);
        var host = _downloadTracker.ProgrammaticHost;
        if (!isPageDownload && !ReferenceEquals(core, host?.Core))
            return;

        var operation = e.DownloadOperation;
        if (operation is null)
        {
            e.Cancel = true;
            return;
        }

        var uri = TryCreateUri(operation.Uri);
        var isRetry = operation.InterruptReason != CoreWebView2DownloadInterruptReason.None;
        var pendingRequest = isRetry || isPageDownload ? null : host!.Pending?.ClaimAttachment(uri);
        if (!isPageDownload && !isRetry && pendingRequest is null)
        {
            e.Cancel = true;
            return;
        }

        var deferral = e.GetDeferral();
        var browserProcessId = isPageDownload ? _browserProcessId : host!.BrowserProcessId;
        var controllerToken = lifetime.Token;
        var synchronizationContext = SynchronizationContext.Current;
        if (synchronizationContext is not null)
        {
            synchronizationContext.Post(
                static async state =>
                {
                    var (backend, args, downloadOperation, nativeDeferral, downloadCore, processId, downloadUri, retry, request, token) =
                        ((WindowsNativeWebViewBackend, CoreWebView2DownloadStartingEventArgs, CoreWebView2DownloadOperation,
                            CoreWebView2Deferral, CoreWebView2, uint, Uri?, bool, PendingProgrammaticDownload?, CancellationToken))state!;
                    await backend.ProcessDownloadStartingAsync(args, downloadOperation, nativeDeferral, downloadCore, processId,
                        downloadUri, retry, request, token).ConfigureAwait(true);
                },
                (this, e, operation, deferral, core, browserProcessId, uri, isRetry, pendingRequest, controllerToken));
            return;
        }

        _ = ProcessDownloadStartingAsync(e, operation, deferral, core, browserProcessId, uri, isRetry, pendingRequest, controllerToken);
    }

    private async Task ProcessDownloadStartingAsync(
        CoreWebView2DownloadStartingEventArgs e,
        CoreWebView2DownloadOperation operation,
        CoreWebView2Deferral deferral,
        CoreWebView2 core,
        uint browserProcessId,
        Uri? downloadUri,
        bool isRetry,
        PendingProgrammaticDownload? pendingRequest,
        CancellationToken controllerToken)
    {
        DownloadTracker.Download? download = null;
        var callerToken = pendingRequest?.CancellationToken ?? CancellationToken.None;
        try
        {
            if (isRetry)
            {
                // Accepted downloads can retain their controller after the owning view closes.
                await _downloadTracker.HandleRetryAsync(operation, core, e).ConfigureAwait(true);
                return;
            }

            controllerToken.ThrowIfCancellationRequested();
            callerToken.ThrowIfCancellationRequested();
            using var destinationCancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken, controllerToken);
            var destinationToken = destinationCancellation.Token;
            var uri = downloadUri ?? _currentUrl ?? new Uri("about:blank", UriKind.Relative);
            var suggestedPath = e.ResultFilePath;
            var options = MergeDownloadOptions(
                pendingRequest?.Options,
                new NativeWebViewDownloadRequestOptions
            {
                SuggestedFileName = TryGetFileName(suggestedPath),
                DestinationPath = suggestedPath,
                MimeType = NormalizeEmpty(operation.MimeType),
                ContentDisposition = NormalizeEmpty(operation.ContentDisposition),
                TotalBytesToReceive = NormalizeTotalBytes(operation.TotalBytesToReceive),
            });

            download = new DownloadTracker.Download(_downloadTracker, operation, core, browserProcessId,
                _downloadManager, uri, options, destinationCancellation, out var starting);
            var item = download.Item;
            await _downloadManager.PrepareDownloadAsync(starting, destinationToken).ConfigureAwait(true);
            destinationToken.ThrowIfCancellationRequested();

            if (starting.Cancel || item.Snapshot.State == NativeWebViewDownloadState.Canceled || string.IsNullOrWhiteSpace(starting.DestinationPath))
            {
                e.Cancel = true;
                _downloadTracker.Release(download);
                if (item.Snapshot.State != NativeWebViewDownloadState.Canceled)
                    item.MarkCanceled("Download was canceled before a destination was selected.");
            }
            else
            {
                var nativePath = await download.PrepareNativeDestinationAsync(destinationToken).ConfigureAwait(true);
                destinationToken.ThrowIfCancellationRequested();
                if (nativePath is null)
                {
                    e.Cancel = true;
                    _downloadTracker.Release(download);
                    item.MarkFailed(DownloadDestinationExistsMessage, DownloadDestinationExistsCode);
                }
                else
                {
                    e.Handled = true;
                    e.ResultFilePath = nativePath;
                    _downloadTracker.Track(download);
                    destinationToken.ThrowIfCancellationRequested();
                    callerToken.ThrowIfCancellationRequested();
                    controllerToken.ThrowIfCancellationRequested();
                    if (pendingRequest is not null && !pendingRequest.TryCommit())
                        throw new OperationCanceledException(destinationToken);
                    item.MarkStarted();
                    download.EndDestinationSelection();
                    if (item.Snapshot.State != NativeWebViewDownloadState.Canceled)
                        _downloadTracker.UpdateState(operation);
                    if (item.Snapshot.State == NativeWebViewDownloadState.Canceled)
                    {
                        // DownloadStarted can cancel the item while WebView2 still owns this deferral.
                        e.Cancel = true;
                        _downloadTracker.Release(download);
                    }
                }
            }
            pendingRequest?.TrySetResult(item);
        }
        catch (Exception ex)
        {
            var closed = controllerToken.IsCancellationRequested || IsClosedRuntimeException(ex);
            if (download is not null)
                _downloadTracker.Release(download);
            try
            {
                e.Cancel = true;
            }
            catch (Exception cancelError) when (closed || IsClosedRuntimeException(cancelError))
            {
                // A disconnected controller can no longer accept the cancellation.
            }

            var unfinishedItem = download is { IsTerminal: false } ? download.Item : null;
            if (ex is OperationCanceledException && callerToken.IsCancellationRequested)
            {
                pendingRequest?.TrySetCanceled(callerToken);
                unfinishedItem?.MarkCanceled("Download was canceled before it started.");
            }
            else if (!closed && ex is OperationCanceledException && download?.Item.Snapshot.State == NativeWebViewDownloadState.Canceled)
            {
                pendingRequest?.TrySetResult(download.Item);
            }
            else
            {
                var failure = closed ? new InvalidOperationException(ClosedDownloadMessage, ex) : ex;
                pendingRequest?.TrySetException(failure);
                unfinishedItem?.MarkFailed(failure.Message, closed ? "controller-closed" : ex.GetType().Name);
            }
        }
        finally
        {
            download?.EndDestinationSelection();
            try
            {
                deferral.Complete();
            }
            catch (Exception ex) when (controllerToken.IsCancellationRequested || IsClosedRuntimeException(ex))
            {
                // The deferral belonged to the closed controller.
            }
        }
    }

    private void OnZoomFactorChanged(object? sender, object e)
    {
        if (_controller is not null)
        {
            UpdateZoomFactor(_controller.ZoomFactor);
        }
    }

    private void UpdateZoomFactor(double zoomFactor)
    {
        if (_disposed || !NativeWebViewZoomFactor.HasChanged(_zoomFactor, zoomFactor))
            return;

        _zoomFactor = zoomFactor;
        ZoomFactorChanged?.Invoke(this, new NativeWebViewZoomFactorChangedEventArgs(zoomFactor));
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var forwarded = new NativeWebViewNewWindowRequestedEventArgs(TryCreateUri(e.Uri));
        NewWindowRequested?.Invoke(this, forwarded);
        e.Handled = forwarded.Handled;
    }

    private void OnContextMenuRequested(object? sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        NativeWebViewContextMenuTarget? target = null;
        if (e.ContextMenuTarget.IsEditable)
        {
            var token = Guid.NewGuid().ToString("N");
            target = new NativeWebViewContextMenuTarget(
                token,
                isEditable: true,
                _currentUrl,
                TryCreateUri(e.ContextMenuTarget.PageUri),
                e.ContextMenuTarget.IsRequestedForMainFrame);
            _activeContextMenuTarget = target;
        }
        else
        {
            _activeContextMenuTarget = null;
        }

        var forwarded = new NativeWebViewContextMenuRequestedEventArgs(e.Location.X, e.Location.Y, target);
        ContextMenuRequested?.Invoke(this, forwarded);
        if (!forwarded.Handled && target is not null)
        {
            EnsureCachedContextMenuItems(forwarded.AdditionalItems);
            foreach (var item in _cachedContextMenuItems)
                e.MenuItems.Add(item);
        }
        e.Handled = forwarded.Handled;
    }

    private CoreWebView2ContextMenuItem CreateNativeContextMenuItem(
        NativeWebViewContextMenuItem descriptor)
    {
        if (_environment is null)
            throw new InvalidOperationException("The WebView2 environment is unavailable.");

        var kind = descriptor.Kind switch
        {
            NativeWebViewContextMenuItemKind.Command => CoreWebView2ContextMenuItemKind.Command,
            NativeWebViewContextMenuItemKind.Separator => CoreWebView2ContextMenuItemKind.Separator,
            NativeWebViewContextMenuItemKind.Submenu => CoreWebView2ContextMenuItemKind.Submenu,
            _ => throw new ArgumentOutOfRangeException(nameof(descriptor)),
        };
        var iconStream = _contextMenuIconStreams.Create(descriptor.Icon);
        var item = _environment.CreateContextMenuItem(descriptor.Label, iconStream, kind);
        item.IsEnabled = descriptor.IsEnabled;
        if (descriptor.Kind == NativeWebViewContextMenuItemKind.Command)
        {
            _cachedContextMenuCommandIds.Add(item, descriptor.Id);
            item.CustomItemSelected += OnCustomContextMenuItemSelected;
        }
        else if (descriptor.Kind == NativeWebViewContextMenuItemKind.Submenu)
        {
            foreach (var child in descriptor.Children)
                item.Children.Add(CreateNativeContextMenuItem(child));
        }

        return item;
    }

    private void EnsureCachedContextMenuItems(NativeWebViewContextMenuItemCollection descriptors)
    {
        if (ContextMenuDescriptorComparer.AreEquivalent(_cachedContextMenuDescriptors, descriptors))
            return;

        ClearCachedContextMenuItems();
        _contextMenuIconStreams.Reset();
        foreach (var descriptor in descriptors)
        {
            _cachedContextMenuDescriptors.Add(descriptor);
            _cachedContextMenuItems.Add(CreateNativeContextMenuItem(descriptor));
        }
    }

    private void ClearCachedContextMenuItems()
    {
        foreach (var item in _cachedContextMenuCommandIds.Keys)
            item.CustomItemSelected -= OnCustomContextMenuItemSelected;

        _cachedContextMenuCommandIds.Clear();
        _cachedContextMenuItems.Clear();
        _cachedContextMenuDescriptors.Clear();
    }

    private void OnCustomContextMenuItemSelected(object? sender, object e)
    {
        if (sender is not CoreWebView2ContextMenuItem item ||
            !_cachedContextMenuCommandIds.TryGetValue(item, out var commandId) ||
            _activeContextMenuTarget is not { } target)
        {
            return;
        }

        ContextMenuCommandInvoked?.Invoke(
            this,
            new NativeWebViewContextMenuCommandInvokedEventArgs(commandId, target));
    }

    public async Task<bool> InsertTextAtContextMenuTargetAsync(
        NativeWebViewContextMenuTarget target,
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotDisposed();
        if (!target.IsEditable ||
            !string.Equals(target.Token, _activeContextMenuTarget?.Token, StringComparison.Ordinal) ||
            _coreWebView is null)
        {
            return false;
        }

        _activeContextMenuTarget = null;
        var script = CreateContextMenuInsertionScript(text);
        if (target.IsMainFrame && await ExecuteContextMenuScriptAsync(_coreWebView, script).ConfigureAwait(true))
            return true;

        foreach (var frame in _frames.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await ExecuteContextMenuScriptAsync(frame, script).ConfigureAwait(true))
                return true;
        }

        return !target.IsMainFrame && await ExecuteContextMenuScriptAsync(_coreWebView, script).ConfigureAwait(true);
    }

    private static async Task<bool> ExecuteContextMenuScriptAsync(CoreWebView2 core, string script)
    {
        var result = await core.ExecuteScriptAsync(script).ConfigureAwait(true);
        return string.Equals(result, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> ExecuteContextMenuScriptAsync(CoreWebView2Frame frame, string script)
    {
        try
        {
            var result = await frame.ExecuteScriptAsync(script).ConfigureAwait(true);
            return string.Equals(result, "true", StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string CreateContextMenuInsertionScript(string text) => $$"""
        (() => {
            const target = globalThis.__nativeWebViewContextTarget;
            globalThis.__nativeWebViewContextTarget = null;
            if (!(target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement ||
                target instanceof HTMLElement && target.isContentEditable) || !target.isConnected) return false;
            const value = {{JsonSerializer.Serialize(text)}};
            target.focus();
            if (target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement) {
                const prototype = target instanceof HTMLInputElement ? HTMLInputElement.prototype : HTMLTextAreaElement.prototype;
                const valueSetter = Object.getOwnPropertyDescriptor(prototype, 'value')?.set;
                if (valueSetter) valueSetter.call(target, value); else target.value = value;
            } else {
                const selection = globalThis.getSelection?.();
                const range = selection?.rangeCount ? selection.getRangeAt(0) : document.createRange();
                if (!selection?.rangeCount || !target.contains(range.commonAncestorContainer))
                    range.selectNodeContents(target);
                range.deleteContents();
                const textNode = document.createTextNode(value);
                range.insertNode(textNode);
                range.setStartAfter(textNode);
                range.collapse(true);
                selection?.removeAllRanges();
                selection?.addRange(range);
            }
            target.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: value }));
            target.dispatchEvent(new Event('change', { bubbles: true }));
            return true;
        })();
        """;

    private void OnFrameCreated(object? sender, CoreWebView2FrameCreatedEventArgs e) => TrackFrame(e.Frame);

    private void OnChildFrameCreated(object? sender, CoreWebView2FrameCreatedEventArgs e) => TrackFrame(e.Frame);

    private void TrackFrame(CoreWebView2Frame frame)
    {
        if (!_frames.Add(frame))
            return;
        frame.FrameCreated += OnChildFrameCreated;
        frame.Destroyed += OnFrameDestroyed;
    }

    private void OnFrameDestroyed(object? sender, object e)
    {
        if (sender is CoreWebView2Frame frame)
            _frames.Remove(frame);
    }

    private void UntrackLiveFrame(CoreWebView2Frame frame)
    {
        frame.FrameCreated -= OnChildFrameCreated;
        frame.Destroyed -= OnFrameDestroyed;
        _frames.Remove(frame);
    }

    private void OnWindowCloseRequested(object? sender, object e)
    {
        DestroyRequested?.Invoke(this, new NativeWebViewDestroyRequestedEventArgs("WindowCloseRequested"));
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var forwarded = new NativeWebViewResourceRequestedEventArgs(TryCreateUri(e.Request.Uri), e.Request.Method);

        WebResourceRequested?.Invoke(this, forwarded);
        if (!forwarded.Handled || _environment is null)
        {
            return;
        }

        var responseBody = forwarded.ResponseBody ?? string.Empty;
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(responseBody));
        var headers = string.IsNullOrWhiteSpace(forwarded.ContentType)
            ? string.Empty
            : $"Content-Type: {forwarded.ContentType}";

        e.Response = _environment.CreateWebResourceResponse(
            stream,
            forwarded.StatusCode,
            "Handled",
            headers);
    }

    internal static bool RequiresRuntimeEnvironmentOptions(NativeWebViewEnvironmentOptions? options)
    {
        if (options is null)
        {
            return false;
        }

        var browserArguments = NativeWebViewWindowsProxyArgumentsBuilder.Merge(
            options.AdditionalBrowserArguments,
            options.Proxy);

        return !string.IsNullOrWhiteSpace(browserArguments) ||
            options.AllowSingleSignOnUsingOSPrimaryAccount ||
            !string.IsNullOrWhiteSpace(options.Language) ||
            !string.IsNullOrWhiteSpace(options.TargetCompatibleBrowserVersion);
    }

    internal static bool ShouldRetryEnvironmentCreationWithoutOptions(
        NativeWebViewEnvironmentOptions? options,
        Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return RequiresRuntimeEnvironmentOptions(options) &&
            NativeWebViewProxyConfigurationResolver.Resolve(options?.Proxy) is null &&
            !NativeWebViewWindowsProxyArgumentsBuilder.HasProxySwitches(options?.AdditionalBrowserArguments) &&
            IsTransientEnvironmentCreationFailure(exception);
    }

    internal static bool IsTransientEnvironmentCreationFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception is ArgumentException ||
            exception is COMException { HResult: EInvalidArgHResult };
    }

    private static async Task<CoreWebView2Environment> CreateRuntimeEnvironmentAsync(NativeWebViewEnvironmentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var browserExecutableFolder = NormalizePath(options.BrowserExecutableFolder);
        var userDataFolder = NormalizePath(options.UserDataFolder);

        if (!RequiresRuntimeEnvironmentOptions(options))
        {
            return await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: browserExecutableFolder,
                    userDataFolder: userDataFolder,
                    options: null)
                .ConfigureAwait(true);
        }

        try
        {
            return await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: browserExecutableFolder,
                    userDataFolder: userDataFolder,
                    options: CreateRuntimeEnvironmentOptions(options))
                .ConfigureAwait(true);
        }
        catch (Exception ex) when (ShouldRetryEnvironmentCreationWithoutOptions(options, ex))
        {
            return await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: browserExecutableFolder,
                    userDataFolder: userDataFolder,
                    options: null)
                .ConfigureAwait(true);
        }
    }

    private static CoreWebView2EnvironmentOptions CreateRuntimeEnvironmentOptions(NativeWebViewEnvironmentOptions options)
    {
        var nativeOptions = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = NativeWebViewWindowsProxyArgumentsBuilder.Merge(
                options.AdditionalBrowserArguments,
                options.Proxy),
            AllowSingleSignOnUsingOSPrimaryAccount = options.AllowSingleSignOnUsingOSPrimaryAccount,
        };
        // Preserve SDK defaults. Clearing TargetCompatibleBrowserVersion makes WebView2 reject otherwise valid proxy options.
        if (!string.IsNullOrWhiteSpace(options.Language))
            nativeOptions.Language = options.Language;
        if (!string.IsNullOrWhiteSpace(options.TargetCompatibleBrowserVersion))
            nativeOptions.TargetCompatibleBrowserVersion = options.TargetCompatibleBrowserVersion;
        return nativeOptions;
    }

    internal static bool RequiresRuntimeControllerOptions(NativeWebViewControllerOptions? options)
    {
        return options is not null &&
            (!string.IsNullOrWhiteSpace(options.ProfileName) ||
             options.IsInPrivateModeEnabled ||
             !string.IsNullOrWhiteSpace(options.ScriptLocale));
    }

    internal static bool ShouldRetryControllerCreationWithoutOptions(
        NativeWebViewControllerOptions? options,
        Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return RequiresRuntimeControllerOptions(options) &&
            IsTransientControllerCreationFailure(exception);
    }

    internal static bool IsTransientControllerCreationFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception is ArgumentException ||
            exception is COMException { HResult: EInvalidArgHResult };
    }

    private static async Task<CoreWebView2Controller> CreateRuntimeControllerAsync(
        CoreWebView2Environment environment,
        nint parentWindow,
        NativeWebViewControllerOptions? options,
        bool useComposition,
        CancellationToken cancellationToken,
        bool allowOptionsFallback = true)
    {
        if (!RequiresRuntimeControllerOptions(options))
        {
            return await CreateRuntimeControllerWithRetryAsync(
                    () => CreateControllerAsync(controllerOptions: null),
                    cancellationToken)
                .ConfigureAwait(true);
        }

        try
        {
            var controllerOptions = CreateRuntimeControllerOptions(environment, options!);
            return await CreateRuntimeControllerWithRetryAsync(
                    () => CreateControllerAsync(controllerOptions),
                    cancellationToken)
                .ConfigureAwait(true);
        }
        catch (Exception ex) when (allowOptionsFallback && ShouldRetryControllerCreationWithoutOptions(options, ex))
        {
            try
            {
                return await CreateRuntimeControllerWithRetryAsync(
                        () => CreateControllerAsync(controllerOptions: null),
                        cancellationToken)
                    .ConfigureAwait(true);
            }
            catch (Exception retryException)
            {
                AttachControllerOptionsFallbackExceptionContext(retryException, ex);
                throw;
            }
        }

        async Task<CoreWebView2Controller> CreateControllerAsync(CoreWebView2ControllerOptions? controllerOptions)
        {
            if (useComposition)
            {
                return controllerOptions is null
                    ? await environment.CreateCoreWebView2CompositionControllerAsync(parentWindow).ConfigureAwait(true)
                    : await environment.CreateCoreWebView2CompositionControllerAsync(parentWindow, controllerOptions).ConfigureAwait(true);
            }

            return controllerOptions is null
                ? await environment.CreateCoreWebView2ControllerAsync(parentWindow).ConfigureAwait(true)
                : await environment.CreateCoreWebView2ControllerAsync(parentWindow, controllerOptions).ConfigureAwait(true);
        }
    }

    private static async Task<CoreWebView2Controller> CreateRuntimeControllerWithRetryAsync(
        Func<Task<CoreWebView2Controller>> createAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createAsync);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return await createAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (IsTransientControllerCreationFailure(ex) &&
                                       attempt < ControllerCreationRetryDelays.Length)
            {
                await Task.Delay(ControllerCreationRetryDelays[attempt], cancellationToken).ConfigureAwait(true);
            }
        }
    }

    private static CoreWebView2ControllerOptions CreateRuntimeControllerOptions(
        CoreWebView2Environment environment,
        NativeWebViewControllerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!RequiresRuntimeControllerOptions(options))
        {
            throw new InvalidOperationException("Runtime controller options were requested without any customized values.");
        }

        var controllerOptions = environment.CreateCoreWebView2ControllerOptions();

        if (!string.IsNullOrWhiteSpace(options.ProfileName))
        {
            controllerOptions.ProfileName = options.ProfileName;
        }

        controllerOptions.IsInPrivateModeEnabled = options.IsInPrivateModeEnabled;

        if (options.ScriptLocale is not null)
        {
            controllerOptions.ScriptLocale = options.ScriptLocale;
        }

        return controllerOptions;
    }

    internal static void AttachControllerOptionsFallbackExceptionContext(
        Exception fallbackException,
        Exception originalException)
    {
        ArgumentNullException.ThrowIfNull(fallbackException);
        ArgumentNullException.ThrowIfNull(originalException);

        if (!fallbackException.Data.Contains(ControllerOptionsFallbackOriginalExceptionDataKey))
        {
            fallbackException.Data[ControllerOptionsFallbackOriginalExceptionDataKey] = originalException;
        }
    }

    private CoreWebView2PrintSettings? CreatePrintSettings(NativeWebViewPrintSettings? settings)
    {
        if (_environment is null)
        {
            return null;
        }

        var printSettings = _environment.CreatePrintSettings();
        if (settings is null)
        {
            return printSettings;
        }

        printSettings.ShouldPrintBackgrounds = settings.BackgroundsEnabled;
        printSettings.Orientation = settings.Landscape
            ? CoreWebView2PrintOrientation.Landscape
            : CoreWebView2PrintOrientation.Portrait;
        return printSettings;
    }

    private async Task<NativeWebViewFavicon?> GetRuntimeFaviconAsync(
        CoreWebView2 core,
        Uri? faviconUri,
        NativeWebViewFaviconFormat format,
        CancellationToken cancellationToken)
    {
        var imageFormat = format == NativeWebViewFaviconFormat.Jpeg
            ? CoreWebView2FaviconImageFormat.Jpeg
            : CoreWebView2FaviconImageFormat.Png;

        using var stream = await core.GetFaviconAsync(imageFormat).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        if (stream is null)
        {
            return null;
        }

        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        var bytes = memory.ToArray();
        return NativeWebViewFaviconSupport.CreateFallbackFavicon(
            faviconUri,
            format,
            bytes,
            NativeWebViewFaviconSupport.GetContentType(format));
    }

    private Uri? TryCreateFaviconUri()
    {
        try
        {
            return TryCreateUri(_coreWebView?.FaviconUri);
        }
        catch
        {
            return null;
        }
    }

    private static NativeWebViewDownloadRequestOptions MergeDownloadOptions(
        NativeWebViewDownloadRequestOptions? preferred,
        NativeWebViewDownloadRequestOptions fallback)
    {
        if (preferred is null)
        {
            return fallback;
        }

        return new NativeWebViewDownloadRequestOptions
        {
            SuggestedFileName = preferred.SuggestedFileName ?? fallback.SuggestedFileName,
            DestinationPath = preferred.DestinationPath ?? fallback.DestinationPath,
            AllowOverwrite = preferred.AllowOverwrite || fallback.AllowOverwrite,
            MimeType = preferred.MimeType ?? fallback.MimeType,
            ContentDisposition = preferred.ContentDisposition ?? fallback.ContentDisposition,
            TotalBytesToReceive = preferred.TotalBytesToReceive ?? fallback.TotalBytesToReceive,
        };
    }

    private static string? TryGetFileName(string? path)
    {
        return string.IsNullOrWhiteSpace(path)
            ? null
            : Path.GetFileName(path);
    }

    private static string? NormalizeEmpty(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static long NormalizeBytesReceived(long bytesReceived)
    {
        return Math.Max(0, bytesReceived);
    }

    private static long? NormalizeTotalBytes(ulong? totalBytes)
    {
        return totalBytes is null
            ? null
            : checked((long)Math.Min(totalBytes.Value, (ulong)long.MaxValue));
    }

    private static string? NormalizePath(string? path)
    {
        return string.IsNullOrWhiteSpace(path)
            ? null
            : Path.GetFullPath(path);
    }

    internal static Uri NormalizeRuntimeNavigationUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
            throw new ArgumentException("WebView2 requires an absolute navigation URL.", nameof(uri));

        // Match the URL WebView2 reports in its navigation events.
        var host = uri.Host;
        if (uri.IsFile && host == "localhost")
            return new UriBuilder(uri) { Host = string.Empty }.Uri;
        if (uri.Scheme is not ("http" or "https"))
            return uri;

        var canonicalHost = uri.HostNameType == UriHostNameType.Dns ? uri.IdnHost : host;
        var query = uri.Query;
        var canonicalQuery = query.Replace("'", "%27", StringComparison.Ordinal);
        return canonicalHost == host && canonicalQuery == query
            ? uri
            : new UriBuilder(uri) { Host = canonicalHost, Query = canonicalQuery }.Uri;
    }

    private static Uri? TryCreateUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out var uri)
            ? uri
            : null;
    }

    private static int? TryConvertHttpStatusCode(long statusCode)
    {
        return statusCode is >= int.MinValue and <= int.MaxValue
            ? (int)statusCode
            : null;
    }

    private static void ReleaseComHandle(ref nint handle)
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }

        Marshal.Release(handle);
        handle = IntPtr.Zero;
    }

    private static void EnsureChildWindowClassRegistered()
    {
        if (_childWindowClassAtom != 0)
        {
            return;
        }

        lock (WindowClassGate)
        {
            if (_childWindowClassAtom != 0)
            {
                return;
            }

            var instanceHandle = Win32.GetModuleHandle(null);
            var windowClass = new Win32.WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<Win32.WndClassEx>(),
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(ChildWindowProcDelegate),
                cbClsExtra = 0,
                cbWndExtra = 0,
                hInstance = instanceHandle,
                hIcon = IntPtr.Zero,
                hCursor = Win32.LoadCursor(IntPtr.Zero, Win32.CursorIdcArrow),
                hbrBackground = IntPtr.Zero,
                lpszMenuName = null,
                lpszClassName = Win32.ChildWindowClassName,
                hIconSm = IntPtr.Zero,
            };

            _childWindowClassAtom = Win32.RegisterClassEx(ref windowClass);
            if (_childWindowClassAtom == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != Win32.ErrorClassAlreadyExists)
                {
                    throw new InvalidOperationException(
                        $"Failed to register Windows child host window class. Win32 error: {error}.");
                }

                _childWindowClassAtom = ushort.MaxValue;
            }
        }
    }

    private void EnsureNotDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void EnsureFeature(NativeWebViewFeature feature, string operationName)
    {
        if (!Features.Supports(feature))
        {
            throw new PlatformNotSupportedException(
                $"Operation '{operationName}' is not supported on platform '{Platform}'.");
        }
    }

    private static class Win32
    {
        internal const uint RootAncestor = 2;

        public const int CursorIdcArrow = 32512;
        public const int ErrorClassAlreadyExists = 1410;
        public const string ChildWindowClassName = "NativeWebView.WebView2HostWindow";

        internal static class WindowLongIndex
        {
            public const int GWLP_USERDATA = -21;
        }

        internal static class WindowStyles
        {
            public const uint WS_POPUP = 0x80000000;
            public const uint WS_CHILD = 0x40000000;
            public const uint WS_VISIBLE = 0x10000000;
            public const uint WS_CLIPSIBLINGS = 0x04000000;
            public const uint WS_CLIPCHILDREN = 0x02000000;
        }

        internal static class WindowMessage
        {
            public const uint WM_SIZE = 0x0005;
            public const uint WM_SETFOCUS = 0x0007;
            public const uint WM_TIMER = 0x0113;
            public const uint CloseRetainedDownloadController = 0x8000;
        }

        internal static class ShowWindowCommand
        {
            public const int Hide = 0;
            public const int Show = 5;
        }

        [Flags]
        internal enum SetWindowPosFlags : uint
        {
            NoZOrder = 0x0004,
            NoActivate = 0x0010,
            ShowWindow = 0x0040,
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct WndClassEx
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpszMenuName;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpszClassName;
            public IntPtr hIconSm;
        }

        internal delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern ushort RegisterClassEx([In] ref WndClassEx lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateWindowEx(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            IntPtr hWndParent,
            IntPtr hMenu,
            IntPtr hInstance,
            IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            SetWindowPosFlags uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool GetClientRect(IntPtr hWnd, out Rect lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern nint GetAncestor(nint window, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern nint GetFocus();

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern nint SetFocus(nint window);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr LoadCursor(IntPtr hInstance, int lpCursorName);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW", SetLastError = true)]
        internal static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        internal static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern nuint SetTimer(nint window, nuint id, uint interval, nint callback);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool KillTimer(nint window, nuint id);

        [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        internal static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    }
}
