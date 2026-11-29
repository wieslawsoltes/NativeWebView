#if WINDOWS
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Media;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace NativeWebView.Platform.Windows;

/// <summary>
/// Dynamically binds Avalonia.Skia and SkiaSharp APIs into compiled delegates once per process
/// so NativeWebView.Platform.Windows avoids a compile-time package dependency on Avalonia.Skia / SkiaSharp.
/// </summary>
internal sealed class SkiaAngleBridge
{
    private const uint GlTexture2D = 0x0DE1;
    private const uint GlRgba8 = 0x8058;
    private const uint GrGlBackendStateTextureBinding = 0x0008;

    private static readonly object Sync = new();
    private static bool s_initialized;
    private static SkiaAngleBridge? s_instance;

    private readonly Type _leaseFeatureType;
    private readonly Func<object, IDisposable> _lease;
    private readonly Func<IDisposable, object?> _getGrContext;
    private readonly Func<IDisposable, object?> _getSkCanvas;
    private readonly Func<IDisposable, double> _getCurrentOpacity;
    private readonly Func<object, bool> _isOpenGlBackend;
    private readonly Action<object, uint> _resetContext;
    private readonly Func<int, int, uint, IDisposable> _createGlBackendTexture;
    private readonly Func<object, object, IDisposable?> _createBorrowedImage;
    private readonly Action<object, object, float, float, float, float, float, float, float, float, object?> _drawImageLinear;
    private readonly Func<byte, IDisposable> _createAlphaPaint;
    private readonly Action<object, byte> _setPaintAlpha;

    private SkiaAngleBridge(
        Type leaseFeatureType,
        Func<object, IDisposable> lease,
        Func<IDisposable, object?> getGrContext,
        Func<IDisposable, object?> getSkCanvas,
        Func<IDisposable, double> getCurrentOpacity,
        Func<object, bool> isOpenGlBackend,
        Action<object, uint> resetContext,
        Func<int, int, uint, IDisposable> createGlBackendTexture,
        Func<object, object, IDisposable?> createBorrowedImage,
        Action<object, object, float, float, float, float, float, float, float, float, object?> drawImageLinear,
        Func<byte, IDisposable> createAlphaPaint,
        Action<object, byte> setPaintAlpha)
    {
        _leaseFeatureType = leaseFeatureType;
        _lease = lease;
        _getGrContext = getGrContext;
        _getSkCanvas = getSkCanvas;
        _getCurrentOpacity = getCurrentOpacity;
        _isOpenGlBackend = isOpenGlBackend;
        _resetContext = resetContext;
        _createGlBackendTexture = createGlBackendTexture;
        _createBorrowedImage = createBorrowedImage;
        _drawImageLinear = drawImageLinear;
        _createAlphaPaint = createAlphaPaint;
        _setPaintAlpha = setPaintAlpha;
    }

    public static SkiaAngleBridge? TryGet()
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
        if (grContext is null || skCanvas is null || !_isOpenGlBackend(grContext))
        {
            rawLease.Dispose();
            return false;
        }

