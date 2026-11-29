#if WINDOWS
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace NativeWebView.Platform.Windows;

internal sealed class D3D11CaptureDevice : IDisposable
{
    private static readonly Guid DxgiFactory4 = new("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
    private static readonly Guid DxgiAdapter = new("2411e7e1-12ac-4ccf-bd14-9798e8534dc0");
    private static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid DxgiResource = new("035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
    private static readonly Guid DxgiResource1 = new("30961379-4609-4a41-998e-54fe567ee0c1");
    private static readonly Guid DxgiKeyedMutex = new("9d8e1289-d7b3-465f-8126-250e349af85d");
    private static readonly Guid D3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid D3D11Multithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
    private static readonly Guid Direct3DDxgiInterfaceAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");

    // COM method positions from d3d11.h, d3d11_4.h, dxgi.h, dxgi1_2.h, dxgi1_4.h, and the Direct3D11 WinRT interop header.
    private const int EnumAdapterByLuidSlot = 26;
    private const int CreateTexture2DSlot = 5;
    private const int SetMultithreadProtectedSlot = 5;
    private const int CopySubresourceRegionSlot = 46;
    private const int GetSharedHandleSlot = 8;
    private const int CreateSharedHandleSlot = 13;
    private const int AcquireSyncSlot = 8;
    private const int ReleaseSyncSlot = 9;
    private const int GetInterfaceSlot = 3;
    private const int FlushSlot = 111;
    private const int WaitTimeout = 258;
    private const uint DxgiSharedResourceReadWrite = 0x80000001;
    private const uint ResourceMiscSharedKeyedMutex = 0x100;
    private const uint ResourceMiscSharedNtHandle = 0x800;
    private const uint ProducerKey = 0;
    private const uint ConsumerKey = 1;

    private nint _device;
    private nint _context;
    private unsafe delegate* unmanaged[Stdcall]<nint, TextureDescription*, nint, nint*, int> _createTexture2D;
    private unsafe delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, SourceBox*, void> _copySubresourceRegion;
    private unsafe delegate* unmanaged[Stdcall]<nint, void> _flush;

    public unsafe D3D11CaptureDevice(byte[] deviceLuid)
    {
        var factoryId = DxgiFactory4;
        Check(CreateDXGIFactory1(&factoryId, out var factory), "Create DXGI factory");
        nint adapter = 0;
        try
        {
            var adapterId = DxgiAdapter;
            var enumAdapter = (delegate* unmanaged[Stdcall]<nint, long, Guid*, nint*, int>)Method(factory, EnumAdapterByLuidSlot);
            Check(enumAdapter(factory, BitConverter.ToInt64(deviceLuid), &adapterId, &adapter), "Find Avalonia's DXGI adapter");
            // D3D_DRIVER_TYPE_UNKNOWN with an explicit adapter. BGRA support is required by the capture path.
            Check(D3D11CreateDevice(adapter, 0, 0, 0x20, 0, 0, 7, out _device, 0, out _context), "Create D3D11 device");
            EnableMultithreadProtection(_context);
            _createTexture2D = (delegate* unmanaged[Stdcall]<nint, TextureDescription*, nint, nint*, int>)Method(_device, CreateTexture2DSlot);
            _copySubresourceRegion = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, SourceBox*, void>)Method(_context, CopySubresourceRegionSlot);
            _flush = (delegate* unmanaged[Stdcall]<nint, void>)Method(_context, FlushSlot);
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Release(adapter);
            Release(factory);
        }
    }

    public static string? TryGetSupportedHandleType(ICompositionGpuInterop interop)
    {
        if (SupportsKeyedMutexHandle(interop, KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle))
            return KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;
        if (SupportsKeyedMutexHandle(interop, KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle))
            return KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle;
        return null;
    }

    private static bool SupportsKeyedMutexHandle(ICompositionGpuInterop interop, string handleType) =>
        interop.SupportedImageHandleTypes.Contains(handleType) &&
        interop.GetSynchronizationCapabilities(handleType)
            .HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex);

