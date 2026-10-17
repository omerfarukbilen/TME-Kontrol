using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice;

namespace Tme.Core.Screen;

public enum DxgiAcquire
{
    /// <summary>Yeni görüntü <see cref="DxgiCapturer.Texture"/>'a kopyalandı.</summary>
    NewFrame,
    /// <summary>Zaman aşımı ya da kirli bölge yok (yalnızca imleç hareketi vb.) — kare üretme.</summary>
    NoChange,
    /// <summary>Erişim kaybı (masaüstü değişti, güvenli masaüstü, mod değişimi, cihaz kaybı) — yeniden kur.</summary>
    Lost,
}

/// <summary>
/// DXGI Desktop Duplication ile tek monitör yakalama. Görüntü GPU'da kalır (<see cref="Texture"/>);
/// CPU gereken yedek yol için <see cref="MapToCpu"/>. İmleç görüntüye dahil değildir.
/// Döndürülmüş monitörlerde ve oluşturulamazsa <see cref="TryCreate"/> null döner (GDI'ya düşülür).
/// </summary>
public sealed class DxgiCapturer : IGpuCapturer
{
    private readonly IDXGIOutputDuplication _dup;
    private readonly ID3D11Texture2D _frame;
    private ID3D11Texture2D? _staging;
    private bool _mapped;
    private RawRect[] _dirty = new RawRect[64];
    private bool _disposed;

    public MonitorInfo Monitor { get; }
    public D3DDevice D3D { get; }
    public ID3D11Texture2D Texture => _frame;
    public int Width { get; }
    public int Height { get; }
    /// <summary>En az bir kare kopyalandı mı (Texture geçerli içerik taşıyor mu).</summary>
    public bool HasFrame { get; private set; }
    /// <summary>Doku DXGI yerine GDI ile dolduruldu ve DXGI henüz kare vermedi.</summary>
    public bool Seeded { get; private set; }
    public string Kind => "dxgi";

    private DxgiCapturer(MonitorInfo monitor, D3DDevice d3d, IDXGIOutputDuplication dup, int w, int h)
    {
        Monitor = monitor;
        D3D = d3d;
        _dup = dup;
        Width = w;
        Height = h;
        _frame = d3d.CreateBgraTexture(w, h);
    }