        lease = new SkiaLease(rawLease, grContext, skCanvas, _getCurrentOpacity(rawLease));
        return true;
    }

    public void ResetTextureBinding(object grContext) => _resetContext(grContext, GrGlBackendStateTextureBinding);

    public IDisposable CreateGlBackendTexture(int width, int height, uint glTextureId) =>
        _createGlBackendTexture(width, height, glTextureId);

    public IDisposable? CreateBorrowedImage(object grContext, object backendTexture) =>
        _createBorrowedImage(grContext, backendTexture);

    public void DrawImageLinear(
        object skCanvas,
        object skImage,
        float srcWidth,
        float srcHeight,
        float dstWidth,
        float dstHeight,
        object? paint) =>
        _drawImageLinear(skCanvas, skImage, 0f, 0f, srcWidth, srcHeight, 0f, 0f, dstWidth, dstHeight, paint);

    public IDisposable CreateAlphaPaint(byte alpha) => _createAlphaPaint(alpha);

    public void SetPaintAlpha(object paint, byte alpha) => _setPaintAlpha(paint, alpha);

    internal readonly struct SkiaLease(IDisposable rawLease, object grContext, object skCanvas, double currentOpacity) : IDisposable
    {
        public object GrContext { get; } = grContext;
        public object SkCanvas { get; } = skCanvas;
        public double CurrentOpacity { get; } = currentOpacity;

        public void Dispose() => rawLease.Dispose();
    }

    private static SkiaAngleBridge? TryCreate()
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
            var skColorStructType = skiaSharp.GetType("SkiaSharp.SKColor");

            if (leaseFeatureType is null || leaseType is null || grContextType is null || grBackendType is null ||
                grGlTextureInfoType is null || grBackendTextureType is null || grSurfaceOriginType is null ||
                skCanvasType is null || skImageType is null || skColorType is null || skAlphaType is null ||
                skRectType is null || skSamplingOptionsType is null || skFilterModeType is null ||
                skPaintType is null || skColorStructType is null)
                return null;

            // ISkiaSharpApiLeaseFeature.Lease()
            var leaseMethod = leaseFeatureType.GetMethod("Lease", Type.EmptyTypes);
            var grContextProp = leaseType.GetProperty("GrContext")?.GetGetMethod();
            var skCanvasProp = leaseType.GetProperty("SkCanvas")?.GetGetMethod();
            var opacityProp = leaseType.GetProperty("CurrentOpacity")?.GetGetMethod();
            var backendProp = grContextType.GetProperty("Backend")?.GetGetMethod();
            var resetMethod = grContextType.GetMethod("ResetContext", [typeof(uint)]);
            var glInfoCtor = grGlTextureInfoType.GetConstructor([typeof(uint), typeof(uint), typeof(uint)]);
            var backendTexCtor = grBackendTextureType.GetConstructor([typeof(int), typeof(int), typeof(bool), grGlTextureInfoType]);
            var fromTextureMethod = skImageType.GetMethod("FromTexture",
                [grContextType, grBackendTextureType, grSurfaceOriginType, skColorType, skAlphaType]);
            var rectCtor = skRectType.GetConstructor([typeof(float), typeof(float), typeof(float), typeof(float)]);
            var samplingCtor = skSamplingOptionsType.GetConstructor([skFilterModeType]);
            var drawImageMethod = skCanvasType.GetMethod("DrawImage",
                [skImageType, skRectType, skRectType, skSamplingOptionsType, skPaintType]);
            var paintCtor = skPaintType.GetConstructor(Type.EmptyTypes);
            var paintColorProp = skPaintType.GetProperty("Color")?.GetSetMethod();
            var colorCtor = skColorStructType.GetConstructor([typeof(byte), typeof(byte), typeof(byte), typeof(byte)]);

            if (leaseMethod is null || grContextProp is null || skCanvasProp is null || opacityProp is null ||
                backendProp is null || resetMethod is null || glInfoCtor is null ||
                backendTexCtor is null || fromTextureMethod is null || rectCtor is null || samplingCtor is null ||
                drawImageMethod is null || paintCtor is null || paintColorProp is null || colorCtor is null)
                return null;

            var openGlBackend = Enum.Parse(grBackendType, "OpenGL", ignoreCase: true);
            var topLeftOrigin = Enum.Parse(grSurfaceOriginType, "TopLeft");
            var rgba8888Color = Enum.Parse(skColorType, "Rgba8888");
            var premulAlpha = Enum.Parse(skAlphaType, "Premul");
            var linearFilter = Enum.Parse(skFilterModeType, "Linear");
            var linearSampling = samplingCtor.Invoke([linearFilter])!;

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
            var isOpenGlDel = Expression.Lambda<Func<object, bool>>(
                Expression.Equal(
                    Expression.Call(Expression.Convert(pGr, grContextType), backendProp),
                    Expression.Constant(openGlBackend, grBackendType)),
                pGr).Compile();

            var pFlags = Expression.Parameter(typeof(uint), "flags");
            var resetDel = Expression.Lambda<Action<object, uint>>(
                Expression.Call(Expression.Convert(pGr, grContextType), resetMethod, pFlags),
                pGr, pFlags).Compile();

            var pW = Expression.Parameter(typeof(int), "w");
            var pH = Expression.Parameter(typeof(int), "h");
            var pTexId = Expression.Parameter(typeof(uint), "texId");
            var createBackendTexDel = Expression.Lambda<Func<int, int, uint, IDisposable>>(
                Expression.Convert(
                    Expression.New(backendTexCtor, pW, pH, Expression.Constant(false),
                        Expression.New(glInfoCtor, Expression.Constant(GlTexture2D), pTexId, Expression.Constant(GlRgba8))),
                    typeof(IDisposable)),
                pW, pH, pTexId).Compile();

            var pBt = Expression.Parameter(typeof(object), "bt");
            var createImageDel = Expression.Lambda<Func<object, object, IDisposable?>>(
                Expression.Convert(
                    Expression.Call(fromTextureMethod,
                        Expression.Convert(pGr, grContextType),
                        Expression.Convert(pBt, grBackendTextureType),
                        Expression.Constant(topLeftOrigin, grSurfaceOriginType),
                        Expression.Constant(rgba8888Color, skColorType),
                        Expression.Constant(premulAlpha, skAlphaType)),
                    typeof(IDisposable)),
                pGr, pBt).Compile();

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

            var setPaintAlphaDel = Expression.Lambda<Action<object, byte>>(
                Expression.Call(
                    Expression.Convert(pPaint, skPaintType),
                    paintColorProp,
                    Expression.New(colorCtor, Expression.Constant((byte)255), Expression.Constant((byte)255), Expression.Constant((byte)255), pAlpha)),
                pPaint, pAlpha).Compile();

            return new SkiaAngleBridge(
                leaseFeatureType,
                leaseDel,
                getGrContextDel,
                getSkCanvasDel,
                getOpacityDel,
                isOpenGlDel,
                resetDel,
                createBackendTexDel,
                createImageDel,
                drawImageDel,
                createPaintDel,
                setPaintAlphaDel);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Wraps Avalonia's active ANGLE EGL display/context and its underlying ID3D11Device so WGC frames