    public IDirect3DDevice CreateCaptureDevice()
    {
        var dxgiDevice = QueryInterface(_device, DxgiDevice);
        try
        {
            Check(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out var inspectable), "Create WinRT capture device");
            try
            {
                return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            }
            finally
            {
                Release(inspectable);
            }
        }
        finally
        {
            Release(dxgiDevice);
        }
    }

    public unsafe SharedTexture CreateSharedTexture(PixelSize size, ICompositionGpuInterop interop)
    {
        var handleType = TryGetSupportedHandleType(interop)
            ?? throw new NotSupportedException("Avalonia's current renderer does not expose D3D11 shared texture interop.");
        var useNtHandle = handleType == KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle;
        var description = new TextureDescription
        {
            Width = (uint)size.Width,
            Height = (uint)size.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
            SampleCount = 1,
            BindFlags = 0x28, // D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET
            MiscFlags = useNtHandle
                ? ResourceMiscSharedKeyedMutex | ResourceMiscSharedNtHandle
                : ResourceMiscSharedKeyedMutex,
        };
        nint texture = 0;
        Check(_createTexture2D(_device, &description, 0, &texture), "Create shared D3D11 texture");
        return new SharedTexture(texture, size, interop, useNtHandle);
    }

    public unsafe bool CopyFrame(IDirect3DSurface surface, SharedTexture destination)
    {
        nint access = 0;
        nint source = 0;
        try
        {
            if (surface is IWinRTObject winRtObject)
            {
                var nativeObject = winRtObject.NativeObject;
                access = QueryInterface(nativeObject.ThisPtr, Direct3DDxgiInterfaceAccess);
                GC.KeepAlive(nativeObject);
            }
            else
            {
                using var surfaceReference = MarshalInterface<IDirect3DSurface>.CreateMarshaler(surface);
                access = QueryInterface(surfaceReference.ThisPtr, Direct3DDxgiInterfaceAccess);
            }

            var textureId = D3D11Texture2D;
            var getResource = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Method(access, GetInterfaceSlot);
            Check(getResource(access, &textureId, &source), "Open capture frame texture");

            if (!destination.TryAcquireProducer())
                return false;

            // The pool's allocation can be larger than the captured content after a resize.
            var box = new SourceBox { Right = (uint)destination.Size.Width, Bottom = (uint)destination.Size.Height, Back = 1 };
            _copySubresourceRegion(_context, destination.Texture, 0, 0, 0, 0, source, 0, &box);
            _flush(_context);
            destination.ReleaseToConsumer();
            return true;
        }
        finally
        {
            Release(source);
            Release(access);
        }
    }

    public unsafe void Dispose()
    {
        Release(_context);
        Release(_device);
        _context = _device = 0;
        _createTexture2D = null;
        _copySubresourceRegion = null;
        _flush = null;
    }

    private static unsafe void EnableMultithreadProtection(nint context)
    {
        var multithreadId = D3D11Multithread;
        if (Marshal.QueryInterface(context, in multithreadId, out var multithread) != 0)
            return;

        try
        {
            var setProtected = (delegate* unmanaged[Stdcall]<nint, int, int>)Method(multithread, SetMultithreadProtectedSlot);
            setProtected(multithread, 1);
        }
        finally
        {
            Release(multithread);
        }
    }

    private static unsafe nint Method(nint instance, int slot) => (*(nint**)instance)[slot];

    private static nint QueryInterface(nint instance, Guid id)
    {
        var hresult = Marshal.QueryInterface(instance, in id, out var result);
        if (hresult != 0)
            Check(hresult, $"Query {id}");
        return result;
    }

    private static void Release(nint instance)
    {
        if (instance != 0)
            Marshal.Release(instance);
    }

    internal static void Check(int result, string operation)
    {
        if (result != 0)
            throw new COMException($"{operation} failed (0x{result:X8}).", result);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDescription
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality;
        public uint Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SourceBox
    {
        public uint Left, Top, Front, Right, Bottom, Back;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern unsafe int CreateDXGIFactory1(Guid* id, out nint factory);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        nint featureLevels, uint featureLevelCount, uint sdkVersion, out nint device, nint featureLevel, out nint context);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint inspectable);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    internal sealed class SharedTexture : IDisposable, IAsyncDisposable
    {
        private readonly unsafe delegate* unmanaged[Stdcall]<nint, ulong, uint, int> _acquireSync;
        private readonly unsafe delegate* unmanaged[Stdcall]<nint, ulong, int> _releaseSync;
        private nint _texture;
        private nint _mutex;
        private nint _ntHandle;

        public unsafe SharedTexture(nint texture, PixelSize size, ICompositionGpuInterop interop, bool useNtHandle)
        {
            _texture = texture;
            Size = size;
            try
            {
                _mutex = QueryInterface(texture, DxgiKeyedMutex);
                _acquireSync = (delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)Method(_mutex, AcquireSyncSlot);
                _releaseSync = (delegate* unmanaged[Stdcall]<nint, ulong, int>)Method(_mutex, ReleaseSyncSlot);

                nint handle = 0;
                string handleDescriptor;
                if (useNtHandle)
                {
                    var resource1 = QueryInterface(texture, DxgiResource1);
                    try
                    {
                        var createHandle = (delegate* unmanaged[Stdcall]<nint, nint, uint, nint, nint*, int>)Method(resource1, CreateSharedHandleSlot);
                        Check(createHandle(resource1, 0, DxgiSharedResourceReadWrite, 0, &handle), "Create DXGI shared NT texture handle");
                        _ntHandle = handle;
                        handleDescriptor = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle;
                    }
                    finally
                    {
                        Release(resource1);
                    }
                }
                else
                {
                    var resource = QueryInterface(texture, DxgiResource);
                    try
                    {
                        var getHandle = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(resource, GetSharedHandleSlot);
                        Check(getHandle(resource, &handle), "Get DXGI shared texture handle");
                        handleDescriptor = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;
                    }
                    finally
                    {
                        Release(resource);
                    }
                }

                Image = interop.ImportImage(
                    new PlatformHandle(handle, handleDescriptor),
                    new PlatformGraphicsExternalImageProperties
                    {
                        Width = size.Width,
                        Height = size.Height,
                        Format = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm,
                        TopLeftOrigin = true,
                    });
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public PixelSize Size { get; }
        public nint Texture => _texture;
        public nint Mutex => _mutex;
        public ICompositionImportedGpuImage Image { get; }

        public unsafe bool TryAcquireProducer()
        {
            var acquireResult = _acquireSync(_mutex, ProducerKey, 0);
            if (acquireResult == WaitTimeout)
                return false;
            Check(acquireResult, "Acquire producer texture mutex");
            return true;
        }

        public unsafe void ReleaseToConsumer() =>
            Check(_releaseSync(_mutex, ConsumerKey), "Release texture to Avalonia");

        public Task UpdateSurfaceAsync(CompositionDrawingSurface surface) =>
            surface.UpdateWithKeyedMutexAsync(Image, ConsumerKey, ProducerKey);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Image.DisposeAsync();
            }
            finally
            {
                Dispose();
            }
        }

        public void Dispose()
        {
            if (_ntHandle != 0)
            {
                CloseHandle(_ntHandle);
                _ntHandle = 0;
            }
            Release(_mutex);
            Release(_texture);
            _mutex = 0;
            _texture = 0;
        }
    }
}
#endif
