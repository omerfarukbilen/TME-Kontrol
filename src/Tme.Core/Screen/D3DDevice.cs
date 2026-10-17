using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Tme.Core.Screen;

/// <summary>
/// D3D11 cihazı + bağlam. Video desteği (VideoProcessor, donanım MFT) ve çok iş parçacıklı koruma açık:
/// Media Foundation kodlayıcıları cihazı kendi iş parçacıklarından kullanır.
/// </summary>
public sealed class D3DDevice : IDisposable
{
    private static readonly FeatureLevel[] Levels =
        [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    /// <summary>Cihazın oluşturulduğu adaptörün adı (gösterge için).</summary>
    public string AdapterName { get; }
    public bool VideoSupport { get; }

    private D3DDevice(ID3D11Device device, ID3D11DeviceContext context, string adapterName, bool videoSupport)
    {
        Device = device;
        Context = context;
        AdapterName = adapterName;
        VideoSupport = videoSupport;
        using var mt = device.QueryInterfaceOrNull<ID3D11Multithread>();
        mt?.SetMultithreadProtected(true);
    }

    /// <summary>Belirli adaptörde (null = varsayılan donanım) cihaz kurar. Video desteği yoksa onsuz dener.</summary>
    public static D3DDevice Create(IDXGIAdapter1? adapter)
    {
        var driver = adapter is null ? DriverType.Hardware : DriverType.Unknown;
        var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
        var hr = D3D11.D3D11CreateDevice(adapter, driver, flags, Levels, out ID3D11Device? device, out ID3D11DeviceContext? ctx);
        bool video = true;
        if (hr.Failure || device is null || ctx is null)
        {
            video = false;
            D3D11.D3D11CreateDevice(adapter, driver, DeviceCreationFlags.BgraSupport, Levels, out device, out ctx).CheckError();
        }
        string name = "";
        try
        {
            if (adapter is not null) name = adapter.Description1.Description;
            else
            {
                using var dxgiDevice = device!.QueryInterface<IDXGIDevice>();
                using var a = dxgiDevice.GetAdapter();
                name = a.Description.Description;
            }
        }
        catch { /* yalnızca gösterge */ }
        return new D3DDevice(device!, ctx!, name, video);
    }

    /// <summary>Video işlemcisine girdi/çıktı olabilen BGRA doku.</summary>
    public ID3D11Texture2D CreateBgraTexture(int w, int h) => Device.CreateTexture2D(new Texture2DDescription
    {
        Width = (uint)w,
        Height = (uint)h,
        MipLevels = 1,
        ArraySize = 1,
        Format = Format.B8G8R8A8_UNorm,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Default,
        BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
    });

    public ID3D11Texture2D CreateStaging(int w, int h, Format format) => Device.CreateTexture2D(new Texture2DDescription
    {
        Width = (uint)w,
        Height = (uint)h,
        MipLevels = 1,
        ArraySize = 1,
        Format = format,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Staging,
        CPUAccessFlags = CpuAccessFlags.Read,
    });

    public void Dispose()
    {
        Context.ClearState();
        Context.Flush();
        Context.Dispose();
        Device.Dispose();
    }
}
