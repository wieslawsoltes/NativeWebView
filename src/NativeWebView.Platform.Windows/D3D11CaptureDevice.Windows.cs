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
    private static readonly Guid DxgiKeyedMutex = new("9d8e1289-d7b3-465f-8126-250e349af85d");
    private static readonly Guid D3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid Direct3DDxgiInterfaceAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");

    // COM method positions from d3d11.h, dxgi.h, dxgi1_4.h, and the Direct3D11 WinRT interop header.
    private const int EnumAdapterByLuidSlot = 26;
    private const int CreateTexture2DSlot = 5;
    private const int CopySubresourceRegionSlot = 46;
    private const int GetSharedHandleSlot = 8;
    private const int AcquireSyncSlot = 8;
    private const int ReleaseSyncSlot = 9;
    private const int GetInterfaceSlot = 3;
    private const int FlushSlot = 111;
    private const int WaitTimeout = 258;
    private const uint ProducerKey = 0;
    private const uint ConsumerKey = 1;

    private nint _device;
    private nint _context;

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
        var description = new TextureDescription
        {
            Width = (uint)size.Width,
            Height = (uint)size.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
            SampleCount = 1,
            BindFlags = 0x28, // D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET
            MiscFlags = 0x100, // D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX
        };
        var createTexture = (delegate* unmanaged[Stdcall]<nint, TextureDescription*, nint, nint*, int>)Method(_device, CreateTexture2DSlot);
        nint texture = 0;
        Check(createTexture(_device, &description, 0, &texture), "Create shared D3D11 texture");
        return new SharedTexture(texture, size, interop);
    }

    public unsafe bool CopyFrame(IDirect3DSurface surface, SharedTexture destination)
    {
        using var surfaceReference = MarshalInterface<IDirect3DSurface>.CreateMarshaler(surface);
        var access = QueryInterface(surfaceReference.ThisPtr, Direct3DDxgiInterfaceAccess);
        nint source = 0;
        try
        {
            var textureId = D3D11Texture2D;
            var getResource = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Method(access, GetInterfaceSlot);
            Check(getResource(access, &textureId, &source), "Open capture frame texture");

            var acquire = (delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)Method(destination.Mutex, AcquireSyncSlot);
            var acquireResult = acquire(destination.Mutex, ProducerKey, 0);
            if (acquireResult == WaitTimeout)
                return false;
            Check(acquireResult, "Acquire producer texture mutex");

            // The pool's allocation can be larger than the captured content after a resize.
            var box = new SourceBox { Right = (uint)destination.Size.Width, Bottom = (uint)destination.Size.Height, Back = 1 };
            var copy = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, SourceBox*, void>)Method(_context, CopySubresourceRegionSlot);
            copy(_context, destination.Texture, 0, 0, 0, 0, source, 0, &box);
            ((delegate* unmanaged[Stdcall]<nint, void>)Method(_context, FlushSlot))(_context);
            var release = (delegate* unmanaged[Stdcall]<nint, ulong, int>)Method(destination.Mutex, ReleaseSyncSlot);
            Check(release(destination.Mutex, ConsumerKey), "Release texture to Avalonia");
            return true;
        }
        finally
        {
            Release(source);
            Release(access);
        }
    }

    public void Dispose()
    {
        Release(_context);
        Release(_device);
        _context = _device = 0;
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

    internal sealed class SharedTexture : IDisposable, IAsyncDisposable
    {
        public unsafe SharedTexture(nint texture, PixelSize size, ICompositionGpuInterop interop)
        {
            Texture = texture;
            Size = size;
            try
            {
                Mutex = QueryInterface(texture, DxgiKeyedMutex);
                var resource = QueryInterface(texture, DxgiResource);
                try
                {
                    nint handle = 0;
                    var getHandle = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(resource, GetSharedHandleSlot);
                    Check(getHandle(resource, &handle), "Get DXGI shared texture handle");
                    Image = interop.ImportImage(new PlatformHandle(handle, KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle),
                        new PlatformGraphicsExternalImageProperties
                        {
                            Width = size.Width,
                            Height = size.Height,
                            Format = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm,
                            TopLeftOrigin = true,
                        });
                }
                finally
                {
                    Release(resource);
                }
            }
            catch
            {
                Release(Mutex);
                Release(Texture);
                throw;
            }
        }

        public PixelSize Size { get; }
        public nint Texture { get; }
        public nint Mutex { get; }
        public ICompositionImportedGpuImage Image { get; }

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
            Release(Mutex);
            Release(Texture);
        }
    }
}
#endif