/// can be captured directly on ANGLE's device and aliased into GL textures without GPU copies.
/// </summary>
internal sealed unsafe class AngleEglD3D11Context : IDisposable
{
    private const int EglExtensions = 0x3055;
    private const int EglDeviceExt = 0x322C;
    private const int EglD3D11DeviceAngle = 0x33A1;
    private const uint EglD3D11TextureAngle = 0x3484;
    private const int EglD3D11TextureArraySliceAngle = 0x3493;
    private const int EglImagePreservedKhr = 0x30D2;
    private const int EglNone = 0x3038;

    private const uint GlRenderer = 0x1F01;
    private const uint GlExtensions = 0x1F03;
    private const uint GlTexture2D = 0x0DE1;
    private const uint GlTexture0 = 0x84C0;
    private const uint GlActiveTexture = 0x84E0;
    private const uint GlTextureBinding2D = 0x8069;
    private const uint GlTextureMagFilter = 0x2800;
    private const uint GlTextureMinFilter = 0x2801;
    private const uint GlTextureWrapS = 0x2802;
    private const uint GlTextureWrapT = 0x2803;
    private const int GlLinear = 0x2601;
    private const int GlClampToEdge = 0x812F;

    private const int GetImmediateContextSlot = 40;
    private const int SetMultithreadProtectedSlot = 5;
    private const int GetInterfaceSlot = 3;
    private const int GetTexture2DDescSlot = 10;

    private static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid D3D11Multithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
    private static readonly Guid D3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid Direct3DDxgiInterfaceAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");

