using System.Buffers.Binary;
using System.Linq.Expressions;
using System.Runtime.InteropServices;
using Avalonia.Media;

namespace NativeWebView.Controls;

internal enum MacOSSkiaBackend
{
    None = 0,
    Metal = 1,
    OpenGL = 2,
}

/// <summary>
/// Dynamically binds Avalonia.Skia and SkiaSharp APIs into compiled delegates once per process
/// so NativeWebView avoids a compile-time package dependency on Avalonia.Skia / SkiaSharp.
/// Supports both Metal (Avalonia macOS default) and OpenGL/CGL backends.
/// </summary>
internal sealed class MacOSSkiaBridge
{
    private const uint GlTexture2D = 0x0DE1;
    private const uint GlRgba8 = 0x8058;
    // SkiaSharp.GRGlBackendState.TextureBinding (0x0002) | PixelStore (0x0080).
    private const uint GrGlBackendStateTextureAndPixelStore = 0x0082;

    private static readonly object Sync = new();
    private static bool s_initialized;
    private static MacOSSkiaBridge? s_instance;

    private readonly Type _leaseFeatureType;
    private readonly Func<object, IDisposable> _lease;
    private readonly Func<IDisposable, object?> _getGrContext;
    private readonly Func<IDisposable, object?> _getSkCanvas;
    private readonly Func<IDisposable, double> _getCurrentOpacity;
    private readonly Func<object, MacOSSkiaBackend> _getBackend;
    private readonly Action<object, uint> _resetContext;
    private readonly Func<int, int, nint, IDisposable>? _createMetalBackendTexture;
    private readonly Func<int, int, uint, IDisposable>? _createGlBackendTexture;
    private readonly Func<object, object, IDisposable?> _createBorrowedBgraPremulImage;
    private readonly Func<object, object, IDisposable?> _createBorrowedRgbaPremulImage;
    private readonly Func<object, object, IDisposable?> _createBorrowedBgraOpaqueImage;
    private readonly Func<object, object, IDisposable?> _createBorrowedRgbaOpaqueImage;
    private readonly Action<object, object, float, float, float, float, float, float, float, float, object?> _drawImageLinear;
    private readonly Action<object, float, float, float, float, object> _drawRect;
    private readonly Func<byte, IDisposable> _createAlphaPaint;
    private readonly Func<IDisposable> _createClearPaint;
    private readonly Func<byte, IDisposable> _createDstOutPaint;
    private readonly Action<object, byte> _setPaintAlpha;

    private MacOSSkiaBridge(
        Type leaseFeatureType,
        Func<object, IDisposable> lease,
        Func<IDisposable, object?> getGrContext,
        Func<IDisposable, object?> getSkCanvas,
        Func<IDisposable, double> getCurrentOpacity,
        Func<object, MacOSSkiaBackend> getBackend,
        Action<object, uint> resetContext,
        Func<int, int, nint, IDisposable>? createMetalBackendTexture,
        Func<int, int, uint, IDisposable>? createGlBackendTexture,
        Func<object, object, IDisposable?> createBorrowedBgraPremulImage,
        Func<object, object, IDisposable?> createBorrowedRgbaPremulImage,
        Func<object, object, IDisposable?> createBorrowedBgraOpaqueImage,
        Func<object, object, IDisposable?> createBorrowedRgbaOpaqueImage,
        Action<object, object, float, float, float, float, float, float, float, float, object?> drawImageLinear,
        Action<object, float, float, float, float, object> drawRect,
        Func<byte, IDisposable> createAlphaPaint,
        Func<IDisposable> createClearPaint,
        Func<byte, IDisposable> createDstOutPaint,
        Action<object, byte> setPaintAlpha)
    {
        _leaseFeatureType = leaseFeatureType;
        _lease = lease;
        _getGrContext = getGrContext;
        _getSkCanvas = getSkCanvas;
        _getCurrentOpacity = getCurrentOpacity;
        _getBackend = getBackend;
        _resetContext = resetContext;
        _createMetalBackendTexture = createMetalBackendTexture;
        _createGlBackendTexture = createGlBackendTexture;
        _createBorrowedBgraPremulImage = createBorrowedBgraPremulImage;
        _createBorrowedRgbaPremulImage = createBorrowedRgbaPremulImage;
        _createBorrowedBgraOpaqueImage = createBorrowedBgraOpaqueImage;
        _createBorrowedRgbaOpaqueImage = createBorrowedRgbaOpaqueImage;
        _drawImageLinear = drawImageLinear;
        _drawRect = drawRect;
        _createAlphaPaint = createAlphaPaint;
        _createClearPaint = createClearPaint;
        _createDstOutPaint = createDstOutPaint;
        _setPaintAlpha = setPaintAlpha;
    }

    public bool SupportsMetal => _createMetalBackendTexture is not null;

    public bool SupportsOpenGL => _createGlBackendTexture is not null;

    public static MacOSSkiaBridge? TryGet()
    {
        if (Volatile.Read(ref s_initialized))
            return s_instance;

        lock (Sync)
        {
            if (s_initialized)
                return s_instance;

            s_instance = TryCreate();
            Volatile.Write(ref s_initialized, true);
            return s_instance;
        }
    }

    public bool TryLease(ImmediateDrawingContext drawingContext, out SkiaLease lease)
    {
        lease = default;
        var feature = drawingContext.TryGetFeature(_leaseFeatureType);
        if (feature is null)
            return false;

        var rawLease = _lease(feature);
        var grContext = _getGrContext(rawLease);
        var skCanvas = _getSkCanvas(rawLease);
        if (grContext is null || skCanvas is null)
        {
            rawLease.Dispose();
            return false;
        }

        var backend = _getBackend(grContext);
        if ((backend == MacOSSkiaBackend.Metal && !SupportsMetal) ||
            (backend == MacOSSkiaBackend.OpenGL && !SupportsOpenGL) ||
            backend == MacOSSkiaBackend.None)
        {
            rawLease.Dispose();
            return false;
        }

        lease = new SkiaLease(rawLease, grContext, skCanvas, _getCurrentOpacity(rawLease), backend);
        return true;
    }

    public void ResetTextureBinding(object grContext) => _resetContext(grContext, GrGlBackendStateTextureAndPixelStore);

    public IDisposable? CreateMetalBackendTexture(int width, int height, nint mtlTextureHandle) =>
        _createMetalBackendTexture?.Invoke(width, height, mtlTextureHandle);

    public IDisposable? CreateGlBackendTexture(int width, int height, uint glTextureId) =>
        _createGlBackendTexture?.Invoke(width, height, glTextureId);

    public IDisposable? CreateBorrowedImage(object grContext, object backendTexture, bool isBgra, bool isOpaque = false) =>
        isOpaque
            ? (isBgra
                ? _createBorrowedBgraOpaqueImage(grContext, backendTexture)
                : _createBorrowedRgbaOpaqueImage(grContext, backendTexture))
            : (isBgra
                ? _createBorrowedBgraPremulImage(grContext, backendTexture)
                : _createBorrowedRgbaPremulImage(grContext, backendTexture));

    public void DrawImageLinear(
        object skCanvas,
        object skImage,
        float srcWidth,
        float srcHeight,
        float dstWidth,
        float dstHeight,
        object? paint) =>
        _drawImageLinear(skCanvas, skImage, 0f, 0f, srcWidth, srcHeight, 0f, 0f, dstWidth, dstHeight, paint);

    public void DrawRect(object skCanvas, float width, float height, object paint) =>
        _drawRect(skCanvas, 0f, 0f, width, height, paint);

    public IDisposable CreateAlphaPaint(byte alpha) => _createAlphaPaint(alpha);

    public IDisposable CreateClearPaint() => _createClearPaint();

    public IDisposable CreateDstOutPaint(byte alpha) => _createDstOutPaint(alpha);

    public void SetPaintAlpha(object paint, byte alpha) => _setPaintAlpha(paint, alpha);

    internal readonly struct SkiaLease(
        IDisposable rawLease,
        object grContext,
        object skCanvas,
        double currentOpacity,
        MacOSSkiaBackend backend) : IDisposable
    {
        public object GrContext { get; } = grContext;
        public object SkCanvas { get; } = skCanvas;
        public double CurrentOpacity { get; } = currentOpacity;
        public MacOSSkiaBackend Backend { get; } = backend;

        public void Dispose() => rawLease.Dispose();
    }

