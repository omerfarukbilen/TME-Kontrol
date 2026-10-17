using System.Runtime.InteropServices;

namespace Tme.Core.Codecs;

/// <summary>
/// ICodecAPI (codecapi.h) için asgari sarmalayıcı — Vortice'te yok. Yalnızca SetValue kullanılır;
/// desteklenmeyen özellikler sessizce false döner (kodlayıcıdan kodlayıcıya değişir).
/// </summary>
internal sealed unsafe class CodecApi : IDisposable
{
    private static readonly Guid IID_ICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");

    public static readonly Guid AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid AVEncCommonMaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    public static readonly Guid AVEncCommonBufferSize = new("0db96574-b6a4-4c8b-8106-3773de0310cd");
    public static readonly Guid AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    public static readonly Guid AVEncCommonQualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");

    // eAVEncCommonRateControlMode
    public const uint RateCbr = 0, RatePeakConstrainedVbr = 1, RateUnconstrainedVbr = 2;

    private const ushort VT_BOOL = 11, VT_UI4 = 19;
    private const int SlotSetValue = 9; // IUnknown(3) + IsSupported, IsModifiable, GetParameterRange, GetParameterValues, GetDefaultValue, GetValue

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public uint UI4;
        [FieldOffset(8)] public short Bool;
    }

    private IntPtr _ptr;

    private CodecApi(IntPtr ptr) => _ptr = ptr;

    /// <summary>MFT'nin ICodecAPI arabirimini sorgular; yoksa null.</summary>
    public static CodecApi? From(IntPtr unknown)
    {
        if (unknown == IntPtr.Zero) return null;
        var iid = IID_ICodecAPI;
        return Marshal.QueryInterface(unknown, ref iid, out var p) >= 0 && p != IntPtr.Zero ? new CodecApi(p) : null;
    }

    public bool SetUInt32(Guid api, uint value) => Set(api, new Variant { Vt = VT_UI4, UI4 = value });
    public bool SetBool(Guid api, bool value) => Set(api, new Variant { Vt = VT_BOOL, Bool = (short)(value ? -1 : 0) });

    private bool Set(Guid api, Variant v)
    {
        if (_ptr == IntPtr.Zero) return false;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)(*(*(IntPtr**)_ptr + SlotSetValue));
        return fn(_ptr, &api, &v) >= 0;
    }

    public void Dispose()
    {
        if (_ptr == IntPtr.Zero) return;
        Marshal.Release(_ptr);
        _ptr = IntPtr.Zero;
    }
}