    private static readonly string[] SoftwareRendererMarkers =
    [
        "swiftshader",
        "llvmpipe",
        "softpipe",
        "lavapipe",
        "software rasterizer",
        "microsoft basic render",
        "warp",
    ];

    private const int MaxDeferredOrphans = 256;
    private static readonly object OrphanLock = new();
    private static readonly List<OrphanGlResource> DeferredOrphans = [];

    private readonly delegate* unmanaged[Stdcall]<nint> _eglGetCurrentDisplay;
    private readonly delegate* unmanaged[Stdcall]<nint> _eglGetCurrentContext;
    private readonly delegate* unmanaged[Stdcall]<nint, nint, uint, nint, int*, nint> _eglCreateImageKhr;
    private readonly delegate* unmanaged[Stdcall]<nint, nint, uint> _eglDestroyImageKhr;
    private readonly delegate* unmanaged[Stdcall]<int, uint*, void> _glGenTextures;
    private readonly delegate* unmanaged[Stdcall]<int, uint*, void> _glDeleteTextures;
    private readonly delegate* unmanaged[Stdcall]<uint, uint, void> _glBindTexture;
    private readonly delegate* unmanaged[Stdcall]<uint, uint, int, void> _glTexParameteri;
    private readonly delegate* unmanaged[Stdcall]<uint, void> _glActiveTexture;
    private readonly delegate* unmanaged[Stdcall]<uint, int*, void> _glGetIntegerv;
    private readonly delegate* unmanaged[Stdcall]<uint> _glGetError;
    private readonly delegate* unmanaged[Stdcall]<uint, nint, void> _glEglImageTargetTexture2DOes;

    private nint _d3d11Device;

    private AngleEglD3D11Context(
        nint eglDisplay,
        nint eglContext,
        nint d3d11Device,
        delegate* unmanaged[Stdcall]<nint> eglGetCurrentDisplay,
        delegate* unmanaged[Stdcall]<nint> eglGetCurrentContext,
        delegate* unmanaged[Stdcall]<nint, nint, uint, nint, int*, nint> eglCreateImageKhr,
        delegate* unmanaged[Stdcall]<nint, nint, uint> eglDestroyImageKhr,
        delegate* unmanaged[Stdcall]<int, uint*, void> glGenTextures,
        delegate* unmanaged[Stdcall]<int, uint*, void> glDeleteTextures,
        delegate* unmanaged[Stdcall]<uint, uint, void> glBindTexture,
        delegate* unmanaged[Stdcall]<uint, uint, int, void> glTexParameteri,
        delegate* unmanaged[Stdcall]<uint, void> glActiveTexture,
        delegate* unmanaged[Stdcall]<uint, int*, void> glGetIntegerv,
        delegate* unmanaged[Stdcall]<uint> glGetError,
        delegate* unmanaged[Stdcall]<uint, nint, void> glEglImageTargetTexture2DOes)
    {
        EglDisplay = eglDisplay;
        EglContext = eglContext;
        _d3d11Device = d3d11Device;
        _eglGetCurrentDisplay = eglGetCurrentDisplay;
        _eglGetCurrentContext = eglGetCurrentContext;
        _eglCreateImageKhr = eglCreateImageKhr;
        _eglDestroyImageKhr = eglDestroyImageKhr;
        _glGenTextures = glGenTextures;
        _glDeleteTextures = glDeleteTextures;
        _glBindTexture = glBindTexture;
        _glTexParameteri = glTexParameteri;
        _glActiveTexture = glActiveTexture;
        _glGetIntegerv = glGetIntegerv;
        _glGetError = glGetError;
        _glEglImageTargetTexture2DOes = glEglImageTargetTexture2DOes;
    }

    public nint EglDisplay { get; }
    public nint EglContext { get; }