    private static MacOSSkiaBridge? TryCreate()
    {
        try
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            var avaloniaSkia = assemblies.FirstOrDefault(static a => string.Equals(a.GetName().Name, "Avalonia.Skia", StringComparison.Ordinal));
            var skiaSharp = assemblies.FirstOrDefault(static a => string.Equals(a.GetName().Name, "SkiaSharp", StringComparison.Ordinal));
            if (avaloniaSkia is null || skiaSharp is null)
                return null;

            var leaseFeatureType = avaloniaSkia.GetType("Avalonia.Skia.ISkiaSharpApiLeaseFeature");
            var leaseType = avaloniaSkia.GetType("Avalonia.Skia.ISkiaSharpApiLease");
            var grContextType = skiaSharp.GetType("SkiaSharp.GRContext");
            var grBackendType = skiaSharp.GetType("SkiaSharp.GRBackend");
            var grMtlTextureInfoType = skiaSharp.GetType("SkiaSharp.GRMtlTextureInfo");
            var grGlTextureInfoType = skiaSharp.GetType("SkiaSharp.GRGlTextureInfo");
            var grBackendTextureType = skiaSharp.GetType("SkiaSharp.GRBackendTexture");
            var grSurfaceOriginType = skiaSharp.GetType("SkiaSharp.GRSurfaceOrigin");
            var skCanvasType = skiaSharp.GetType("SkiaSharp.SKCanvas");
            var skImageType = skiaSharp.GetType("SkiaSharp.SKImage");
            var skColorType = skiaSharp.GetType("SkiaSharp.SKColorType");
            var skAlphaType = skiaSharp.GetType("SkiaSharp.SKAlphaType");
            var skRectType = skiaSharp.GetType("SkiaSharp.SKRect");
            var skSamplingOptionsType = skiaSharp.GetType("SkiaSharp.SKSamplingOptions");
            var skFilterModeType = skiaSharp.GetType("SkiaSharp.SKFilterMode");
            var skPaintType = skiaSharp.GetType("SkiaSharp.SKPaint");
            var skBlendModeType = skiaSharp.GetType("SkiaSharp.SKBlendMode");
            var skColorStructType = skiaSharp.GetType("SkiaSharp.SKColor");

            if (leaseFeatureType is null || leaseType is null || grContextType is null || grBackendType is null ||
                grBackendTextureType is null || grSurfaceOriginType is null ||
                skCanvasType is null || skImageType is null || skColorType is null || skAlphaType is null ||
                skRectType is null || skSamplingOptionsType is null || skFilterModeType is null ||
                skPaintType is null || skBlendModeType is null || skColorStructType is null)
                return null;

            var leaseMethod = leaseFeatureType.GetMethod("Lease", Type.EmptyTypes);
            var grContextProp = leaseType.GetProperty("GrContext")?.GetGetMethod();
            var skCanvasProp = leaseType.GetProperty("SkCanvas")?.GetGetMethod();
            var opacityProp = leaseType.GetProperty("CurrentOpacity")?.GetGetMethod();
            var backendProp = grContextType.GetProperty("Backend")?.GetGetMethod();
            var resetMethod = grContextType.GetMethod("ResetContext", [typeof(uint)]);
            var fromTextureMethod = skImageType.GetMethod("FromTexture",
                [grContextType, grBackendTextureType, grSurfaceOriginType, skColorType, skAlphaType]);
            var rectCtor = skRectType.GetConstructor([typeof(float), typeof(float), typeof(float), typeof(float)]);
            var samplingCtor = skSamplingOptionsType.GetConstructor([skFilterModeType]);
            var drawImageMethod = skCanvasType.GetMethod("DrawImage",
                [skImageType, skRectType, skRectType, skSamplingOptionsType, skPaintType]);
            var drawRectMethod = skCanvasType.GetMethod("DrawRect", [skRectType, skPaintType]);
            var paintCtor = skPaintType.GetConstructor(Type.EmptyTypes);
            var paintColorProp = skPaintType.GetProperty("Color")?.GetSetMethod();
            var paintBlendModeProp = skPaintType.GetProperty("BlendMode")?.GetSetMethod();
            var colorCtor = skColorStructType.GetConstructor([typeof(byte), typeof(byte), typeof(byte), typeof(byte)]);

            if (leaseMethod is null || grContextProp is null || skCanvasProp is null || opacityProp is null ||
                backendProp is null || resetMethod is null || fromTextureMethod is null ||
                rectCtor is null || samplingCtor is null || drawImageMethod is null || drawRectMethod is null ||
                paintCtor is null || paintColorProp is null || paintBlendModeProp is null || colorCtor is null)
                return null;

            var hasMetalEnum = Enum.TryParse(grBackendType, "Metal", ignoreCase: true, out var metalBackend);
            var hasOpenGlEnum = Enum.TryParse(grBackendType, "OpenGL", ignoreCase: true, out var openGlBackend);
            var topLeftOrigin = Enum.Parse(grSurfaceOriginType, "TopLeft");
            var bgra8888Color = Enum.Parse(skColorType, "Bgra8888");
            var rgba8888Color = Enum.Parse(skColorType, "Rgba8888");
            var premulAlpha = Enum.Parse(skAlphaType, "Premul");
            var opaqueAlpha = Enum.Parse(skAlphaType, "Opaque");
            var linearFilter = Enum.Parse(skFilterModeType, "Linear");
            var clearBlendMode = Enum.Parse(skBlendModeType, "Clear");
            var dstOutBlendMode = Enum.Parse(skBlendModeType, "DstOut");
            var linearSampling = samplingCtor.Invoke([linearFilter])!;

            // Metal backend texture creator: new GRBackendTexture(w, h, false, new GRMtlTextureInfo(handle))
            Func<int, int, nint, IDisposable>? createMetalBackendTexDel = null;
            if (hasMetalEnum && grMtlTextureInfoType is not null)
            {
                var mtlInfoCtor = grMtlTextureInfoType.GetConstructor([typeof(IntPtr)]);
                var mtlBackendTexCtor = grBackendTextureType.GetConstructor([typeof(int), typeof(int), typeof(bool), grMtlTextureInfoType]);
                if (mtlInfoCtor is not null && mtlBackendTexCtor is not null)
                {
                    var pMW = Expression.Parameter(typeof(int), "w");
                    var pMH = Expression.Parameter(typeof(int), "h");
                    var pHandle = Expression.Parameter(typeof(nint), "handle");
                    createMetalBackendTexDel = Expression.Lambda<Func<int, int, nint, IDisposable>>(
                        Expression.Convert(
                            Expression.New(mtlBackendTexCtor, pMW, pMH, Expression.Constant(false),
                                Expression.New(mtlInfoCtor, Expression.Convert(pHandle, typeof(IntPtr)))),
                            typeof(IDisposable)),
                        pMW, pMH, pHandle).Compile();
                }
            }

            // OpenGL backend texture creator: new GRBackendTexture(w, h, false, new GRGlTextureInfo(GL_TEXTURE_2D, texId, GL_RGBA8))
            Func<int, int, uint, IDisposable>? createGlBackendTexDel = null;
            if (hasOpenGlEnum && grGlTextureInfoType is not null)
            {
                var glInfoCtor = grGlTextureInfoType.GetConstructor([typeof(uint), typeof(uint), typeof(uint)]);
                var glBackendTexCtor = grBackendTextureType.GetConstructor([typeof(int), typeof(int), typeof(bool), grGlTextureInfoType]);
                if (glInfoCtor is not null && glBackendTexCtor is not null)
                {
                    var pGW = Expression.Parameter(typeof(int), "w");
                    var pGH = Expression.Parameter(typeof(int), "h");
                    var pTexId = Expression.Parameter(typeof(uint), "texId");
                    createGlBackendTexDel = Expression.Lambda<Func<int, int, uint, IDisposable>>(
                        Expression.Convert(
                            Expression.New(glBackendTexCtor, pGW, pGH, Expression.Constant(false),
                                Expression.New(glInfoCtor, Expression.Constant(GlTexture2D), pTexId, Expression.Constant(GlRgba8))),
                            typeof(IDisposable)),
                        pGW, pGH, pTexId).Compile();
                }
            }

            if (createMetalBackendTexDel is null && createGlBackendTexDel is null)
                return null;

            var pFeature = Expression.Parameter(typeof(object), "feature");
            var leaseDel = Expression.Lambda<Func<object, IDisposable>>(
                Expression.Convert(Expression.Call(Expression.Convert(pFeature, leaseFeatureType), leaseMethod), typeof(IDisposable)),
                pFeature).Compile();

            var pLease = Expression.Parameter(typeof(IDisposable), "lease");
            var getGrContextDel = Expression.Lambda<Func<IDisposable, object?>>(
                Expression.Convert(Expression.Call(Expression.Convert(pLease, leaseType), grContextProp), typeof(object)),
                pLease).Compile();
            var getSkCanvasDel = Expression.Lambda<Func<IDisposable, object?>>(
                Expression.Convert(Expression.Call(Expression.Convert(pLease, leaseType), skCanvasProp), typeof(object)),
                pLease).Compile();
            var getOpacityDel = Expression.Lambda<Func<IDisposable, double>>(
                Expression.Call(Expression.Convert(pLease, leaseType), opacityProp),
                pLease).Compile();

            var pGr = Expression.Parameter(typeof(object), "gr");
            var vBackend = Expression.Variable(grBackendType, "b");
            Expression backendSwitch = Expression.Constant(MacOSSkiaBackend.None);
            if (hasOpenGlEnum && openGlBackend is not null)
            {
                backendSwitch = Expression.Condition(
                    Expression.Equal(vBackend, Expression.Constant(openGlBackend, grBackendType)),
                    Expression.Constant(MacOSSkiaBackend.OpenGL),
                    backendSwitch);
            }
            if (hasMetalEnum && metalBackend is not null)
            {
                backendSwitch = Expression.Condition(
                    Expression.Equal(vBackend, Expression.Constant(metalBackend, grBackendType)),
                    Expression.Constant(MacOSSkiaBackend.Metal),
                    backendSwitch);
            }
            var getBackendDel = Expression.Lambda<Func<object, MacOSSkiaBackend>>(
                Expression.Block(
                    [vBackend],
                    Expression.Assign(vBackend, Expression.Call(Expression.Convert(pGr, grContextType), backendProp)),
                    backendSwitch),
                pGr).Compile();

            var pFlags = Expression.Parameter(typeof(uint), "flags");
            var resetDel = Expression.Lambda<Action<object, uint>>(
                Expression.Call(Expression.Convert(pGr, grContextType), resetMethod, pFlags),
                pGr, pFlags).Compile();

            var pBt = Expression.Parameter(typeof(object), "bt");
            Func<object, object, IDisposable?> CompileBorrowedImage(object colorType, object alphaType) =>
                Expression.Lambda<Func<object, object, IDisposable?>>(
                    Expression.Convert(
                        Expression.Call(fromTextureMethod,
                            Expression.Convert(pGr, grContextType),
                            Expression.Convert(pBt, grBackendTextureType),
                            Expression.Constant(topLeftOrigin, grSurfaceOriginType),
                            Expression.Constant(colorType, skColorType),
                            Expression.Constant(alphaType, skAlphaType)),
                        typeof(IDisposable)),
                    pGr, pBt).Compile();

            var createBgraPremulImageDel = CompileBorrowedImage(bgra8888Color, premulAlpha);
            var createRgbaPremulImageDel = CompileBorrowedImage(rgba8888Color, premulAlpha);
            var createBgraOpaqueImageDel = CompileBorrowedImage(bgra8888Color, opaqueAlpha);
            var createRgbaOpaqueImageDel = CompileBorrowedImage(rgba8888Color, opaqueAlpha);

            var pCanvas = Expression.Parameter(typeof(object), "canvas");
            var pImg = Expression.Parameter(typeof(object), "img");
            var pSL = Expression.Parameter(typeof(float), "sl");
            var pST = Expression.Parameter(typeof(float), "st");
            var pSR = Expression.Parameter(typeof(float), "sr");
            var pSB = Expression.Parameter(typeof(float), "sb");
            var pDL = Expression.Parameter(typeof(float), "dl");
            var pDT = Expression.Parameter(typeof(float), "dt");
            var pDR = Expression.Parameter(typeof(float), "dr");
            var pDB = Expression.Parameter(typeof(float), "db");
            var pPaint = Expression.Parameter(typeof(object), "paint");
            var drawImageDel = Expression.Lambda<Action<object, object, float, float, float, float, float, float, float, float, object?>>(
                Expression.Call(
                    Expression.Convert(pCanvas, skCanvasType),
                    drawImageMethod,
                    Expression.Convert(pImg, skImageType),
                    Expression.New(rectCtor, pSL, pST, pSR, pSB),
                    Expression.New(rectCtor, pDL, pDT, pDR, pDB),
                    Expression.Constant(linearSampling, skSamplingOptionsType),
                    Expression.Convert(pPaint, skPaintType)),
                pCanvas, pImg, pSL, pST, pSR, pSB, pDL, pDT, pDR, pDB, pPaint).Compile();

            var drawRectDel = Expression.Lambda<Action<object, float, float, float, float, object>>(
                Expression.Call(
                    Expression.Convert(pCanvas, skCanvasType),
                    drawRectMethod,
                    Expression.New(rectCtor, pDL, pDT, pDR, pDB),
                    Expression.Convert(pPaint, skPaintType)),
                pCanvas, pDL, pDT, pDR, pDB, pPaint).Compile();

            var pAlpha = Expression.Parameter(typeof(byte), "alpha");
            var vPaint = Expression.Variable(skPaintType, "paint");
            var createPaintDel = Expression.Lambda<Func<byte, IDisposable>>(
                Expression.Block(
                    [vPaint],
                    Expression.Assign(vPaint, Expression.New(paintCtor)),
                    Expression.Call(vPaint, paintColorProp,
                        Expression.New(colorCtor, Expression.Constant((byte)255), Expression.Constant((byte)255), Expression.Constant((byte)255), pAlpha)),
                    Expression.Convert(vPaint, typeof(IDisposable))),
                pAlpha).Compile();

            var createClearPaintDel = Expression.Lambda<Func<IDisposable>>(
                Expression.Block(
                    [vPaint],
                    Expression.Assign(vPaint, Expression.New(paintCtor)),
                    Expression.Call(vPaint, paintBlendModeProp, Expression.Constant(clearBlendMode, skBlendModeType)),
                    Expression.Call(vPaint, paintColorProp,
                        Expression.New(colorCtor, Expression.Constant((byte)0), Expression.Constant((byte)0), Expression.Constant((byte)0), Expression.Constant((byte)0))),
                    Expression.Convert(vPaint, typeof(IDisposable)))).Compile();

            var createDstOutPaintDel = Expression.Lambda<Func<byte, IDisposable>>(
                Expression.Block(
                    [vPaint],
                    Expression.Assign(vPaint, Expression.New(paintCtor)),
                    Expression.Call(vPaint, paintBlendModeProp, Expression.Constant(dstOutBlendMode, skBlendModeType)),
                    Expression.Call(vPaint, paintColorProp,
                        Expression.New(colorCtor, Expression.Constant((byte)0), Expression.Constant((byte)0), Expression.Constant((byte)0), pAlpha)),
                    Expression.Convert(vPaint, typeof(IDisposable))),
                pAlpha).Compile();

            var setPaintAlphaDel = Expression.Lambda<Action<object, byte>>(
                Expression.Call(
                    Expression.Convert(pPaint, skPaintType),
                    paintColorProp,
                    Expression.New(colorCtor, Expression.Constant((byte)255), Expression.Constant((byte)255), Expression.Constant((byte)255), pAlpha)),
                pPaint, pAlpha).Compile();

            return new MacOSSkiaBridge(
                leaseFeatureType,
                leaseDel,
                getGrContextDel,
                getSkCanvasDel,
                getOpacityDel,
                getBackendDel,
                resetDel,
                createMetalBackendTexDel,
                createGlBackendTexDel,
                createBgraPremulImageDel,
                createRgbaPremulImageDel,
                createBgraOpaqueImageDel,
                createRgbaOpaqueImageDel,
                drawImageDel,
                drawRectDel,
                createPaintDel,
                createClearPaintDel,
                createDstOutPaintDel,
                setPaintAlphaDel);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Owns a retained CoreFoundation CFDataRef returned from WKWebView.takeSnapshotWithConfiguration:
/// (zero-copy over WebKit's ShareableBitmap Mach VM allocation).
/// </summary>
internal sealed unsafe class MacOSRawSnapshot : IDisposable
{
    private readonly object _cfDataLock = new();
    private nint _cfData;

    public MacOSRawSnapshot(
        nint cfData,
        nint dataPointer,
        long dataLength,
        int pixelWidth,
        int pixelHeight,
        int bytesPerRow,
        bool isBgra,
        ulong contentHash,
        bool isOpaque = false)
    {
        _cfData = cfData;
        DataPointer = dataPointer;
        DataLength = dataLength;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        BytesPerRow = bytesPerRow;
        IsBgra = isBgra;
        IsOpaque = isOpaque;
        ContentHash = contentHash;
    }

    public nint DataPointer { get; }
    public long DataLength { get; }
    public int PixelWidth { get; }
    public int PixelHeight { get; }
    public int BytesPerRow { get; }
    public bool IsBgra { get; }
    public bool IsOpaque { get; }
    public ulong ContentHash { get; }
    public bool IsDisposed => Volatile.Read(ref _cfData) == 0;

    /// <summary>
    /// Retains an additional CoreFoundation reference to the underlying CFDataRef for caller-owned
    /// read-only comparison. Caller must balance with <see cref="MacOSGpuNative.CFRelease"/>.
    /// </summary>
    public nint TryRetainCfData()
    {
        lock (_cfDataLock)
        {
            if (_cfData == 0)
                return 0;

            return MacOSGpuNative.CFRetain(_cfData);
        }
    }

    /// <summary>
    /// Transfers ownership of the underlying CFDataRef to a zero-copy GPU wrapper.
    /// Returns 0 if already detached or disposed.
    /// </summary>
    public nint DetachCfData()
    {
        lock (_cfDataLock)
        {
            var data = _cfData;
            _cfData = 0;
            return data;
        }
    }

    public void Dispose()
    {
        nint data;
        lock (_cfDataLock)
        {
            data = _cfData;
            _cfData = 0;
        }

        if (data != 0)
            MacOSGpuNative.CFRelease(data);
    }

    /// <summary>
    /// Exact SIMD byte comparison between two raw frame buffers with a cached hint offset fast-path.
    /// During video or localized animations, checking the 64 bytes at <paramref name="lastDiffOffset"/>
    /// detects motion in nanoseconds; on static pages, falls back to exact vectorized comparison so
    /// even a single-pixel change is never missed.
    /// </summary>
    public static bool HasPixelDifference(
        nint previousPointer,
        long previousLength,
        int previousWidth,
        int previousHeight,
        int previousBytesPerRow,
        bool previousIsBgra,
        nint currentPointer,
        long currentLength,
        int currentWidth,
        int currentHeight,
        int currentBytesPerRow,
        bool currentIsBgra,
        ref int lastDiffOffset)
    {
        if (previousPointer == 0 || currentPointer == 0 ||
            previousWidth != currentWidth ||
            previousHeight != currentHeight ||
            previousBytesPerRow != currentBytesPerRow ||
            previousIsBgra != currentIsBgra ||
            previousLength != currentLength ||
            currentWidth <= 0 ||
            currentHeight <= 0 ||
            currentBytesPerRow < currentWidth * 4)
        {
            lastDiffOffset = 0;
            return true;
        }

        if (previousPointer == currentPointer)
            return false;

        var totalBytesLong = (long)(currentHeight - 1) * currentBytesPerRow + (long)currentWidth * 4;
        if (totalBytesLong <= 0 || totalBytesLong > int.MaxValue || currentLength < totalBytesLong)
        {
            lastDiffOffset = 0;
            return true;
        }

        var rowBytes = currentWidth * 4;
        var totalBytes = (int)totalBytesLong;
        var prevSpan = new ReadOnlySpan<byte>((void*)previousPointer, totalBytes);
        var currSpan = new ReadOnlySpan<byte>((void*)currentPointer, totalBytes);

        if (currentBytesPerRow == rowBytes)
        {
            // Fast path: check 64 bytes around the last observed differing pixel first (~10 ns during video/animation).
            var hint = lastDiffOffset;
            if ((uint)hint < (uint)totalBytes)
            {
                var probeLen = Math.Min(64, totalBytes - hint);
                if (!prevSpan.Slice(hint, probeLen).SequenceEqual(currSpan.Slice(hint, probeLen)))
                    return true;
            }

            // Exact vectorized scan (ARM64 NEON / x64 AVX2 via MemoryExtensions.CommonPrefixLength).
            var diffIndex = prevSpan.CommonPrefixLength(currSpan);
            if (diffIndex < totalBytes)
            {
                lastDiffOffset = diffIndex;
                return true;
            }

            return false;
        }

        // Padded stride: compare only active pixel bytes per row (ignoring undefined inter-row padding).
        var hintRow = lastDiffOffset >= 0 ? lastDiffOffset / currentBytesPerRow : -1;
        if ((uint)hintRow < (uint)currentHeight)
        {
            var hintRowStart = hintRow * currentBytesPerRow;
            var hintCol = lastDiffOffset - hintRowStart;
            if ((uint)hintCol < (uint)rowBytes)
            {
                var probeLen = Math.Min(64, rowBytes - hintCol);
                if (!prevSpan.Slice(hintRowStart + hintCol, probeLen).SequenceEqual(currSpan.Slice(hintRowStart + hintCol, probeLen)))
                    return true;
            }
        }

        for (var y = 0; y < currentHeight; y++)
        {
            var rowStart = y * currentBytesPerRow;
            var diff = prevSpan.Slice(rowStart, rowBytes).CommonPrefixLength(currSpan.Slice(rowStart, rowBytes));
            if (diff < rowBytes)
            {
                lastDiffOffset = rowStart + diff;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Samples an 8x8 grid across the frame (~64 pixels) to detect identical consecutive frames in &lt;2 microseconds.
    /// </summary>
    public static ulong ComputeSparseContentHash(nint dataPointer, long dataLength, int width, int height, int bytesPerRow)
    {
        if (dataPointer == 0 || width <= 0 || height <= 0 || bytesPerRow < width * 4)
            return 0;

        var requiredBytes = (long)(height - 1) * bytesPerRow + (long)width * 4;
        if (dataLength < requiredBytes)
            return 0;

        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;

        var hash = fnvOffset;
        hash ^= (uint)width;
        hash *= fnvPrime;
        hash ^= (uint)height;
        hash *= fnvPrime;

        var basePtr = (byte*)dataPointer;
        for (var gy = 0; gy < 8; gy++)
        {
            var y = (int)(((long)height * (gy * 2 + 1)) / 16);
            if (y >= height)
                y = height - 1;
            var rowPtr = basePtr + (nint)y * bytesPerRow;

            for (var gx = 0; gx < 8; gx++)
            {
                var x = (int)(((long)width * (gx * 2 + 1)) / 16);
                if (x >= width)
                    x = width - 1;
                var pixel = *(uint*)(rowPtr + (nint)x * 4);
                hash ^= pixel;
                hash *= fnvPrime;
            }
        }

        return hash;
    }
}

/// <summary>
/// Manages Metal device lookup (matching Avalonia's Metal GPU registryID) and zero-copy wrapping
/// of WKWebView snapshot CFData buffers into MTLBuffer -> linear MTLTexture -> Skia GRBackendTexture,
/// with automatic fallback to a reusable MTLTexture ring when alignment or VM checks do not qualify.
/// </summary>
internal sealed unsafe class MacOSMetalGpuContext : IDisposable
{
    private const nuint MtlPixelFormatRgba8Unorm = 70;
    private const nuint MtlPixelFormatBgra8Unorm = 80;
    private const nuint MtlTextureUsageShaderRead = 1;
    private const nuint MtlStorageModeShared = 0;
    private const nuint MtlResourceStorageModeShared = 0;
    private const int ReusablePoolSize = 4;

    private readonly ReusableSlot?[] _reusablePool = new ReusableSlot?[ReusablePoolSize];
    private int _reusablePoolIndex;
    private nint _device;

    private MacOSMetalGpuContext(nint device, nuint pageSize, nuint minLinearAlignBgra, nuint minLinearAlignRgba)
    {
        _device = device;
        PageSize = pageSize;
        MinLinearAlignmentBgra = minLinearAlignBgra;
        MinLinearAlignmentRgba = minLinearAlignRgba;
    }

    public nuint PageSize { get; }
    public nuint MinLinearAlignmentBgra { get; }
    public nuint MinLinearAlignmentRgba { get; }

    public static bool IsZeroCopyDisabledByEnvironment() =>
        string.Equals(Environment.GetEnvironmentVariable("NATIVEWEBVIEW_MACOS_DISABLE_ZERO_COPY"), "1", StringComparison.Ordinal);

    public static MacOSMetalGpuContext? TryCreate(byte[]? preferredDeviceLuid)
    {
        if (!OperatingSystem.IsMacOS())
            return null;

        var pool = MacOSGpuNative.objc_autoreleasePoolPush();
        nint device = 0;
        try
        {
            device = ResolveMetalDevice(preferredDeviceLuid);
            if (device == 0)
                return null;

            var pageSize = (nuint)Math.Max(4096, MacOSGpuNative.getpagesize());
            var alignBgra = MacOSGpuNative.SendNUIntNUInt(
                device,
                MacOSGpuNative.SelMinimumLinearTextureAlignmentForPixelFormat,
                MtlPixelFormatBgra8Unorm);
            var alignRgba = MacOSGpuNative.SendNUIntNUInt(
                device,
                MacOSGpuNative.SelMinimumLinearTextureAlignmentForPixelFormat,
                MtlPixelFormatRgba8Unorm);

            if (alignBgra == 0)
                alignBgra = 16;
            if (alignRgba == 0)
                alignRgba = 16;

            var created = new MacOSMetalGpuContext(device, pageSize, alignBgra, alignRgba);
            device = 0;
            return created;
        }
        catch
        {
            if (device != 0)
                MacOSGpuNative.ReleaseObjC(device);
            return null;
        }
        finally
        {
            MacOSGpuNative.objc_autoreleasePoolPop(pool);
        }
    }

    /// <summary>
    /// Pure eligibility check for zero-copy MTLBuffer -> linear MTLTexture wrapping.
    /// </summary>
    internal static bool TryComputeZeroCopyAlignment(
        nuint pointerAddress,
        long dataLength,
        int width,
        int height,
        int bytesPerRow,
        nuint pageSize,
        nuint minLinearAlignment,
        out nuint alignedLength)
    {
        alignedLength = 0;
        if (pointerAddress == 0 || dataLength <= 0 || width <= 0 || height <= 0 ||
            bytesPerRow <= 0 || (long)bytesPerRow < (long)width * 4 || pageSize == 0 || minLinearAlignment == 0)
            return false;

        if ((pointerAddress % pageSize) != 0)
            return false;

        if (((nuint)bytesPerRow % minLinearAlignment) != 0)
            return false;

        var requiredBytes = (long)bytesPerRow * height;
        if (requiredBytes <= 0 || dataLength < requiredBytes)
            return false;

        var rawLen = (ulong)dataLength;
        var page = (ulong)pageSize;
        var remainder = rawLen % page;
        var aligned = remainder == 0 ? rawLen : rawLen + (page - remainder);
        if (aligned < rawLen || aligned > nuint.MaxValue)
            return false;

        alignedLength = (nuint)aligned;
        return true;
    }

    /// <summary>
    /// Wraps <paramref name="snapshot"/> into a Metal-backed frame.
    /// Uses true zero-copy (MTLBuffer no-copy over WebKit's Mach VM buffer -> linear MTLTexture) when eligible,
    /// falling back automatically to a 4-slot reusable MTLTexture ring (replaceRegion:) otherwise.
    /// Always consumes or disposes <paramref name="snapshot"/>.
    /// </summary>
    public MetalPresentedFrame? AcquireFrame(MacOSRawSnapshot snapshot, MacOSSkiaBridge bridge)
    {
        var device = Volatile.Read(ref _device);
        if (device == 0 || snapshot.IsDisposed)
        {
            snapshot.Dispose();
            return null;
        }

        var pool = MacOSGpuNative.objc_autoreleasePoolPush();
        try
        {
            if (!IsZeroCopyDisabledByEnvironment() && TryCreateZeroCopyFrame(device, snapshot, bridge) is { } zeroCopy)
                return zeroCopy;

            return CopyIntoReusableTexture(device, snapshot, bridge);
        }
        catch
        {
            snapshot.Dispose();
            return null;
        }
        finally
        {
            MacOSGpuNative.objc_autoreleasePoolPop(pool);
        }
    }

    private MetalPresentedFrame? TryCreateZeroCopyFrame(nint device, MacOSRawSnapshot snapshot, MacOSSkiaBridge bridge)
    {
        var align = snapshot.IsBgra ? MinLinearAlignmentBgra : MinLinearAlignmentRgba;
        if (!TryComputeZeroCopyAlignment(
                (nuint)snapshot.DataPointer,
                snapshot.DataLength,
                snapshot.PixelWidth,
                snapshot.PixelHeight,
                snapshot.BytesPerRow,
                PageSize,
                align,
                out var alignedLength))
        {
            return null;
        }

        // If rounding up to pageSize extends past CFDataGetLength, verify via vm_region_64 that the
        // Mach VM allocation actually spans alignedLength so Metal never maps beyond the VM region.
        if (alignedLength > (nuint)snapshot.DataLength &&
            !MacOSGpuNative.IsVmRegionAtLeast((nuint)snapshot.DataPointer, alignedLength))
        {
            return null;
        }

        // Check whether MTLTextureDescriptor and stack-block runtime symbols are available before detaching CFData.
        var descriptorClass = MacOSGpuNative.GetMtlTextureDescriptorClass();
        var stackBlockIsa = CfDataDeallocatorBlock.GetStackBlockClass();
        if (descriptorClass == 0 || stackBlockIsa == 0)
            return null;

        // Pass an Objective-C deallocator block whose CopyHelper retains CFDataRef and whose
        // DisposeHelper calls CFRelease(cfData). Metal guarantees the deallocator block is only
        // destroyed AFTER MTLBuffer and every MTLCommandBuffer referencing it have completed,
        // eliminating GPU use-after-unmap races without timing heuristics.
        var cfData = snapshot.TryRetainCfData();
        if (cfData == 0)
            return null;

        nint mtlBuffer = 0;
        try
        {
            var deallocatorBlock = CfDataDeallocatorBlock.CreateStackLiteral(stackBlockIsa, cfData);
            mtlBuffer = MacOSGpuNative.SendIntPtrNewBufferNoCopy(
                device,
                MacOSGpuNative.SelNewBufferWithBytesNoCopyLengthOptionsDeallocator,
                snapshot.DataPointer,
                alignedLength,
                MtlResourceStorageModeShared,
                (nint)(&deallocatorBlock));
        }
        finally
        {
            // Release our temporary retain; if Metal copied the deallocator block, CopyHelper added
            // its own retain which DisposeHelper will balance when Metal finishes with the buffer.
            MacOSGpuNative.CFRelease(cfData);
        }

        if (mtlBuffer == 0)
            return null;

        var pixelFormat = snapshot.IsBgra ? MtlPixelFormatBgra8Unorm : MtlPixelFormatRgba8Unorm;
        var descriptor = MacOSGpuNative.SendIntPtrTexDesc2D(
            descriptorClass,
            MacOSGpuNative.SelTexture2DDescriptorWithPixelFormatWidthHeightMipmapped,
            pixelFormat,
            (nuint)snapshot.PixelWidth,
            (nuint)snapshot.PixelHeight,
            0);
        if (descriptor == 0)
        {
            MacOSGpuNative.ReleaseObjC(mtlBuffer);
            return null;
        }

        MacOSGpuNative.SendVoidNUInt(descriptor, MacOSGpuNative.SelSetUsage, MtlTextureUsageShaderRead);
        MacOSGpuNative.SendVoidNUInt(descriptor, MacOSGpuNative.SelSetStorageMode, MtlStorageModeShared);

        var mtlTexture = MacOSGpuNative.SendIntPtrNewTextureFromBuffer(
            mtlBuffer,
            MacOSGpuNative.SelNewTextureWithDescriptorOffsetBytesPerRow,
            descriptor,
            0,
            (nuint)snapshot.BytesPerRow);
        if (mtlTexture == 0)
        {
            MacOSGpuNative.ReleaseObjC(mtlBuffer);
            return null;
        }

        IDisposable? backendTexture;
        try
        {
            backendTexture = bridge.CreateMetalBackendTexture(snapshot.PixelWidth, snapshot.PixelHeight, mtlTexture);
        }
        catch
        {
            MacOSGpuNative.ReleaseObjC(mtlTexture);
            MacOSGpuNative.ReleaseObjC(mtlBuffer);
            return null;
        }

        if (backendTexture is null)
        {
            MacOSGpuNative.ReleaseObjC(mtlTexture);
            MacOSGpuNative.ReleaseObjC(mtlBuffer);
            return null;
        }

        // Metal's deallocator block now owns a retain on CFDataRef; dispose snapshot's own reference.
        snapshot.Dispose();

        return new MetalPresentedFrame(
            snapshot.PixelWidth,
            snapshot.PixelHeight,
            snapshot.IsBgra,
            snapshot.IsOpaque,
            backendTexture,
            mtlTexture,
            mtlBuffer,
            reusableSlot: null,
            isZeroCopy: true);
    }

    private MetalPresentedFrame? CopyIntoReusableTexture(nint device, MacOSRawSnapshot snapshot, MacOSSkiaBridge bridge)
    {
        try
        {
            ReusableSlot? selectedSlot = null;
            var selectedIndex = -1;

            // Find an unpinned slot in the pool so we never overwrite or dispose a texture still
            // referenced by _currentMetalFrame or an in-flight Metal command buffer.
            for (var attempt = 0; attempt < ReusablePoolSize; attempt++)
            {
                var idx = (_reusablePoolIndex + attempt) % ReusablePoolSize;
                var candidate = _reusablePool[idx];
                if (candidate is null || !candidate.IsPinned)
                {
                    selectedSlot = candidate;
                    selectedIndex = idx;
                    break;
                }
            }

            if (selectedIndex >= 0)
            {
                if (selectedSlot is null ||
                    selectedSlot.Width != snapshot.PixelWidth ||
                    selectedSlot.Height != snapshot.PixelHeight ||
                    selectedSlot.IsBgra != snapshot.IsBgra)
                {
                    var created = CreateReusableSlot(device, snapshot.PixelWidth, snapshot.PixelHeight, snapshot.IsBgra, bridge);
                    if (created is null)
                        return null;

                    selectedSlot?.Retire();
                    selectedSlot = created;
                    _reusablePool[selectedIndex] = created;
                }

                if (!selectedSlot.TryPin())
                    return null;

                _reusablePoolIndex = (selectedIndex + 1) % ReusablePoolSize;
            }
            else
            {
                // All pool slots are currently pinned; allocate a transient slot that retires immediately.
                var transient = CreateReusableSlot(device, snapshot.PixelWidth, snapshot.PixelHeight, snapshot.IsBgra, bridge);
                if (transient is null || !transient.TryPin())
                {
                    transient?.Retire();
                    return null;
                }

                transient.Retire();
                selectedSlot = transient;
            }

            var region = new MacOSGpuNative.MtlRegion(0, 0, 0, (nuint)snapshot.PixelWidth, (nuint)snapshot.PixelHeight, 1);
            MacOSGpuNative.SendVoidReplaceRegion(
                selectedSlot.MtlTexture,
                MacOSGpuNative.SelReplaceRegionMipmapLevelWithBytesBytesPerRow,
                region,
                0,
                snapshot.DataPointer,
                (nuint)snapshot.BytesPerRow);

            return new MetalPresentedFrame(
                selectedSlot.Width,
                selectedSlot.Height,
                selectedSlot.IsBgra,
                snapshot.IsOpaque,
                selectedSlot.BackendTexture,
                selectedSlot.MtlTexture,
                mtlBuffer: 0,
                reusableSlot: selectedSlot,
                isZeroCopy: false);
        }
        finally
        {
            snapshot.Dispose();
        }
    }

    private static ReusableSlot? CreateReusableSlot(
        nint device,
        int width,
        int height,
        bool isBgra,
        MacOSSkiaBridge bridge)
    {
        var descriptorClass = MacOSGpuNative.GetMtlTextureDescriptorClass();
        if (descriptorClass == 0)
            return null;

        var pixelFormat = isBgra ? MtlPixelFormatBgra8Unorm : MtlPixelFormatRgba8Unorm;
        var descriptor = MacOSGpuNative.SendIntPtrTexDesc2D(
            descriptorClass,
            MacOSGpuNative.SelTexture2DDescriptorWithPixelFormatWidthHeightMipmapped,
            pixelFormat,
            (nuint)width,
            (nuint)height,
            0);
        if (descriptor == 0)
            return null;

        MacOSGpuNative.SendVoidNUInt(descriptor, MacOSGpuNative.SelSetUsage, MtlTextureUsageShaderRead);
        MacOSGpuNative.SendVoidNUInt(descriptor, MacOSGpuNative.SelSetStorageMode, MtlStorageModeShared);

        var mtlTexture = MacOSGpuNative.SendIntPtrIntPtr(device, MacOSGpuNative.SelNewTextureWithDescriptor, descriptor);
        if (mtlTexture == 0)
            return null;

        IDisposable? backendTexture;
        try
        {
            backendTexture = bridge.CreateMetalBackendTexture(width, height, mtlTexture);
        }
        catch
        {
            MacOSGpuNative.ReleaseObjC(mtlTexture);
            return null;
        }

        if (backendTexture is null)
        {
            MacOSGpuNative.ReleaseObjC(mtlTexture);
            return null;
        }

        return new ReusableSlot(width, height, isBgra, mtlTexture, backendTexture);
    }

    private static nint ResolveMetalDevice(byte[]? preferredDeviceLuid)
    {
        if (preferredDeviceLuid is { Length: sizeof(ulong) })
        {
            var desiredRegistryId = BinaryPrimitives.ReadUInt64LittleEndian(preferredDeviceLuid);
            if (desiredRegistryId != 0)
            {
                var devices = MacOSGpuNative.MTLCopyAllDevices();
                if (devices != 0)
                {
                    try
                    {
                        var count = MacOSGpuNative.SendNUInt(devices, MacOSGpuNative.SelCount);
                        for (nuint i = 0; i < count; i++)
                        {
                            var candidate = MacOSGpuNative.SendIntPtrNUInt(devices, MacOSGpuNative.SelObjectAtIndex, i);
                            if (candidate == 0)
                                continue;

                            var registryId = MacOSGpuNative.SendUInt64(candidate, MacOSGpuNative.SelRegistryId);
                            if (registryId == desiredRegistryId)
                            {
                                MacOSGpuNative.RetainObjC(candidate);
                                return candidate;
                            }
                        }
                    }
                    finally
                    {
                        MacOSGpuNative.ReleaseObjC(devices);
                    }
                }
            }
        }

        return MacOSGpuNative.MTLCreateSystemDefaultDevice();
    }

    public void Dispose()
    {
        for (var i = 0; i < _reusablePool.Length; i++)
        {
            _reusablePool[i]?.Retire();
            _reusablePool[i] = null;
        }

        var device = Interlocked.Exchange(ref _device, 0);
        if (device != 0)
            MacOSGpuNative.ReleaseObjC(device);
    }

    internal sealed class ReusableSlot(int width, int height, bool isBgra, nint mtlTexture, IDisposable backendTexture)
    {
        private readonly object _lock = new();
        private nint _mtlTexture = mtlTexture;
        private int _pinCount;
        private bool _retired;
        private bool _disposed;

        public int Width { get; } = width;
        public int Height { get; } = height;
        public bool IsBgra { get; } = isBgra;
        public nint MtlTexture => Volatile.Read(ref _mtlTexture);
        public IDisposable BackendTexture { get; } = backendTexture;

        public bool IsPinned
        {
            get
            {
                lock (_lock)
                    return _pinCount > 0;
            }
        }

        public bool TryPin()
        {
            lock (_lock)
            {
                if (_retired || _disposed)
                    return false;
                _pinCount++;
                return true;
            }
        }

        public void Unpin()
        {
            var shouldDispose = false;
            lock (_lock)
            {
                if (_pinCount > 0)
                    _pinCount--;
                if (_pinCount == 0 && _retired && !_disposed)
                {
                    _disposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
                DisposeNative();
        }

        public void Retire()
        {
            var shouldDispose = false;
            lock (_lock)
            {
                _retired = true;
                if (_pinCount == 0 && !_disposed)
                {
                    _disposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
                DisposeNative();
        }

        private void DisposeNative()
        {
            BackendTexture.Dispose();
            var tex = Interlocked.Exchange(ref _mtlTexture, 0);
            if (tex != 0)
                MacOSGpuNative.ReleaseObjC(tex);
        }
    }

    internal sealed class MetalPresentedFrame(
        int width,
        int height,
        bool isBgra,
        bool isOpaque,
        IDisposable backendTexture,
        nint mtlTexture,
        nint mtlBuffer,
        ReusableSlot? reusableSlot,
        bool isZeroCopy) : IDisposable
    {
        private int _disposed;
        private nint _mtlTexture = mtlTexture;
        private nint _mtlBuffer = mtlBuffer;
        private ReusableSlot? _reusableSlot = reusableSlot;

        public int Width { get; } = width;
        public int Height { get; } = height;
        public bool IsBgra { get; } = isBgra;
        public bool IsOpaque { get; } = isOpaque;
        public IDisposable BackendTexture { get; } = backendTexture;
        public bool IsZeroCopy { get; } = isZeroCopy;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            var slot = Interlocked.Exchange(ref _reusableSlot, null);
            if (slot is not null)
            {
                slot.Unpin();
                return;
            }

            // Reverse ownership order: Skia wrapper -> MTLTexture -> MTLBuffer.
            // CFDataRef is released automatically by Metal's deallocator block once all GPU work completes.
            BackendTexture.Dispose();
            var tex = Interlocked.Exchange(ref _mtlTexture, 0);
            if (tex != 0)
                MacOSGpuNative.ReleaseObjC(tex);
            var buf = Interlocked.Exchange(ref _mtlBuffer, 0);
            if (buf != 0)
                MacOSGpuNative.ReleaseObjC(buf);
        }
    }

    private static unsafe class CfDataDeallocatorBlock
    {
        private const int BlockHasCopyDispose = 1 << 25;
        private const int BlockHasSignature = 1 << 30;
        private const int RtldDefault = -2;

        private static readonly InvokeDelegate InvokeCallback = Invoke;
        private static readonly CopyDelegate CopyCallback = Copy;
        private static readonly DisposeDelegate DisposeCallback = Dispose;
        private static readonly Lazy<IntPtr> DescriptorHandle = new(CreateDescriptor);
        private static readonly Lazy<IntPtr> StackBlockClass = new(() => dlsym(new IntPtr(RtldDefault), "_NSConcreteStackBlock"));

        public static IntPtr GetStackBlockClass() => StackBlockClass.Value;

        public static Literal CreateStackLiteral(IntPtr stackBlockIsa, nint cfData) =>
            new()
            {
                Isa = stackBlockIsa,
                Flags = BlockHasCopyDispose | BlockHasSignature,
                Reserved = 0,
                Invoke = Marshal.GetFunctionPointerForDelegate(InvokeCallback),
                Descriptor = DescriptorHandle.Value,
                CfData = cfData,
            };

        private static void Invoke(IntPtr block, IntPtr pointer, nuint length)
        {
            // CFRelease runs strictly in Dispose (balanced 1:1 with CFRetain in Copy).
            _ = block;
            _ = pointer;
            _ = length;
        }

        private static void Copy(IntPtr destination, IntPtr source)
        {
            _ = source;
            try
            {
                var cfData = ((Literal*)destination)->CfData;
                if (cfData != 0)
                    _ = MacOSGpuNative.CFRetain(cfData);
            }
            catch
            {
            }
        }

        private static void Dispose(IntPtr block)
        {
            try
            {
                var cfData = ((Literal*)block)->CfData;
                if (cfData != 0)
                    MacOSGpuNative.CFRelease(cfData);
            }
            catch
            {
            }
        }

        private static IntPtr CreateDescriptor()
        {
            var descriptor = new BlockDescriptor
            {
                Size = (UIntPtr)Marshal.SizeOf<Literal>(),
                CopyHelper = Marshal.GetFunctionPointerForDelegate(CopyCallback),
                DisposeHelper = Marshal.GetFunctionPointerForDelegate(DisposeCallback),
                Signature = Marshal.StringToHGlobalAnsi("v@?^vQ"),
            };

            var handle = Marshal.AllocHGlobal(Marshal.SizeOf<BlockDescriptor>());
            Marshal.StructureToPtr(descriptor, handle, fDeleteOld: false);
            return handle;
        }

        [DllImport("/usr/lib/libSystem.B.dylib")]
        private static extern IntPtr dlsym(IntPtr handle, string symbol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void InvokeDelegate(IntPtr block, IntPtr pointer, nuint length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void CopyDelegate(IntPtr destination, IntPtr source);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void DisposeDelegate(IntPtr block);

        [StructLayout(LayoutKind.Sequential)]
        public struct Literal
        {
            public IntPtr Isa;
            public int Flags;
            public int Reserved;
            public IntPtr Invoke;
            public IntPtr Descriptor;
            public nint CfData;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BlockDescriptor
        {
            public UIntPtr Reserved;
            public UIntPtr Size;
            public IntPtr CopyHelper;
            public IntPtr DisposeHelper;
            public IntPtr Signature;
        }
    }
}

/// <summary>
/// Manages direct GL_TEXTURE_2D upload on macOS OpenGL/CGL when Avalonia is configured with OpenGl rendering.
/// Tracks deferred orphan textures per CGL context so hiding or detaching a visual never leaks GL handles.
/// </summary>
internal sealed unsafe class MacOSOpenGlGpuContext : IDisposable
{
    private const uint GlTexture2D = 0x0DE1;
    private const uint GlTexture0 = 0x84C0;
    private const uint GlActiveTexture = 0x84E0;
    private const uint GlTextureBinding2D = 0x8069;
    private const uint GlUnpackRowLength = 0x0CF2;
    private const uint GlUnpackAlignment = 0x0CF5;
    private const uint GlPixelUnpackBuffer = 0x88EC;
    private const uint GlPixelUnpackBufferBinding = 0x88EF;
    private const uint GlTextureMagFilter = 0x2800;
    private const uint GlTextureMinFilter = 0x2801;
    private const uint GlTextureWrapS = 0x2802;
    private const uint GlTextureWrapT = 0x2803;
    private const int GlLinear = 0x2601;
    private const int GlClampToEdge = 0x812F;
    private const int GlRgba8 = 0x8058;
    private const uint GlRgba = 0x1908;
    private const uint GlBgra = 0x80E1;
    private const uint GlUnsignedByte = 0x1401;
    private const uint GlUnsignedInt8888Rev = 0x8367;

    private const int MaxDeferredOrphans = 128;
    private static readonly object OrphanLock = new();
    private static readonly List<(nint CglContext, uint GlTextureId)> DeferredOrphans = [];

    private readonly object _stateLock = new();
    private readonly nint _cglContext;
    private uint _glTexture;
    private int _textureWidth;
    private int _textureHeight;
    private IDisposable? _backendTexture;

    private MacOSOpenGlGpuContext(nint cglContext) => _cglContext = cglContext;

    public static MacOSOpenGlGpuContext? TryCreateFromCurrentContext()
    {
        if (!OperatingSystem.IsMacOS())
            return null;

        var ctx = MacOSGpuNative.CGLGetCurrentContext();
        return ctx == 0 ? null : new MacOSOpenGlGpuContext(ctx);
    }

    public bool IsCurrentContext() => MacOSGpuNative.CGLGetCurrentContext() == _cglContext;

    public void DrainOrphanedResources()
    {
        if (!IsCurrentContext())
            return;

        List<uint>? matching = null;
        lock (OrphanLock)
        {
            for (var i = DeferredOrphans.Count - 1; i >= 0; i--)
            {
                if (DeferredOrphans[i].CglContext == _cglContext)
                {
                    matching ??= [];
                    matching.Add(DeferredOrphans[i].GlTextureId);
                    DeferredOrphans.RemoveAt(i);
                }
            }
        }

        if (matching is null)
            return;

        for (var i = 0; i < matching.Count; i++)
        {
            var id = matching[i];
            if (id != 0)
                MacOSGpuNative.glDeleteTextures(1, &id);
        }
    }

    public IDisposable? UploadFrame(MacOSRawSnapshot snapshot, MacOSSkiaBridge bridge, object grContext, out bool reallocated)
    {
        reallocated = false;
        try
        {
            lock (_stateLock)
            {
                if (!IsCurrentContext() || snapshot.IsDisposed)
                    return null;

                DrainOrphanedResources();

                int prevActiveTexture = 0;
                int prevTextureBinding = 0;
                int prevUnpackRowLength = 0;
                int prevUnpackAlignment = 4;
                int prevUnpackBuffer = 0;
                MacOSGpuNative.glGetIntegerv(GlActiveTexture, &prevActiveTexture);
                MacOSGpuNative.glActiveTexture(GlTexture0);
                MacOSGpuNative.glGetIntegerv(GlTextureBinding2D, &prevTextureBinding);
                MacOSGpuNative.glGetIntegerv(GlUnpackRowLength, &prevUnpackRowLength);
                MacOSGpuNative.glGetIntegerv(GlUnpackAlignment, &prevUnpackAlignment);
                MacOSGpuNative.glGetIntegerv(GlPixelUnpackBufferBinding, &prevUnpackBuffer);

                while (MacOSGpuNative.glGetError() != 0)
                {
                }

                if (prevUnpackBuffer != 0)
                    MacOSGpuNative.glBindBuffer(GlPixelUnpackBuffer, 0);

                var needsAllocate = _glTexture == 0 ||
                    _textureWidth != snapshot.PixelWidth ||
                    _textureHeight != snapshot.PixelHeight ||
                    _backendTexture is null;

                if (_glTexture == 0)
                {
                    uint tex = 0;
                    MacOSGpuNative.glGenTextures(1, &tex);
                    _glTexture = tex;
                }

                MacOSGpuNative.glBindTexture(GlTexture2D, _glTexture);
                if (needsAllocate)
                {
                    MacOSGpuNative.glTexParameteri(GlTexture2D, GlTextureMinFilter, GlLinear);
                    MacOSGpuNative.glTexParameteri(GlTexture2D, GlTextureMagFilter, GlLinear);
                    MacOSGpuNative.glTexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
                    MacOSGpuNative.glTexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);
                }

                var rowPixels = snapshot.BytesPerRow / 4;
                MacOSGpuNative.glPixelStorei(GlUnpackAlignment, 4);
                MacOSGpuNative.glPixelStorei(GlUnpackRowLength, rowPixels == snapshot.PixelWidth ? 0 : rowPixels);

                var pixelFormat = snapshot.IsBgra ? GlBgra : GlRgba;
                var pixelType = snapshot.IsBgra ? GlUnsignedInt8888Rev : GlUnsignedByte;

                if (needsAllocate)
                {
                    MacOSGpuNative.glTexImage2D(
                        GlTexture2D,
                        0,
                        GlRgba8,
                        snapshot.PixelWidth,
                        snapshot.PixelHeight,
                        0,
                        pixelFormat,
                        pixelType,
                        snapshot.DataPointer);
                }
                else
                {
                    MacOSGpuNative.glTexSubImage2D(
                        GlTexture2D,
                        0,
                        0,
                        0,
                        snapshot.PixelWidth,
                        snapshot.PixelHeight,
                        pixelFormat,
                        pixelType,
                        snapshot.DataPointer);
                }

                var glError = MacOSGpuNative.glGetError();

                if (prevUnpackBuffer != 0)
                    MacOSGpuNative.glBindBuffer(GlPixelUnpackBuffer, (uint)prevUnpackBuffer);
                MacOSGpuNative.glPixelStorei(GlUnpackRowLength, prevUnpackRowLength);
                MacOSGpuNative.glPixelStorei(GlUnpackAlignment, prevUnpackAlignment);
                MacOSGpuNative.glBindTexture(GlTexture2D, (uint)prevTextureBinding);
                MacOSGpuNative.glActiveTexture((uint)prevActiveTexture);
                bridge.ResetTextureBinding(grContext);

                if (glError != 0 || _glTexture == 0)
                    return null;

                if (needsAllocate)
                {
                    reallocated = true;
                    _backendTexture?.Dispose();
                    _backendTexture = bridge.CreateGlBackendTexture(snapshot.PixelWidth, snapshot.PixelHeight, _glTexture);
                    _textureWidth = _backendTexture is not null ? snapshot.PixelWidth : 0;
                    _textureHeight = _backendTexture is not null ? snapshot.PixelHeight : 0;
                }

                return _backendTexture;
            }
        }
        finally
        {
            snapshot.Dispose();
        }
    }

    public void DestroyResources(bool contextIsCurrent)
    {
        IDisposable? backendTexture;
        uint tex;
        lock (_stateLock)
        {
            backendTexture = _backendTexture;
            _backendTexture = null;
            _textureWidth = 0;
            _textureHeight = 0;
            tex = _glTexture;
            _glTexture = 0;
        }

        backendTexture?.Dispose();
        if (tex == 0)
            return;

        if (contextIsCurrent && IsCurrentContext())
        {
            MacOSGpuNative.glDeleteTextures(1, &tex);
        }
        else
        {
            lock (OrphanLock)
            {
                if (DeferredOrphans.Count >= MaxDeferredOrphans)
                    DeferredOrphans.RemoveAt(0);
                DeferredOrphans.Add((_cglContext, tex));
            }
        }
    }

    public void Dispose() => DestroyResources(contextIsCurrent: IsCurrentContext());
}

internal static unsafe class MacOSGpuNative
{
    private const int VmRegionBasicInfo64 = 9;
    private const uint VmRegionBasicInfoCount64 = 9;

    private static nint s_mtlTextureDescriptorClass;

    public static nint GetMtlTextureDescriptorClass()
    {
        var cls = Volatile.Read(ref s_mtlTextureDescriptorClass);
        if (cls != 0)
            return cls;

        cls = objc_getClass("MTLTextureDescriptor");
        if (cls != 0)
            Volatile.Write(ref s_mtlTextureDescriptorClass, cls);
        return cls;
    }
    public static readonly nint SelRetain = sel_registerName("retain");
    public static readonly nint SelRelease = sel_registerName("release");
    public static readonly nint SelCount = sel_registerName("count");
    public static readonly nint SelObjectAtIndex = sel_registerName("objectAtIndex:");
    public static readonly nint SelRegistryId = sel_registerName("registryID");
    public static readonly nint SelMinimumLinearTextureAlignmentForPixelFormat =
        sel_registerName("minimumLinearTextureAlignmentForPixelFormat:");
    public static readonly nint SelNewBufferWithBytesNoCopyLengthOptionsDeallocator =
        sel_registerName("newBufferWithBytesNoCopy:length:options:deallocator:");
    public static readonly nint SelTexture2DDescriptorWithPixelFormatWidthHeightMipmapped =
        sel_registerName("texture2DDescriptorWithPixelFormat:width:height:mipmapped:");
    public static readonly nint SelSetUsage = sel_registerName("setUsage:");
    public static readonly nint SelSetStorageMode = sel_registerName("setStorageMode:");
    public static readonly nint SelNewTextureWithDescriptor = sel_registerName("newTextureWithDescriptor:");
    public static readonly nint SelNewTextureWithDescriptorOffsetBytesPerRow =
        sel_registerName("newTextureWithDescriptor:offset:bytesPerRow:");
    public static readonly nint SelReplaceRegionMipmapLevelWithBytesBytesPerRow =
        sel_registerName("replaceRegion:mipmapLevel:withBytes:bytesPerRow:");

    [StructLayout(LayoutKind.Sequential)]
    public readonly struct MtlRegion(nuint x, nuint y, nuint z, nuint width, nuint height, nuint depth)
    {
        public readonly nuint OriginX = x;
        public readonly nuint OriginY = y;
        public readonly nuint OriginZ = z;
        public readonly nuint Width = width;
        public readonly nuint Height = height;
        public readonly nuint Depth = depth;
    }

    public static void RetainObjC(nint obj)
    {
        if (obj != 0)
            _ = SendIntPtr(obj, SelRetain);
    }

    public static void ReleaseObjC(nint obj)
    {
        if (obj != 0)
            SendVoid(obj, SelRelease);
    }

    public static bool IsVmRegionAtLeast(nuint pointerAddress, nuint requiredBytes)
    {
        var regionAddress = pointerAddress;
        nuint regionSize = 0;
        var info = stackalloc uint[(int)VmRegionBasicInfoCount64];
        var infoCount = VmRegionBasicInfoCount64;
        var kr = vm_region_64(
            task_self_trap(),
            ref regionAddress,
            out regionSize,
            VmRegionBasicInfo64,
            info,
            ref infoCount,
            out _);

        if (kr != 0 || pointerAddress < regionAddress)
            return false;

        var offset = pointerAddress - regionAddress;
        return regionSize >= offset && (regionSize - offset) >= requiredBytes;
    }

    [DllImport("/usr/lib/libobjc.A.dylib")]
    public static extern nint objc_getClass(string name);

    [DllImport("/usr/lib/libobjc.A.dylib")]
    public static extern nint sel_registerName(string name);

    [DllImport("/usr/lib/libobjc.A.dylib")]
    public static extern nint objc_autoreleasePoolPush();

    [DllImport("/usr/lib/libobjc.A.dylib")]
    public static extern void objc_autoreleasePoolPop(nint pool);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern nint SendIntPtr(nint receiver, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern void SendVoid(nint receiver, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern nuint SendNUInt(nint receiver, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern ulong SendUInt64(nint receiver, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern nuint SendNUIntNUInt(nint receiver, nint selector, nuint arg1);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern nint SendIntPtrNUInt(nint receiver, nint selector, nuint arg1);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern nint SendIntPtrIntPtr(nint receiver, nint selector, nint arg1);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern void SendVoidNUInt(nint receiver, nint selector, nuint arg1);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern nint SendIntPtrNewBufferNoCopy(
        nint receiver,
        nint selector,
        nint pointer,
        nuint length,
        nuint options,
        nint deallocator);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern nint SendIntPtrTexDesc2D(
        nint receiver,
        nint selector,
        nuint pixelFormat,
        nuint width,
        nuint height,
        byte mipmapped);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern nint SendIntPtrNewTextureFromBuffer(
        nint receiver,
        nint selector,
        nint descriptor,
        nuint offset,
        nuint bytesPerRow);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    public static extern void SendVoidReplaceRegion(
        nint receiver,
        nint selector,
        MtlRegion region,
        nuint mipmapLevel,
        nint withBytes,
        nuint bytesPerRow);

    [DllImport("/System/Library/Frameworks/Metal.framework/Metal")]
    public static extern nint MTLCreateSystemDefaultDevice();

    [DllImport("/System/Library/Frameworks/Metal.framework/Metal")]
    public static extern nint MTLCopyAllDevices();

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    public static extern nint CFRetain(nint cf);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    public static extern void CFRelease(nint cf);

    [DllImport("/usr/lib/libSystem.B.dylib")]
    public static extern int getpagesize();

    [DllImport("/usr/lib/libSystem.B.dylib")]
    public static extern uint task_self_trap();

    [DllImport("/usr/lib/libSystem.B.dylib")]
    public static extern int vm_region_64(
        uint targetTask,
        ref nuint address,
        out nuint size,
        int flavor,
        uint* info,
        ref uint infoCount,
        out uint objectName);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/OpenGL")]
    public static extern nint CGLGetCurrentContext();

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern void glGenTextures(int n, uint* textures);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern void glDeleteTextures(int n, uint* textures);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern void glBindTexture(uint target, uint texture);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern void glBindBuffer(uint target, uint buffer);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern void glTexParameteri(uint target, uint pname, int param);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern void glPixelStorei(uint pname, int param);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern void glTexImage2D(
        uint target,
        int level,
        int internalFormat,
        int width,
        int height,
        int border,
        uint format,
        uint type,
        nint pixels);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern void glTexSubImage2D(
        uint target,
        int level,
        int xoffset,
        int yoffset,
        int width,
        int height,
        uint format,
        uint type,
        nint pixels);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern void glActiveTexture(uint texture);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern void glGetIntegerv(uint pname, int* data);

    [DllImport("/System/Library/Frameworks/OpenGL.framework/Versions/A/Libraries/libGL.dylib")]
    public static extern uint glGetError();
}
