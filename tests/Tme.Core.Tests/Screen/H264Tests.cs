using System.Runtime.InteropServices;
using Tme.Core.Codecs;
using Tme.Core.Screen;
using Vortice.Direct3D11;
using Xunit.Abstractions;

namespace Tme.Core.Tests.Screen;

[Collection("Ekran")] // aynı monitörde eşzamanlı Desktop Duplication alınamaz
public class H264Tests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Encoder_Produces_Idr_With_ParameterSets_Then_Deltas(bool allowHardware)
    {
        using var d3d = D3DDevice.Create(null);
        const int W = 640, H = 360;
        using var tex = d3d.CreateBgraTexture(W, H);
        using var enc = H264Encoder.Create(d3d, W, H, W, H, 30, 2000, allowHardware);
        output.WriteLine($"kodlayıcı: {enc.Name} donanım={enc.IsHardware} adaptör={d3d.AdapterName}");
        if (!allowHardware) Assert.False(enc.IsHardware);

        var frames = new List<EncodedFrame>();
        var pixels = new byte[W * H * 4];
        for (int i = 0; i < 12; i++)
        {
            FillPattern(pixels, W, H, i);
            Upload(d3d, tex, pixels, W, H);
            bool key = i == 0 || i == 8;
            int tries = 0;
            while (!enc.Submit(tex, i * 333_333L, key, 200) && tries++ < 5) Drain(enc, frames, 0);
            Drain(enc, frames, 300);
            Assert.Null(enc.Error);
        }
        Drain(enc, frames, 500);
        output.WriteLine($"kare sayısı: {frames.Count}, boyutlar: {string.Join(",", frames.Select(f => f.Data.Length))}");

        Assert.True(frames.Count >= 10, $"yalnızca {frames.Count} kare çıktı");
        var first = frames[0];
        Assert.True(first.Keyframe);
        Assert.True(AnnexB.HasNal(first.Data, AnnexB.NalSps));
        Assert.True(AnnexB.HasNal(first.Data, AnnexB.NalPps));
        Assert.Contains(frames.Skip(1), f => !f.Keyframe);
        // İstek üzerine IDR: 8. girdiden sonra ikinci bir anahtar kare gelmeli
        Assert.True(frames.Count(f => f.Keyframe) >= 2, "zorunlu IDR üretilmedi");
        Assert.All(frames.Where(f => f.Keyframe), f => Assert.True(AnnexB.HasNal(f.Data, AnnexB.NalSps)));

        var dumpDir = Environment.GetEnvironmentVariable("TME_H264_DUMP");
        if (!string.IsNullOrEmpty(dumpDir))
            File.WriteAllBytes(Path.Combine(dumpDir, $"test-{(enc.IsHardware ? "hw" : "sw")}.h264"), frames.SelectMany(f => f.Data).ToArray());
    }

    [Fact]
    public void Encoder_Scales_To_Even_Output_Size()
    {
        using var d3d = D3DDevice.Create(null);
        using var tex = d3d.CreateBgraTexture(1280, 720);
        using var enc = H264Encoder.Create(d3d, 1280, 720, 641, 361, 30, 1500, allowHardware: true);
        Assert.Equal(640, enc.Width);
        Assert.Equal(360, enc.Height);
        var frames = new List<EncodedFrame>();
        Assert.True(enc.Submit(tex, 0, true, 500));
        Drain(enc, frames, 1000);
        Assert.NotEmpty(frames);
        Assert.True(frames[0].Keyframe);
    }

    [Fact]
    public void Dxgi_Captures_Primary_Monitor_On_Gpu()
    {
        var mon = MonitorEnumerator.GetMonitors().First(m => m.Primary);
        using var cap = DxgiCapturer.TryCreate(mon, out var err);
        Assert.True(cap is not null, "DXGI kurulamadı: " + err);
        output.WriteLine($"DXGI: {cap!.Width}x{cap.Height} adaptör={cap.D3D.AdapterName}");
        Assert.Equal(mon.W, cap.Width);
        Assert.Equal(mon.H, cap.Height);

        // Etkin ekranda ilk Acquire tüm masaüstünü verir; durağan/kapalı/kilitli ekranda hiç kare gelmeyebilir
        // (sürekli zaman aşımı). Her iki durumda da EnsureFrame sonrası doku geçerli olmalı (zorunlu kare).
        var sw = System.Diagnostics.Stopwatch.StartNew();
        DxgiAcquire r = DxgiAcquire.NoChange;
        for (int i = 0; i < 5 && r != DxgiAcquire.NewFrame; i++) r = cap.Acquire(50);
        if (r != DxgiAcquire.NewFrame) cap.EnsureFrame();
        double captureMs = sw.Elapsed.TotalMilliseconds;
        output.WriteLine($"ilk kare: {(r == DxgiAcquire.NewFrame ? "DXGI" : "GDI tohumu (DXGI kare vermedi)")} {captureMs:F1} ms");
        Assert.NotEqual(DxgiAcquire.Lost, r);
        Assert.True(cap.HasFrame);
        Assert.Equal(r != DxgiAcquire.NewFrame, cap.Seeded);

        // Değişiklik olmasa da Acquire dokuyu bozmaz; son kare tekrar kodlanabilir.
        Assert.NotEqual(DxgiAcquire.Lost, cap.Acquire(0));
        Assert.True(cap.HasFrame);

        var frame = cap.MapToCpu();
        Assert.Equal(mon.W, frame.Width);
        Assert.True(frame.Stride >= frame.Width * 4);

        // GPU dokusu doğrudan kodlayıcıya gidebilmeli: zorunlu IDR, sonra aynı kareden P-kareler (canlılık).
        sw.Restart();
        using var enc = H264Encoder.Create(cap.D3D, cap.Width, cap.Height, cap.Width, cap.Height, 30, 6000, true);
        double createMs = sw.Elapsed.TotalMilliseconds;
        var frames = new List<EncodedFrame>();
        var encMs = new List<double>();
        for (int i = 0; i < 10; i++)
        {
            sw.Restart();
            Assert.True(enc.Submit(cap.Texture, i * 333_333L, i == 0, 500));
            int before = frames.Count;
            Drain(enc, frames, 300);
            if (frames.Count > before) encMs.Add(sw.Elapsed.TotalMilliseconds);
            Assert.Null(enc.Error);
        }
        Drain(enc, frames, 500);
        output.WriteLine($"kodlayıcı: {enc.Name} donanım={enc.IsHardware} {cap.Width}x{cap.Height}, kurulum {createMs:F0} ms");
        output.WriteLine($"kodlama (Submit→çıktı): ilk {encMs.FirstOrDefault():F1} ms, ort {(encMs.Count > 1 ? encMs.Skip(1).Average() : 0):F1} ms");
        output.WriteLine($"boyutlar: {string.Join(",", frames.Select(f => f.Data.Length))}");
        output.WriteLine($"NAL: {string.Join(" | ", frames.Select(f => string.Join(",", AnnexB.Split(f.Data).Select(n => $"{n.Type}:{n.Length}"))))}");
        Assert.NotEmpty(frames);
        Assert.True(frames[0].Keyframe);
        // Durağan karenin tekrarı neredeyse sıfır baytlık P-kare olmalı. Boş/düz ekranda anahtar kare de
        // çok küçük olabilir (ör. ~500 B); o zaman onda bir oranı anlamsızlaşır, 2 KB taban kullanılır.
        var deltas = frames.Skip(1).Where(f => !f.Keyframe).ToList();
        Assert.NotEmpty(deltas);
        int limit = Math.Max(frames[0].Data.Length / 10, 2048);
        Assert.True(deltas.Max(f => f.Data.Length) <= limit,
            $"durağan P-kare beklenenden büyük: {deltas.Max(f => f.Data.Length)} B > {limit} B (anahtar kare {frames[0].Data.Length} B)");
    }

    [Fact]
    public void Cursor_Shape_Renders_To_Png()
    {
        var arrow = LoadCursor(IntPtr.Zero, 32512); // IDC_ARROW
        var ibeam = LoadCursor(IntPtr.Zero, 32513); // IDC_IBEAM
        var a = CursorTracker.Render(arrow, 1);
        var b = CursorTracker.Render(ibeam, 2);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.True(a!.Png.Length > 50 && a.W > 0 && a.H > 0);
        Assert.Equal(0x89, a.Png[0]); // PNG imzası
    }

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, int name);

    private static void Drain(H264Encoder enc, List<EncodedFrame> into, int waitMs)
    {
        while (enc.TryReceive(out var f, waitMs)) { into.Add(f); waitMs = 0; }
    }

    private static void FillPattern(byte[] px, int w, int h, int t)
    {
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                px[o] = (byte)(x + t * 7);
                px[o + 1] = (byte)(y * 2 + t * 3);
                px[o + 2] = (byte)((x ^ y) + t * 11);
                px[o + 3] = 255;
            }
    }

    private static unsafe void Upload(D3DDevice d3d, ID3D11Texture2D tex, byte[] px, int w, int h)
    {
        fixed (byte* p = px)
            d3d.Context.UpdateSubresource(tex, 0, null, (IntPtr)p, (uint)(w * 4), 0);
    }
}
