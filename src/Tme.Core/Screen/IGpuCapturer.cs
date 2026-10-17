using Vortice.Direct3D11;

namespace Tme.Core.Screen;

/// <summary>
/// GPU'da kare tutan yakalayıcı (DXGI ya da test için sahte). <see cref="Texture"/> son geçerli kareyi saklar;
/// <see cref="Acquire"/> değişiklik yoksa dokuya dokunmaz, böylece son kare istenince yeniden kodlanabilir.
/// </summary>
public interface IGpuCapturer : IDisposable
{
    MonitorInfo Monitor { get; }
    D3DDevice D3D { get; }
    ID3D11Texture2D Texture { get; }
    int Width { get; }
    int Height { get; }
    /// <summary>Doku geçerli bir kare taşıyor mu.</summary>
    bool HasFrame { get; }
    /// <summary>Video bilgisinde gösterilen yakalama türü ("dxgi" ...).</summary>
    string Kind { get; }

    DxgiAcquire Acquire(int timeoutMs);

    /// <summary>
    /// Henüz hiç kare gelmediyse (durağan/kapalı/kilitli ekranda Desktop Duplication hiç kare vermeyebilir)
    /// dokuyu başka yoldan doldurur. Sonrasında <see cref="HasFrame"/> true'dur.
    /// </summary>
    void EnsureFrame();

    /// <summary>Son kareyi CPU belleğine kopyalar. Bir sonraki Acquire/MapToCpu'ya kadar geçerli.</summary>
    CaptureFrame MapToCpu();
}
