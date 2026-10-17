using Tme.Core.Screen;
using Vortice.DXGI;
using Vortice.Direct3D11;
using Xunit.Abstractions;
namespace Tme.Core.Tests.Screen;
[Collection("Ekran")]
public class TmpDiagTests(ITestOutputHelper o)
{
    [Fact]
    public void Diag()
    {
        var f = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        f.EnumAdapters1(0, out var a);
        a!.EnumOutputs(0, out var outp);
        o.WriteLine(outp!.Description.DeviceName + " attached=" + outp.Description.AttachedToDesktop);
        using var d3d = D3DDevice.Create(a);
        using var o1 = outp.QueryInterface<IDXGIOutput1>();
        using var dup = o1.DuplicateOutput(d3d.Device);
        for (int i = 0; i < 10; i++)
        {
            var hr = dup.AcquireNextFrame(100, out var info, out var res);
            o.WriteLine($"{i}: hr={hr.Code:X} lpt={info.LastPresentTime} acc={info.AccumulatedFrames} meta={info.TotalMetadataBufferSize} ptr={info.LastMouseUpdateTime} res={(res!=null)}");
            if (hr.Success) { res?.Dispose(); dup.ReleaseFrame(); }
        }
    }
}
