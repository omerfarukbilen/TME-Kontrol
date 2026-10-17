using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using Tme.Core.Screen;

namespace Tme.Core.Codecs;

/// <summary>Kodlanmış tek kare: Annex B bayt akışı; IDR ise SPS/PPS başta bulunur.</summary>
public sealed record EncodedFrame(byte[] Data, bool Keyframe, long Timestamp);

/// <summary>
/// Media Foundation H.264 kodlayıcı. Girdi: GPU'daki BGRA doku. GPU'da NV12'ye dönüştürülüp ölçeklenir,
/// donanım MFT'ye (NVENC/QSV/AMF — asenkron, D3D11) ya da yazılım MFT'ye (senkron, CPU kopyası) verilir.
/// Düşük gecikme modu, B-kare yok, CBR, istek üzerine IDR. İş parçacığı: Submit/TryReceive tek çağırandan.
/// </summary>
public sealed class H264Encoder : IDisposable
{
    private const uint ProfileMain = 77; // eAVEncH264VProfile_Main
    private const int InterlaceProgressive = 2;

    private static readonly object StartupLock = new();
    private static bool _mfStarted;

    private readonly D3DDevice _d3d;
    private readonly Nv12Converter _conv;
    private readonly IMFTransform _mft;
    private readonly IMFActivate? _activate;
    private readonly CodecApi? _api;
    private readonly IMFDXGIDeviceManager? _manager;
    private readonly IMFMediaEventGenerator? _events;
    private readonly Thread? _eventThread;
    private readonly SemaphoreSlim _needInput = new(0);
    private readonly BlockingCollection<EncodedFrame> _outputs = new();
    private readonly int _fps;
    private ID3D11Texture2D? _staging; // yazılım yolu: NV12 → CPU
    private byte[]? _seqHeader;
    private volatile bool _stopping;
    private volatile string? _error;
    private bool _disposed;

    public bool IsHardware { get; }
    public string Name { get; }
    public int Width => _conv.OutW;
    public int Height => _conv.OutH;
    public int SourceWidth => _conv.SrcW;
    public int SourceHeight => _conv.SrcH;
    public int BitrateKbps { get; private set; }
    /// <summary>Kodlayıcı hata verdiyse nedeni; çağıran bu durumda kodlayıcıyı bırakıp yedeğe geçmelidir.</summary>
    public string? Error => _error;