    /// <summary>
    /// Must be called on Avalonia's render thread while holding an active <see cref="SkiaAngleBridge.SkiaLease"/>.
    /// </summary>
    public static AngleEglD3D11Context? TryCreateFromCurrentContext()
    {
        var angleModule = GetModuleHandleW("av_libGLESv2.dll");
        if (angleModule == 0)
            return null;

        var getProcPtr = GetProcAddress(angleModule, "EGL_GetProcAddress");
        if (getProcPtr == 0)
            getProcPtr = GetProcAddress(angleModule, "eglGetProcAddress");
        if (getProcPtr == 0)
            return null;

        var eglGetProcAddress = (delegate* unmanaged[Stdcall]<byte*, nint>)getProcPtr;

        nint Resolve(string name)
        {
            var bytes = Encoding.ASCII.GetBytes(name + "\0");
            fixed (byte* ptr = bytes)
                return eglGetProcAddress(ptr);
        }

        var pGetCurrentDisplay = Resolve("eglGetCurrentDisplay");
        var pGetCurrentContext = Resolve("eglGetCurrentContext");
        var pQueryString = Resolve("eglQueryString");
        var pQueryDisplayAttrib = Resolve("eglQueryDisplayAttribEXT");
        var pQueryDeviceAttrib = Resolve("eglQueryDeviceAttribEXT");
        var pCreateImage = Resolve("eglCreateImageKHR");
        var pDestroyImage = Resolve("eglDestroyImageKHR");
        var pGlGetString = Resolve("glGetString");
        var pGlGenTextures = Resolve("glGenTextures");
        var pGlDeleteTextures = Resolve("glDeleteTextures");
        var pGlBindTexture = Resolve("glBindTexture");
        var pGlTexParameteri = Resolve("glTexParameteri");
        var pGlActiveTexture = Resolve("glActiveTexture");
        var pGlGetIntegerv = Resolve("glGetIntegerv");
        var pGlGetError = Resolve("glGetError");
        var pGlImageTarget = Resolve("glEGLImageTargetTexture2DOES");

        if (pGetCurrentDisplay == 0 || pGetCurrentContext == 0 || pQueryString == 0 ||
            pQueryDisplayAttrib == 0 || pQueryDeviceAttrib == 0 || pCreateImage == 0 || pDestroyImage == 0 ||
            pGlGetString == 0 || pGlGenTextures == 0 || pGlDeleteTextures == 0 || pGlBindTexture == 0 ||
            pGlTexParameteri == 0 || pGlActiveTexture == 0 || pGlGetIntegerv == 0 || pGlGetError == 0 ||
            pGlImageTarget == 0)
            return null;

        var eglGetCurrentDisplay = (delegate* unmanaged[Stdcall]<nint>)pGetCurrentDisplay;
        var eglGetCurrentContext = (delegate* unmanaged[Stdcall]<nint>)pGetCurrentContext;
        var eglQueryString = (delegate* unmanaged[Stdcall]<nint, int, nint>)pQueryString;
        var glGetString = (delegate* unmanaged[Stdcall]<uint, nint>)pGlGetString;

        var display = eglGetCurrentDisplay();
        var context = eglGetCurrentContext();
        if (display == 0 || context == 0)
            return null;

        var eglExts = Marshal.PtrToStringAnsi(eglQueryString(display, EglExtensions));
        if (!ContainsExtension(eglExts, "EGL_ANGLE_image_d3d11_texture") ||
            !ContainsExtension(eglExts, "EGL_KHR_image_base"))
            return null;

        var glExts = Marshal.PtrToStringAnsi(glGetString(GlExtensions));
        if (!ContainsExtension(glExts, "GL_OES_EGL_image"))
            return null;

        var glRenderer = Marshal.PtrToStringAnsi(glGetString(GlRenderer));
        if (string.IsNullOrWhiteSpace(glRenderer))
            return null;

        for (var i = 0; i < SoftwareRendererMarkers.Length; i++)
        {
            if (glRenderer.Contains(SoftwareRendererMarkers[i], StringComparison.OrdinalIgnoreCase))
                return null;
        }

        nint eglDevice = 0;
        nint d3d11Device = 0;
        var queryDisplayAttrib = (delegate* unmanaged[Stdcall]<nint, int, nint*, uint>)pQueryDisplayAttrib;
        var queryDeviceAttrib = (delegate* unmanaged[Stdcall]<nint, int, nint*, uint>)pQueryDeviceAttrib;
        if (queryDisplayAttrib(display, EglDeviceExt, &eglDevice) == 0 || eglDevice == 0)
            return null;
        if (queryDeviceAttrib(eglDevice, EglD3D11DeviceAngle, &d3d11Device) == 0 || d3d11Device == 0)
            return null;

        // Retain our own reference to ANGLE's ID3D11Device and enable multithread protection on its immediate context
        // because WGC's free-threaded frame pool accesses the device from its capture thread.
        Marshal.AddRef(d3d11Device);
        try
        {
            if (!TryEnableMultithreadProtection(d3d11Device))
            {
                Marshal.Release(d3d11Device);
                return null;
            }
        }
        catch
        {
            Marshal.Release(d3d11Device);
            throw;
        }

        return new AngleEglD3D11Context(
            display,
            context,
            d3d11Device,
            eglGetCurrentDisplay,
            eglGetCurrentContext,
            (delegate* unmanaged[Stdcall]<nint, nint, uint, nint, int*, nint>)pCreateImage,
            (delegate* unmanaged[Stdcall]<nint, nint, uint>)pDestroyImage,
            (delegate* unmanaged[Stdcall]<int, uint*, void>)pGlGenTextures,
            (delegate* unmanaged[Stdcall]<int, uint*, void>)pGlDeleteTextures,
            (delegate* unmanaged[Stdcall]<uint, uint, void>)pGlBindTexture,
            (delegate* unmanaged[Stdcall]<uint, uint, int, void>)pGlTexParameteri,
            (delegate* unmanaged[Stdcall]<uint, void>)pGlActiveTexture,
            (delegate* unmanaged[Stdcall]<uint, int*, void>)pGlGetIntegerv,
            (delegate* unmanaged[Stdcall]<uint>)pGlGetError,
            (delegate* unmanaged[Stdcall]<uint, nint, void>)pGlImageTarget);
    }

