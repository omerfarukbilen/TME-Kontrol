using Vortice.Direct3D11;
using Vortice.DXGI;
using Tme.Core.Screen;

namespace Tme.Core.Codecs;

/// <summary>
/// GPU'da BGRA → NV12 renk dönüşümü + ölçekleme (ID3D11VideoProcessor). Çıkış dokuları halka tamponda
/// tutulur; asenkron kodlayıcı bir önceki örneği okurken üzerine yazılmaz.
/// </summary>
internal sealed class Nv12Converter : IDisposable
{
    private readonly D3DDevice _d3d;
    private readonly ID3D11VideoDevice _vdev;
    private readonly ID3D11VideoContext _vctx;
    private readonly ID3D11VideoProcessorEnumerator _enum;
    private readonly ID3D11VideoProcessor _proc;
    private readonly ID3D11Texture2D[] _out;
    private readonly ID3D11VideoProcessorOutputView[] _outViews;
    private int _next;

    private ID3D11Texture2D? _inTex;
    private ID3D11VideoProcessorInputView? _inView;

    public int SrcW { get; }
    public int SrcH { get; }
    public int OutW { get; }
    public int OutH { get; }

    public Nv12Converter(D3DDevice d3d, int srcW, int srcH, int outW, int outH, int ring = 4)
    {
        _d3d = d3d;
        SrcW = srcW; SrcH = srcH; OutW = outW; OutH = outH;
        _vdev = d3d.Device.QueryInterface<ID3D11VideoDevice>();
        _vctx = d3d.Context.QueryInterface<ID3D11VideoContext>();
        var desc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(60, 1),
            InputWidth = (uint)srcW,
            InputHeight = (uint)srcH,
            OutputFrameRate = new Rational(60, 1),
            OutputWidth = (uint)outW,
            OutputHeight = (uint)outH,
            Usage = VideoUsage.OptimalSpeed,
        };
        _enum = _vdev.CreateVideoProcessorEnumerator(desc);
        _proc = _vdev.CreateVideoProcessor(_enum, 0);
        _vctx.VideoProcessorSetStreamAutoProcessingMode(_proc, 0, false);
        _vctx.VideoProcessorSetStreamFrameFormat(_proc, 0, VideoFrameFormat.Progressive);

        _out = new ID3D11Texture2D[ring];
        _outViews = new ID3D11VideoProcessorOutputView[ring];
        var ovd = new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D };
        for (int i = 0; i < ring; i++)
        {
            _out[i] = CreateNv12(outW, outH, BindFlags.RenderTarget | BindFlags.VideoEncoder)
                      ?? CreateNv12(outW, outH, BindFlags.RenderTarget)
                      ?? throw new NotSupportedException("NV12 doku oluşturulamadı");
            _outViews[i] = _vdev.CreateVideoProcessorOutputView(_out[i], _enum, ovd);
        }
    }

    private ID3D11Texture2D? CreateNv12(int w, int h, BindFlags bind)
    {
        try
        {
            return _d3d.Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
                Format = Format.NV12, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = bind,
            });
        }
        catch { return null; }
    }

    /// <summary>Kaynağı dönüştürür; dönen NV12 doku halka dönene kadar (ring-1 çağrı) geçerlidir.</summary>
    public ID3D11Texture2D Convert(ID3D11Texture2D src)
    {
        if (!ReferenceEquals(src, _inTex))
        {
            _inView?.Dispose();
            var ivd = new VideoProcessorInputViewDescription
            {
                FourCC = 0,
                ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
            };
            _inView = _vdev.CreateVideoProcessorInputView(src, _enum, ivd);
            _inTex = src;
        }
        int i = _next;
        _next = (_next + 1) % _out.Length;
        var stream = new VideoProcessorStream { Enable = true, InputSurface = _inView };
        _vctx.VideoProcessorBlt(_proc, _outViews[i], 0, 1, [stream]).CheckError();
        return _out[i];
    }

    public void Dispose()
    {
        _inView?.Dispose();
        foreach (var v in _outViews) v?.Dispose();
        foreach (var t in _out) t?.Dispose();
        _proc.Dispose();
        _enum.Dispose();
        _vctx.Dispose();
        _vdev.Dispose();
    }
}