    private H264Encoder(D3DDevice d3d, Nv12Converter conv, IMFTransform mft, IMFActivate? activate, bool hardware,
        string name, int fps, int kbps, IMFDXGIDeviceManager? manager)
    {
        _d3d = d3d; _conv = conv; _mft = mft; _activate = activate; _fps = fps;
        IsHardware = hardware; Name = name; BitrateKbps = kbps; _manager = manager;
        _api = CodecApi.From(mft.NativePointer);

        if (hardware)
        {
            _events = mft.QueryInterface<IMFMediaEventGenerator>();
            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "TME-H264-Events" };
        }
    }

    private static void EnsureStartup()
    {
        lock (StartupLock)
        {
            if (_mfStarted) return;
            MediaFactory.MFStartup(true).CheckError();
            _mfStarted = true;
        }
    }

    /// <summary>
    /// Kodlayıcı kurar. <paramref name="allowHardware"/> ise önce donanım MFT'leri sırayla denenir, olmazsa yazılım.
    /// Hiçbiri olmazsa istisna fırlatır. Çıkış boyutu çift sayıya yuvarlanır.
    /// </summary>
    public static H264Encoder Create(D3DDevice d3d, int srcW, int srcH, int outW, int outH, int fps, int kbps, bool allowHardware)
    {
        if (!d3d.VideoSupport) throw new NotSupportedException("D3D11 video desteği yok");
        EnsureStartup();
        outW = Math.Max(16, outW & ~1);
        outH = Math.Max(16, outH & ~1);
        fps = Math.Clamp(fps, 1, 60);
        var errors = new List<string>();

        if (allowHardware)
        {
            using var acts = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder,
                (uint)(EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter),
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 },
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 });
            foreach (var act in acts)
            {
                string name = FriendlyName(act, "Donanım H.264");
                Nv12Converter? conv = null;
                IMFTransform? mft = null;
                IMFDXGIDeviceManager? manager = null;
                try
                {
                    conv = new Nv12Converter(d3d, srcW, srcH, outW, outH);
                    mft = act.ActivateObject<IMFTransform>();
                    mft.Attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
                    manager = MediaFactory.MFCreateDXGIDeviceManager();
                    manager.ResetDevice(d3d.Device).CheckError();
                    mft.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(ulong)manager.NativePointer);
                    var enc = new H264Encoder(d3d, conv, mft, Own(act), true, name, fps, kbps, manager);
                    enc.Configure(outW, outH);
                    enc._eventThread!.Start();
                    return enc;
                }
                catch (Exception ex)
                {
                    errors.Add($"{name}: {ex.Message}");
                    try { mft?.Dispose(); } catch { }
                    try { act.ShutdownObject(); } catch { }
                    manager?.Dispose();
                    conv?.Dispose();
                }
            }
        }

        {
            using var acts = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder,
                (uint)(EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagSortandfilter),
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 },
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 });
            foreach (var act in acts)
            {
                string name = FriendlyName(act, "Microsoft H.264") + " (yazılım)";
                Nv12Converter? conv = null;
                IMFTransform? mft = null;
                try
                {
                    conv = new Nv12Converter(d3d, srcW, srcH, outW, outH);
                    mft = act.ActivateObject<IMFTransform>();
                    var enc = new H264Encoder(d3d, conv, mft, Own(act), false, name, fps, kbps, null);
                    enc.Configure(outW, outH);
                    return enc;
                }
                catch (Exception ex)
                {
                    errors.Add($"{name}: {ex.Message}");
                    try { mft?.Dispose(); } catch { }
                    try { act.ShutdownObject(); } catch { }
                    conv?.Dispose();
                }
            }
        }
        throw new NotSupportedException("H.264 kodlayıcı kurulamadı: " + (errors.Count > 0 ? string.Join("; ", errors) : "MFT yok"));
    }

    /// <summary>Koleksiyon bırakılınca da yaşayan ayrı bir referans (Dispose'ta ShutdownObject için).</summary>
    private static IMFActivate Own(IMFActivate act)
    {
        Marshal.AddRef(act.NativePointer);
        return new IMFActivate(act.NativePointer);
    }

    private static string FriendlyName(IMFActivate act, string fallback)
    {
        try { return act.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? fallback; }
        catch { return fallback; }
    }

    private void Configure(int w, int h)
    {
        string step = "codecapi";
        try { ConfigureCore(w, h, ref step); }
        catch (Exception ex) { throw new InvalidOperationException($"{step}: {ex.Message}", ex); }
    }

    private void ConfigureCore(int w, int h, ref string step)
    {
        ApplyCodecSettings();
        step = "çıkış türü";

        using (var ot = MediaFactory.MFCreateMediaType())
        {
            ot.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            ot.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            ot.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)(BitrateKbps * 1000));
            MediaFactory.MFSetAttributeSize(ot, MediaTypeAttributeKeys.FrameSize, (uint)w, (uint)h);
            MediaFactory.MFSetAttributeRatio(ot, MediaTypeAttributeKeys.FrameRate, (uint)_fps, 1);
            MediaFactory.MFSetAttributeRatio(ot, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1);
            ot.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)InterlaceProgressive);
            ot.Set(MediaTypeAttributeKeys.Mpeg2Profile, ProfileMain);
            _mft.SetOutputType(0, ot, 0);
        }
        step = "girdi türü";
        using (var it = MediaFactory.MFCreateMediaType())
        {
            it.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            it.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
            MediaFactory.MFSetAttributeSize(it, MediaTypeAttributeKeys.FrameSize, (uint)w, (uint)h);
            MediaFactory.MFSetAttributeRatio(it, MediaTypeAttributeKeys.FrameRate, (uint)_fps, 1);
            MediaFactory.MFSetAttributeRatio(it, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1);
            it.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)InterlaceProgressive);
            _mft.SetInputType(0, it, 0);
        }
        // Bazı kodlayıcılar hız ayarlarını tür atandıktan sonra kabul eder.
        ApplyCodecSettings();
        ReadSequenceHeader();

        step = "akış başlatma";
        foreach (var msg in new[] { TMessageType.MessageCommandFlush, TMessageType.MessageNotifyBeginStreaming, TMessageType.MessageNotifyStartOfStream })
        {
            // Asenkron (donanım) MFT için zorunlu; senkron yazılım MFT bazılarını desteklemez (E_FAIL) — yok sayılır.
            try { _mft.ProcessMessage(msg, UIntPtr.Zero); }
            catch when (!IsHardware) { }
        }
    }

    private void ApplyCodecSettings()
    {
        if (_api is null) return;
        _api.SetBool(CodecApi.AVLowLatencyMode, true);
        // Tepe sınırlı VBR: CBR durağan ekranda bit hızını dolgu ve gereksiz iyileştirme bitleriyle doldurur
        // (aynı karenin tekrarı ~bitrate/fps bayt). Desteklenmezse CBR.
        if (!_api.SetUInt32(CodecApi.AVEncCommonRateControlMode, CodecApi.RatePeakConstrainedVbr))
            _api.SetUInt32(CodecApi.AVEncCommonRateControlMode, CodecApi.RateCbr);
        _api.SetUInt32(CodecApi.AVEncCommonMeanBitRate, (uint)(BitrateKbps * 1000));
        _api.SetUInt32(CodecApi.AVEncCommonMaxBitRate, (uint)(BitrateKbps * 1000));
        _api.SetUInt32(CodecApi.AVEncMPVDefaultBPictureCount, 0);
        _api.SetUInt32(CodecApi.AVEncMPVGOPSize, (uint)(_fps * 30)); // IDR istek üzerine; periyodik olan seyrek
        // Arabellek ~ 1 kare süresi kadar → kare boyutu dalgalanması ve kuyruk gecikmesi sınırlı kalır
        _api.SetUInt32(CodecApi.AVEncCommonBufferSize, (uint)(BitrateKbps * 1000 / Math.Max(1, _fps) * 2));
        _api.SetUInt32(CodecApi.AVEncCommonQualityVsSpeed, 33);
    }

    private void ReadSequenceHeader()
    {
        try
        {
            using var cur = _mft.GetOutputCurrentType(0);
            _seqHeader = AnnexB.NormalizeSequenceHeader(cur.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader));
        }
        catch { /* bazı kodlayıcılar ilk IDR ile verir */ }
    }

    /// <summary>Bit hızını anında değiştirir (kodlayıcı desteklemezse yeni kodlayıcı kurmak çağırana kalır).</summary>
    public bool SetBitrate(int kbps)
    {
        BitrateKbps = kbps;
        if (_api is null) return false;
        bool ok = _api.SetUInt32(CodecApi.AVEncCommonMeanBitRate, (uint)(kbps * 1000));
        _api.SetUInt32(CodecApi.AVEncCommonMaxBitRate, (uint)(kbps * 1000));
        _api.SetUInt32(CodecApi.AVEncCommonBufferSize, (uint)(kbps * 1000 / Math.Max(1, _fps) * 2));
        return ok;
    }

    /// <summary>
    /// Kareyi kodlamaya verir. Donanım kodlayıcı girdi kabul etmiyorsa <paramref name="waitMs"/> kadar bekler,
    /// sonra kareyi atlar (false). Çıktı <see cref="TryReceive"/> ile alınır.
    /// </summary>
    public bool Submit(ID3D11Texture2D bgra, long timestamp100ns, bool keyframe, int waitMs = 50)
    {
        if (_disposed || _error is not null) return false;
        if (IsHardware && !_needInput.Wait(waitMs)) return false;
        try
        {
            var nv12 = _conv.Convert(bgra);
            using var sample = MediaFactory.MFCreateSample();
            using var buffer = IsHardware ? WrapSurface(nv12) : CopyToMemory(nv12);
            sample.AddBuffer(buffer);
            sample.SampleTime = timestamp100ns;
            sample.SampleDuration = 10_000_000L / _fps;
            if (keyframe) _api?.SetUInt32(CodecApi.AVEncVideoForceKeyFrame, 1);
            _mft.ProcessInput(0, sample, 0);
            if (!IsHardware) DrainSync();
            return true;
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            return false;
        }
    }

    /// <summary>Hazır kodlanmış kareyi döndürür; <paramref name="waitMs"/> kadar bekler.</summary>
    public bool TryReceive(out EncodedFrame frame, int waitMs)
    {
        frame = null!;
        if (_disposed) return false;
        try { return _outputs.TryTake(out frame!, waitMs); }
        catch (ObjectDisposedException) { return false; }
    }

    private static IMFMediaBuffer WrapSurface(ID3D11Texture2D tex)
    {
        var buf = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, tex, 0, false);
        using var b2 = buf.QueryInterfaceOrNull<IMF2DBuffer>();
        if (b2 is not null) buf.CurrentLength = b2.ContiguousLength;
        return buf;
    }

    private IMFMediaBuffer CopyToMemory(ID3D11Texture2D nv12)
    {
        int w = _conv.OutW, h = _conv.OutH;
        _staging ??= _d3d.CreateStaging(w, h, Format.NV12);
        _d3d.Context.CopyResource(_staging, nv12);
        var map = _d3d.Context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int size = w * h * 3 / 2;
            var buf = MediaFactory.MFCreateMemoryBuffer(size);
            buf.Lock(out IntPtr dst, out _, out _);
            unsafe
            {
                byte* s = (byte*)map.DataPointer, d = (byte*)dst;
                int pitch = (int)map.RowPitch;
                for (int y = 0; y < h; y++) Buffer.MemoryCopy(s + (long)y * pitch, d + (long)y * w, w, w);
                byte* suv = s + (long)pitch * h, duv = d + (long)w * h;
                for (int y = 0; y < h / 2; y++) Buffer.MemoryCopy(suv + (long)y * pitch, duv + (long)y * w, w, w);
            }
            buf.Unlock();
            buf.CurrentLength = size;
            return buf;
        }
        finally { _d3d.Context.Unmap(_staging, 0); }
    }

    // ---- Çıktı ----
    private void DrainSync()
    {
        while (TryProcessOutput()) { }
    }

    /// <summary>Bir çıktı örneği almaya çalışır. Alındıysa true.</summary>
    private bool TryProcessOutput()
    {
        var osi = _mft.GetOutputStreamInfo(0);
        bool provides = (osi.Flags & ((int)OutputStreamInfoFlags.OutputStreamProvidesSamples | (int)OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;
        IMFSample? own = null;
        if (!provides)
        {
            own = MediaFactory.MFCreateSample();
            using var b = MediaFactory.MFCreateMemoryBuffer(Math.Max(osi.Size, _conv.OutW * _conv.OutH * 3 / 2));
            own.AddBuffer(b);
        }
        var odb = new OutputDataBuffer { StreamID = 0, Sample = own! };
        Result hr = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref odb, out _);
        try
        {
            if (hr == Vortice.MediaFoundation.ResultCode.TransformNeedMoreInput) return false;
            if (hr == Vortice.MediaFoundation.ResultCode.TransformStreamChange)
            {
                using var t = _mft.GetOutputAvailableType(0, 0);
                _mft.SetOutputType(0, t, 0);
                ReadSequenceHeader();
                return true;
            }
            hr.CheckError();
            var sample = odb.Sample;
            if (sample is null) return false;
            long ts = 0;
            try { ts = sample.SampleTime; } catch { }
            using var cb = sample.ConvertToContiguousBuffer();
            cb.Lock(out IntPtr p, out _, out int len);
            byte[] data;
            try { data = new byte[len]; Marshal.Copy(p, data, 0, len); }
            finally { cb.Unlock(); }
            if (len > 0) _outputs.Add(Finish(data, ts));
            return true;
        }
        finally
        {
            odb.Events?.Dispose();
            if (odb.Sample is not null && !ReferenceEquals(odb.Sample, own)) odb.Sample.Dispose();
            own?.Dispose();
        }
    }

    /// <summary>IDR'de SPS/PPS yoksa önbellektekini başa ekler (WebCodecs Annex B anahtar karede ister).</summary>
    private EncodedFrame Finish(byte[] data, long ts)
    {
        data = AnnexB.StripFiller(data); // CBR dolgusu (NAL 12) kod çözücüye bilgi taşımaz; durağan ekranda baskın
        bool idr = AnnexB.IsIdr(data);
        if (idr)
        {
            var ps = AnnexB.ExtractParameterSets(data);
            if (ps is not null) _seqHeader = ps;
            else if (_seqHeader is not null)
            {
                var merged = new byte[_seqHeader.Length + data.Length];
                _seqHeader.CopyTo(merged, 0);
                data.CopyTo(merged, _seqHeader.Length);
                data = merged;
            }
        }
        return new EncodedFrame(data, idr, ts);
    }

    private void EventLoop()
    {
        try
        {
            while (!_stopping)
            {
                using var ev = _events!.GetEvent(0);
                switch (ev.EventType)
                {
                    case MediaEventTypes.TransformNeedInput:
                        _needInput.Release();
                        break;
                    case MediaEventTypes.TransformHaveOutput:
                        TryProcessOutput();
                        break;
                    case MediaEventTypes.Error:
                        _error = "kodlayıcı hatası " + ev.Status;
                        return;
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stopping) _error = ex.Message;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopping = true;
        try { _mft.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
        try { _mft.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); } catch { }
        if (IsHardware)
        {
            // Asenkron MFT: Shutdown, bloklu GetEvent'i MF_E_SHUTDOWN ile serbest bırakır.
            try { using var sd = _mft.QueryInterfaceOrNull<IMFShutdown>(); sd?.Shutdown(); } catch { }
            _eventThread?.Join(1000);
        }
        _events?.Dispose();
        _api?.Dispose();
        try { _mft.Dispose(); } catch { }
        if (_activate is not null)
        {
            try { _activate.ShutdownObject(); } catch { }
            _activate.Dispose();
        }
        _manager?.Dispose();
        _staging?.Dispose();
        _conv.Dispose();
        _outputs.Dispose();
        _needInput.Dispose();
    }
}