    public bool IsCurrentContext() =>
        _eglGetCurrentDisplay() == EglDisplay && _eglGetCurrentContext() == EglContext;

    public IDirect3DDevice CreateCaptureDevice()
    {
        var device = _d3d11Device;
        if (device == 0)
            throw new ObjectDisposedException(nameof(AngleEglD3D11Context));

        var dxgiGuid = DxgiDevice;
        D3D11CaptureDevice.Check(Marshal.QueryInterface(device, in dxgiGuid, out var dxgiDevice), "Query ANGLE IDXGIDevice");
        try
        {
            D3D11CaptureDevice.Check(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out var inspectable), "Create WinRT capture device from ANGLE");
            try
            {
                return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            }
            finally
            {
                Marshal.Release(inspectable);
            }
        }
        finally
        {
            Marshal.Release(dxgiDevice);
        }
    }

    public static bool TryExtractD3D11Texture(IDirect3DSurface surface, out nint d3dTexture, out int width, out int height)
    {
        d3dTexture = 0;
        width = 0;
        height = 0;
        nint access = 0;
        try
        {
            var accessGuid = Direct3DDxgiInterfaceAccess;
            if (surface is IWinRTObject winRtObject)
            {
                var nativeObject = winRtObject.NativeObject;
                if (Marshal.QueryInterface(nativeObject.ThisPtr, in accessGuid, out access) != 0)
                    return false;
                GC.KeepAlive(nativeObject);
            }
            else
            {
                using var marshaler = MarshalInterface<IDirect3DSurface>.CreateMarshaler(surface);
                if (Marshal.QueryInterface(marshaler.ThisPtr, in accessGuid, out access) != 0)
                    return false;
            }

            var texGuid = D3D11Texture2D;
            nint tex = 0;
            var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)access)[GetInterfaceSlot];
            if (getInterface(access, &texGuid, &tex) != 0 || tex == 0)
                return false;

            TextureDescription desc;
            var getDesc = (delegate* unmanaged[Stdcall]<nint, TextureDescription*, void>)(*(nint**)tex)[GetTexture2DDescSlot];
            getDesc(tex, &desc);
            width = (int)desc.Width;
            height = (int)desc.Height;
            if (width <= 0 || height <= 0)
            {
                Marshal.Release(tex);
                return false;
            }

            d3dTexture = tex;
            return true;
        }
        finally
        {
            if (access != 0)
                Marshal.Release(access);
        }
    }

    /// <summary>
    /// Creates an EGLImage + GL_TEXTURE_2D alias for <paramref name="d3dTexture"/> on the current ANGLE context.
    /// Takes ownership of one COM reference to <paramref name="d3dTexture"/> (calls AddRef).
    /// </summary>
    public AliasedGlTexture? CreateAliasedTexture(nint d3dTexture, int width, int height, SkiaAngleBridge bridge, object grContext)
    {
        if (!IsCurrentContext())
            return null;

        // Clear any pre-existing GL error so our error check reflects only the aliasing sequence.
        while (_glGetError() != 0)
        {
        }

        var attrs = stackalloc int[5]
        {
            EglD3D11TextureArraySliceAngle, 0,
            EglImagePreservedKhr, 1,
            EglNone,
        };
        var eglImage = _eglCreateImageKhr(EglDisplay, 0, EglD3D11TextureAngle, d3dTexture, attrs);
        if (eglImage == 0)
            return null;

        int previousActiveTexture = 0;
        int previousTextureBinding = 0;
        _glGetIntegerv(GlActiveTexture, &previousActiveTexture);
        _glActiveTexture(GlTexture0);
        _glGetIntegerv(GlTextureBinding2D, &previousTextureBinding);

        uint glTexture = 0;
        _glGenTextures(1, &glTexture);
        _glBindTexture(GlTexture2D, glTexture);
        _glTexParameteri(GlTexture2D, GlTextureMinFilter, GlLinear);
        _glTexParameteri(GlTexture2D, GlTextureMagFilter, GlLinear);
        _glTexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
        _glTexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);
        _glEglImageTargetTexture2DOes(GlTexture2D, eglImage);
        var glError = _glGetError();

        _glBindTexture(GlTexture2D, (uint)previousTextureBinding);
        _glActiveTexture((uint)previousActiveTexture);
        bridge.ResetTextureBinding(grContext);

        if (glError != 0 || glTexture == 0)
        {
            if (glTexture != 0)
                _glDeleteTextures(1, &glTexture);
            _eglDestroyImageKhr(EglDisplay, eglImage);
            return null;
        }

        IDisposable backendTexture;
        try
        {
            backendTexture = bridge.CreateGlBackendTexture(width, height, glTexture);
        }
        catch
        {
            _glDeleteTextures(1, &glTexture);
            _eglDestroyImageKhr(EglDisplay, eglImage);
            return null;
        }

        Marshal.AddRef(d3dTexture);
        return new AliasedGlTexture(d3dTexture, eglImage, glTexture, width, height, backendTexture);
    }

    public void DestroyAliasedTexture(AliasedGlTexture alias, bool contextIsCurrent)
    {
        alias.BackendTexture.Dispose();
        var (eglImage, glTexture) = alias.TakeGlHandles();
        if (contextIsCurrent && IsCurrentContext())
        {
            if (glTexture != 0)
                _glDeleteTextures(1, &glTexture);
            if (eglImage != 0)
                _eglDestroyImageKhr(EglDisplay, eglImage);
        }
        else if (glTexture != 0 || eglImage != 0)
        {
            // Defer deletion until the next render pass on this EGL display/context so hiding a visual
            // (e.g., Opacity = 0 or switching tabs) never leaks EGLImages or GL texture handles.
            lock (OrphanLock)
            {
                if (DeferredOrphans.Count >= MaxDeferredOrphans)
                    DeferredOrphans.RemoveAt(0);
                DeferredOrphans.Add(new OrphanGlResource(EglDisplay, EglContext, eglImage, glTexture));
            }
        }
        alias.ReleaseD3DTexture();
    }

    public void DrainOrphanedResources()
    {
        if (!IsCurrentContext())
            return;

        List<OrphanGlResource>? matching = null;
        lock (OrphanLock)
        {
            for (var i = DeferredOrphans.Count - 1; i >= 0; i--)
            {
                var entry = DeferredOrphans[i];
                if (entry.EglDisplay == EglDisplay && entry.EglContext == EglContext)
                {
                    matching ??= [];
                    matching.Add(entry);
                    DeferredOrphans.RemoveAt(i);
                }
            }
        }

        if (matching is null)
            return;

        for (var i = 0; i < matching.Count; i++)
        {
            var glTexture = matching[i].GlTextureId;
            if (glTexture != 0)
                _glDeleteTextures(1, &glTexture);
            if (matching[i].EglImage != 0)
                _eglDestroyImageKhr(EglDisplay, matching[i].EglImage);
        }
    }

    public void Dispose()
    {
        var device = Interlocked.Exchange(ref _d3d11Device, 0);
        if (device != 0)
            Marshal.Release(device);
    }

    private static bool TryEnableMultithreadProtection(nint d3d11Device)
    {
        nint context = 0;
        var getContext = (delegate* unmanaged[Stdcall]<nint, nint*, void>)(*(nint**)d3d11Device)[GetImmediateContextSlot];
        getContext(d3d11Device, &context);
        if (context == 0)
            return false;

        try
        {
            var multithreadGuid = D3D11Multithread;
            if (Marshal.QueryInterface(context, in multithreadGuid, out var multithread) != 0 || multithread == 0)
                return false;

            try
            {
                var setProtected = (delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)multithread)[SetMultithreadProtectedSlot];
                setProtected(multithread, 1);
                return true;
            }
            finally
            {
                Marshal.Release(multithread);
            }
        }
        finally
        {
            Marshal.Release(context);
        }
    }

    private static bool ContainsExtension(string? extensions, string name)
    {
        if (string.IsNullOrEmpty(extensions))
            return false;

        var index = 0;
        while ((index = extensions.IndexOf(name, index, StringComparison.Ordinal)) >= 0)
        {
            var startOk = index == 0 || extensions[index - 1] == ' ';
            var end = index + name.Length;
            var endOk = end == extensions.Length || extensions[end] == ' ';
            if (startOk && endOk)
                return true;
            index = end;
        }
        return false;
    }

    internal sealed class AliasedGlTexture(
        nint d3dTexture,
        nint eglImage,
        uint glTextureId,
        int width,
        int height,
        IDisposable backendTexture)
    {
        private nint _d3dTexture = d3dTexture;
        private nint _eglImage = eglImage;
        private uint _glTextureId = glTextureId;

        public nint D3DTexture => _d3dTexture;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public IDisposable BackendTexture { get; } = backendTexture;

        public (nint EglImage, uint GlTextureId) TakeGlHandles()
        {
            var image = Interlocked.Exchange(ref _eglImage, 0);
            var tex = (uint)Interlocked.Exchange(ref _glTextureId, 0);
            return (image, tex);
        }

        public void ReleaseD3DTexture()
        {
            var texture = Interlocked.Exchange(ref _d3dTexture, 0);
            if (texture != 0)
                Marshal.Release(texture);
        }
    }

    private readonly record struct OrphanGlResource(nint EglDisplay, nint EglContext, nint EglImage, uint GlTextureId);

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDescription
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality;
        public uint Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string procName);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint inspectable);
}
#endif