    /// <summary>Monitörün bağlı olduğu adaptörde cihaz + çoğaltma kurar. Başarısızsa null (neden: <paramref name="error"/>).</summary>
    public static DxgiCapturer? TryCreate(MonitorInfo monitor, out string? error)
    {
        error = null;
        IDXGIFactory1? factory = null;
        try
        {
            factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint ai = 0; factory.EnumAdapters1(ai, out IDXGIAdapter1? adapter).Success; ai++)
            {
                using (adapter)
                {
                    for (uint oi = 0; adapter!.EnumOutputs(oi, out IDXGIOutput? output).Success; oi++)
                    {
                        using (output)
                        {
                            var desc = output!.Description;
                            var r = desc.DesktopCoordinates;
                            bool match = string.Equals(desc.DeviceName, monitor.Name, StringComparison.OrdinalIgnoreCase)
                                || (r.Left == monitor.X && r.Top == monitor.Y && r.Right - r.Left == monitor.W && r.Bottom - r.Top == monitor.H);
                            if (!match) continue;

                            if (desc.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
                            {
                                error = "döndürülmüş monitör";
                                return null;
                            }

                            D3DDevice? d3d = null;
                            try
                            {
                                d3d = D3DDevice.Create(adapter);
                                using var output1 = output.QueryInterface<IDXGIOutput1>();
                                var dup = output1.DuplicateOutput(d3d.Device);
                                var dd = dup.Description.ModeDescription;
                                return new DxgiCapturer(monitor, d3d, dup, (int)dd.Width, (int)dd.Height);
                            }
                            catch (Exception ex)
                            {
                                d3d?.Dispose();
                                error = ex.Message;
                                return null;
                            }
                        }
                    }
                }
            }
            error = "monitör için DXGI çıkışı bulunamadı";
            return null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
        finally { factory?.Dispose(); }
    }

    /// <summary>Bir sonraki kareyi bekler (en fazla <paramref name="timeoutMs"/>). Değişiklik yoksa kopya yapılmaz.</summary>
    public DxgiAcquire Acquire(int timeoutMs)
    {
        if (_disposed) return DxgiAcquire.Lost;
        Unmap();
        Result hr = _dup.AcquireNextFrame((uint)Math.Max(0, timeoutMs), out OutduplFrameInfo info, out IDXGIResource? res);
        if (hr == Vortice.DXGI.ResultCode.WaitTimeout) return DxgiAcquire.NoChange;
        if (hr.Failure) return DxgiAcquire.Lost;
        try
        {
            // Yalnızca imleç güncellemesi: görüntü değişmedi. Ama elde DXGI'den gelmiş kare yoksa
            // (ilk kare ya da GDI tohumu) yüzey yine de masaüstünü taşır → kopyala.
            bool needFirst = !HasFrame || Seeded;
            if (!needFirst && (info.LastPresentTime == 0 || !HasDirtyRegions(info))) return DxgiAcquire.NoChange;
            if (res is null) return DxgiAcquire.NoChange;

            using var tex = res.QueryInterface<ID3D11Texture2D>();
            D3D.Context.CopyResource(_frame, tex);
            HasFrame = true;
            Seeded = false;
            return DxgiAcquire.NewFrame;
        }
        catch (SharpGenException)
        {
            return DxgiAcquire.Lost;
        }
        finally
        {
            res?.Dispose();
            try { _dup.ReleaseFrame(); } catch { /* erişim kaybında ReleaseFrame de hata verir */ }
        }
    }

    private bool HasDirtyRegions(OutduplFrameInfo info)
    {
        if (info.TotalMetadataBufferSize == 0) return false;
        // Taşıma dikdörtgenleri varsa görüntü değişmiştir.
        _dup.GetFrameMoveRects(0, Array.Empty<OutduplMoveRect>(), out uint moveBytes);
        if (moveBytes > 0) return true;
        var hr = _dup.GetFrameDirtyRects((uint)(_dirty.Length * 16), _dirty, out uint required);
        if (hr == Vortice.DXGI.ResultCode.MoreData)
        {
            _dirty = new RawRect[required / 16 + 8];
            hr = _dup.GetFrameDirtyRects((uint)(_dirty.Length * 16), _dirty, out required);
        }
        if (hr.Failure) return true; // emin değilsek kareyi üret
        return required > 0;
    }

    /// <summary>
    /// DXGI hiç kare vermediyse (ekran durağan/kapalı: AcquireNextFrame sürekli zaman aşımı) dokuyu GDI BitBlt ile
    /// doldurur. BitBlt da başarısızsa (kilitli ekran) doku siyah kalır — yine de geçerli bir zorunlu kare olur.
    /// </summary>
    public void EnsureFrame()
    {
        if (HasFrame || _disposed) return;
        Unmap();
        using (var gdi = new GdiCapturer(Monitor with { W = Width, H = Height }, drawCursor: false))
        {
            var f = gdi.Capture();
            D3D.Context.UpdateSubresource(_frame, 0, null, f.Bits, (uint)f.Stride, 0);
        }
        HasFrame = true;
        Seeded = true;
    }

    /// <summary>Son kareyi CPU belleğine kopyalar (JPEG yedek yolu). Bir sonraki Acquire/MapToCpu'ya kadar geçerli.</summary>
    public CaptureFrame MapToCpu()
    {
        Unmap();
        _staging ??= D3D.CreateStaging(Width, Height, Format.B8G8R8A8_UNorm);
        D3D.Context.CopyResource(_staging, _frame);
        var map = D3D.Context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        _mapped = true;
        return new CaptureFrame(map.DataPointer, Width, Height, (int)map.RowPitch);
    }

    private void Unmap()
    {
        if (!_mapped || _staging is null) return;
        D3D.Context.Unmap(_staging, 0);
        _mapped = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Unmap(); } catch { }
        _staging?.Dispose();
        _frame.Dispose();
        _dup.Dispose();
        D3D.Dispose();
    }
}
