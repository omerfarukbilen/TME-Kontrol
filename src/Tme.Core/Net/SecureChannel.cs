using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Tme.Core.Protocol;

namespace Tme.Core.Net;

/// <summary>
/// Şifreli, karşılıklı kimlik doğrulamalı çift yönlü kanal. docs/PROTOKOL.md §2 (el sıkışma) ve §3 (kayıt katmanı).
/// Ham bir akışı (TCP veya relay köprüsü) sarar.
/// </summary>
public sealed class SecureChannel : IAsyncDisposable
{
    private static readonly byte[] InfoPrefix = "TME-K v1"u8.ToArray();
    private static readonly byte[] CTag = "C"u8.ToArray();
    private static readonly byte[] HTag = "H"u8.ToArray();

    private readonly Stream _raw;
    private readonly AesGcm _sendAes;
    private readonly AesGcm _recvAes;
    private ulong _sendCounter;
    private ulong _recvCounter;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _lenBuf = new byte[4];
    private bool _disposed;

    public string RemoteHostId { get; }

    private SecureChannel(Stream raw, byte[] sendKey, byte[] recvKey, string remoteHostId)
    {
        _raw = raw;
        _sendAes = new AesGcm(sendKey, 16);
        _recvAes = new AesGcm(recvKey, 16);
        RemoteHostId = remoteHostId;
    }

    // ---- Controller (istemci) el sıkışması ----
    public static async Task<SecureChannel> ConnectAsClientAsync(
        Stream raw, string password, Action<HandshakeProgress>? progress, CancellationToken ct)
    {
        progress?.Invoke(HandshakeProgress.Connecting);
        using var dh = Crypto.NewEphemeral();
        var clientPub = Crypto.ExportPublic(dh);
        var clientNonce = Crypto.RandomBytes(Wire.NonceSize);

        var hello = new byte[Wire.ClientHelloSize];
        var w = new ByteIO.Writer(hello);
        w.Bytes(Wire.ClientMagic);
        w.U16(Wire.Version);
        w.U8(0); // flags
        w.Bytes(clientPub);
        w.Bytes(clientNonce);
        await raw.WriteAsync(hello, ct).ConfigureAwait(false);
        await raw.FlushAsync(ct).ConfigureAwait(false);
        progress?.Invoke(HandshakeProgress.Sent);

        var server = await raw.ReadExactlyAsync(Wire.ServerHelloSize, ct).ConfigureAwait(false);
        var sh = ParseServerHello(server);

        var keys = DeriveKeys(hello, server, dh, sh.ServerPub, clientNonce, sh.ServerNonce, sh.Salt, sh.Iterations, password);

        var clientConfirm = Crypto.HmacSha256(keys.Confirm, Concat(CTag, keys.Transcript));
        await raw.WriteAsync(clientConfirm, ct).ConfigureAwait(false);
        await raw.FlushAsync(ct).ConfigureAwait(false);

        // AuthResult: 0x02 (pending, tekrarlanabilir) → 0x00+reason veya 0x01+HMAC(32)
        while (true)
        {
            var first = await raw.ReadExactlyAsync(1, ct).ConfigureAwait(false);
            switch (first[0])
            {
                case Wire.AuthPending:
                    progress?.Invoke(HandshakeProgress.WaitingApproval);
                    continue;
                case Wire.AuthFail:
                    var reason = await raw.ReadExactlyAsync(1, ct).ConfigureAwait(false);
                    throw new AuthenticationFailedException((AuthFailReason)reason[0]);
                case Wire.AuthOk:
                    var serverMac = await raw.ReadExactlyAsync(32, ct).ConfigureAwait(false);
                    var expected = Crypto.HmacSha256(keys.Confirm, Concat(HTag, keys.Transcript));
                    if (!Crypto.FixedEquals(serverMac, expected))
                        throw new InvalidDataException("Sunucu doğrulaması başarısız (olası ortadaki adam).");
                    progress?.Invoke(HandshakeProgress.Authenticated);
                    // Controller gönderirken kC2S, alırken kS2C kullanır.
                    return new SecureChannel(raw, keys.C2S, keys.S2C, sh.HostId);
                default:
                    throw new InvalidDataException("Beklenmeyen kimlik doğrulama yanıtı.");
            }
        }
    }

    // ---- Host (sunucu) el sıkışması ----
    public static async Task<SecureChannel> AcceptAsServerAsync(Stream raw, HostAuthOptions options, CancellationToken ct)
    {
        var hello = await raw.ReadExactlyAsync(Wire.ClientHelloSize, ct).ConfigureAwait(false);
        var ch = ParseClientHello(hello);
        var clientPub = ch.ClientPub;
        var clientNonce = ch.ClientNonce;

        using var dh = Crypto.NewEphemeral();
        var serverPub = Crypto.ExportPublic(dh);
        var serverNonce = Crypto.RandomBytes(Wire.NonceSize);

        var sh = new byte[Wire.ServerHelloSize];
        var w = new ByteIO.Writer(sh);
        w.Bytes(Wire.ServerMagic);
        w.U16(Wire.Version);
        w.Bytes(serverPub);
        w.Bytes(serverNonce);
        w.Bytes(options.Salt);
        w.U32((uint)options.Iterations);
        w.Bytes(Encoding.ASCII.GetBytes(options.HostId));
        await raw.WriteAsync(sh, ct).ConfigureAwait(false);
        await raw.FlushAsync(ct).ConfigureAwait(false);

        var clientConfirm = await raw.ReadExactlyAsync(32, ct).ConfigureAwait(false);

        // Kaba kuvvet kontrolü
        string endpoint = IpOf(options, raw);
        string ip = ThrottleKey(endpoint);
        if (options.Throttle.IsLocked(ip))
        {
            await WriteFail(raw, AuthFailReason.Locked, ct).ConfigureAwait(false);
            throw new AuthenticationFailedException(AuthFailReason.Locked);
        }
        // Ortak anahtar (IP'si bilinmeyen relay): kilit yok, art arda hatalardan sonra sıralı + artan gecikme.
        var wait = options.Throttle.ReserveAttempt(ip);
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);

        // Ortak sır + transcript (parola bağımsız)
        using var peer = Crypto.ImportPublic(clientPub);
        var shared = Crypto.RawSharedSecret(dh, peer);
        var transcript = Crypto.Sha256(hello, sh);

        // Her parolayı dene
        HostCredential? matched = null;
        DerivedKeys? matchedKeys = null;
        foreach (var cred in options.GetCredentials())
        {
            var keys = DeriveFrom(shared, cred.Password, options.Salt, options.Iterations,
                clientNonce, serverNonce, transcript);
            var expected = Crypto.HmacSha256(keys.Confirm, Concat(CTag, transcript));
            if (Crypto.FixedEquals(clientConfirm, expected))
            {
                matched = cred;
                matchedKeys = keys;
                break;
            }
        }

        if (matched is null || matchedKeys is null)
        {
            bool locked = options.Throttle.RegisterFailure(ip);
            await Task.Delay(options.Throttle.FailureDelay, ct).ConfigureAwait(false);
            await WriteFail(raw, locked ? AuthFailReason.Locked : AuthFailReason.BadPassword, ct).ConfigureAwait(false);
            throw new AuthenticationFailedException(AuthFailReason.BadPassword);
        }
        options.Throttle.RegisterSuccess(ip);

        // Kullanıcı onayı
        if (options.Authorize is not null)
        {
            await raw.WriteAsync(new byte[] { Wire.AuthPending }, ct).ConfigureAwait(false);
            await raw.FlushAsync(ct).ConfigureAwait(false);

            // Onay beklerken controller veri göndermez (AuthResult bekler). Bekleyen 1 baytlık okuma EOF/hata
            // verirse karşı taraf vazgeçmiştir → onay beklemesi iptal. Gelen bayt kaybolmaz (PeerProbeStream).
            var probe = new PeerProbeStream(raw);
            raw = probe;
            AuthDecision decision;
            using (var peerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                using var reg = probe.OnPeerGone(() => { try { peerCts.Cancel(); } catch (ObjectDisposedException) { } });
                try
                {
                    decision = await options.Authorize(new AuthContext(matched.Value.IsPermanent, endpoint), peerCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (probe.PeerGone && !ct.IsCancellationRequested)
                {
                    decision = AuthDecision.Reject;
                }
            }
            if (probe.PeerGone) throw new IOException("Karşı taraf onay beklerken bağlantıyı kapattı.");
            if (decision != AuthDecision.Accept)
            {
                await WriteFail(raw, AuthFailReason.Rejected, ct).ConfigureAwait(false);
                throw new AuthenticationFailedException(AuthFailReason.Rejected);
            }
        }

        var serverMac = Crypto.HmacSha256(matchedKeys.Confirm, Concat(HTag, transcript));
        var ok = new byte[33];
        ok[0] = Wire.AuthOk;
        serverMac.CopyTo(ok, 1);
        await raw.WriteAsync(ok, ct).ConfigureAwait(false);
        await raw.FlushAsync(ct).ConfigureAwait(false);

        // Host gönderirken kS2C, alırken kC2S kullanır.
        return new SecureChannel(raw, matchedKeys.S2C, matchedKeys.C2S, options.HostId);
    }

    // ---- Kayıt katmanı (§3) ----
    public async ValueTask WriteRecordAsync(ReadOnlyMemory<byte> plaintext, CancellationToken ct = default)
    {
        if (plaintext.Length > Wire.MaxRecordPlaintext)
            throw new ArgumentException("Kayıt çok büyük.", nameof(plaintext));
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int ctLen = plaintext.Length + 16;
            var rented = ArrayPool<byte>.Shared.Rent(4 + ctLen);
            try
            {
                EncryptInto(_sendAes, _sendCounter++, plaintext, rented);
                await _raw.WriteAsync(rented.AsMemory(0, 4 + ctLen), ct).ConfigureAwait(false);
                await _raw.FlushAsync(ct).ConfigureAwait(false);
            }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>Bir kaydı çözer. Dönen tampon ArrayPool'dandır; <see cref="ReturnBuffer"/> ile iade edin.</summary>
    public async ValueTask<(byte[] Buffer, int Length)> ReadRecordAsync(CancellationToken ct = default)
    {
        await _raw.ReadExactlyAsync(_lenBuf, ct).ConfigureAwait(false);
        int ctLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(_lenBuf);
        if (ctLen < 16 || ctLen > Wire.MaxRecordPlaintext + 16)
            throw new InvalidDataException("Geçersiz kayıt uzunluğu.");
        var cipherBuf = ArrayPool<byte>.Shared.Rent(ctLen);
        try
        {
            await _raw.ReadExactlyAsync(cipherBuf.AsMemory(0, ctLen), ct).ConfigureAwait(false);
            int ptLen = ctLen - 16;
            var outBuf = ArrayPool<byte>.Shared.Rent(ptLen);
            try
            {
                DecryptInto(_recvAes, _recvCounter++, cipherBuf, ptLen, outBuf);
            }
            catch (CryptographicException)
            {
                ArrayPool<byte>.Shared.Return(outBuf);
                throw new InvalidDataException("Kayıt bütünlüğü doğrulanamadı.");
            }
            return (outBuf, ptLen);
        }
        finally { ArrayPool<byte>.Shared.Return(cipherBuf); }
    }

    public static void ReturnBuffer(byte[] buffer) => ArrayPool<byte>.Shared.Return(buffer);

    /// <summary>
    /// Yazma yönünü kapatır (TCP FIN): karşı taraf bekleyen tüm kayıtları okuyup EOF görür. Yazılmakta olan
    /// kayıt yarım kalmasın diye yazma kilidi alınır. Alttaki akış TCP soketi değilse (ör. WebSocket) false.
    /// </summary>
    internal async ValueTask<bool> ShutdownSendAsync(TimeSpan timeout)
    {
        var s = _raw;
        while (true)
        {
            if (s is RemoteEndpointStream r) s = r.Inner;
            else if (s is PeerProbeStream p) s = p.Inner;
            else break;
        }
        if (s is not NetworkStream ns) return false;
        try
        {
            if (!await _writeLock.WaitAsync(timeout).ConfigureAwait(false)) return false;
            try { ns.Socket.Shutdown(SocketShutdown.Send); return true; }
            finally { _writeLock.Release(); }
        }
        catch (Exception e) when (e is ObjectDisposedException or SocketException) { return false; }
    }

    private sealed record ServerHelloData(byte[] ServerPub, byte[] ServerNonce, byte[] Salt, int Iterations, string HostId);
    private sealed record ClientHelloData(byte[] ClientPub, byte[] ClientNonce);

    private static ServerHelloData ParseServerHello(byte[] server)
    {
        var r = new ByteIO.Reader(server);
        if (!r.Bytes(4).SequenceEqual(Wire.ServerMagic)) throw new InvalidDataException("Geçersiz sunucu yanıtı.");
        ushort ver = r.U16();
        if (ver != Wire.Version) throw new InvalidDataException($"Sürüm uyumsuz (sunucu {ver}).");
        var serverPub = r.Bytes(Wire.PublicKeySize).ToArray();
        var serverNonce = r.Bytes(Wire.NonceSize).ToArray();
        var salt = r.Bytes(Wire.SaltSize).ToArray();
        int iterations = (int)r.U32();
        var hostId = Encoding.ASCII.GetString(r.Bytes(Wire.HostIdSize));
        return new ServerHelloData(serverPub, serverNonce, salt, iterations, hostId);
    }

    private static ClientHelloData ParseClientHello(byte[] hello)
    {
        var r = new ByteIO.Reader(hello);
        if (!r.Bytes(4).SequenceEqual(Wire.ClientMagic)) throw new InvalidDataException("Geçersiz istemci merhabası.");
        ushort ver = r.U16();
        if (ver != Wire.Version) throw new InvalidDataException($"Sürüm uyumsuz (istemci {ver}).");
        r.U8(); // flags
        var clientPub = r.Bytes(Wire.PublicKeySize).ToArray();
        var clientNonce = r.Bytes(Wire.NonceSize).ToArray();
        return new ClientHelloData(clientPub, clientNonce);
    }

    private static void MakeNonce(ulong counter, Span<byte> nonce)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], counter);
    }

    /// <summary>dest düzeni: len:u32 || ciphertext || tag(16). Senkron (async metottan çağrılır).</summary>
    private static void EncryptInto(AesGcm aes, ulong counter, ReadOnlyMemory<byte> plaintext, byte[] dest)
    {
        int ptLen = plaintext.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(dest, (uint)(ptLen + 16));
        Span<byte> nonce = stackalloc byte[12];
        MakeNonce(counter, nonce);
        aes.Encrypt(nonce, plaintext.Span, dest.AsSpan(4, ptLen), dest.AsSpan(4 + ptLen, 16));
    }

    private static void DecryptInto(AesGcm aes, ulong counter, byte[] cipherBuf, int ptLen, byte[] outBuf)
    {
        Span<byte> nonce = stackalloc byte[12];
        MakeNonce(counter, nonce);
        aes.Decrypt(nonce, cipherBuf.AsSpan(0, ptLen), cipherBuf.AsSpan(ptLen, 16), outBuf.AsSpan(0, ptLen));
    }

    // ---- Anahtar türetme yardımcıları ----
    private sealed record DerivedKeys(byte[] C2S, byte[] S2C, byte[] Confirm, byte[] Transcript);

    private static DerivedKeys DeriveKeys(byte[] clientHello, byte[] serverHello, ECDiffieHellman dh,
        byte[] serverPub, byte[] clientNonce, byte[] serverNonce, byte[] salt, int iterations, string password)
    {
        using var peer = Crypto.ImportPublic(serverPub);
        var shared = Crypto.RawSharedSecret(dh, peer);
        var transcript = Crypto.Sha256(clientHello, serverHello);
        return DeriveFrom(shared, password, salt, iterations, clientNonce, serverNonce, transcript);
    }

    private static DerivedKeys DeriveFrom(byte[] shared, string password, byte[] salt, int iterations,
        byte[] clientNonce, byte[] serverNonce, byte[] transcript)
    {
        var pw = Crypto.Pbkdf2(password, salt, iterations);
        var ikm = Concat(shared, pw);
        var hkdfSalt = Concat(clientNonce, serverNonce);
        var info = Concat(InfoPrefix, transcript);
        var okm = Crypto.Hkdf(ikm, hkdfSalt, info, 96);
        return new DerivedKeys(okm[..32], okm[32..64], okm[64..96], transcript);
    }

    private static async Task WriteFail(Stream raw, AuthFailReason reason, CancellationToken ct)
    {
        try { await raw.WriteAsync(new[] { Wire.AuthFail, (byte)reason }, ct).ConfigureAwait(false); await raw.FlushAsync(ct).ConfigureAwait(false); }
        catch { /* yut */ }
    }

    private static string IpOf(HostAuthOptions o, Stream raw) => o.HostId.Length > 0 && raw is RemoteEndpointStream res ? res.RemoteEndPoint : "?";

    /// <summary>Sınırlama anahtarı: adresin IP kısmı (kaynak port her bağlantıda değişir, anahtara girmez).
    /// WS taşımada adres tünel başlığından gelen istemci IP'sidir (WsHostListener.ResolveClientAddress).
    /// Relay'de etiket "relay/&lt;controller IP&gt;" (relay incoming.ip gönderdiyse) → o IP; IP yoksa (eski relay)
    /// tüm relay bağlantıları <see cref="AuthThrottle.SharedRelayKey"/> ortak anahtarını paylaşır.</summary>
    internal static string ThrottleKey(string endpoint)
    {
        if (endpoint == "relay" || endpoint.StartsWith("relay/", StringComparison.Ordinal))
            return RelayProto.TryNormalizeIp(endpoint.Length > 6 ? endpoint[6..] : null) ?? AuthThrottle.SharedRelayKey;
        return System.Net.IPEndPoint.TryParse(endpoint, out var ep)
            ? (ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address).ToString()
            : endpoint;
    }

    private static byte[] Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var buf = new byte[a.Length + b.Length];
        a.CopyTo(buf);
        b.CopyTo(buf.AsSpan(a.Length));
        return buf;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _sendAes.Dispose();
        _recvAes.Dispose();
        _writeLock.Dispose();
        try { await _raw.DisposeAsync().ConfigureAwait(false); } catch { }
    }
}

/// <summary>
/// Onay beklerken karşı tarafın kapanışını izleyen sarmalayıcı: kurulunca içteki akışta 1 baytlık okuma başlatır.
/// Okuma 0 (EOF) ya da hata ile biterse <see cref="PeerGone"/>. Okuma bir bayt getirirse bayt saklanır ve sonraki
/// ilk okumada döner — akıştan veri kaybolmaz, bekleyen okuma iptal edilmez (WebSocket'te iptal soketi bozardı).
/// </summary>
internal sealed class PeerProbeStream : Stream
{
    private readonly Stream _inner;
    internal Stream Inner => _inner;
    private readonly byte[] _one = new byte[1];
    private readonly CancellationTokenSource _gone = new();
    private Task<int>? _probe;

    public PeerProbeStream(Stream inner)
    {
        _inner = inner;
        _probe = inner.ReadAsync(_one.AsMemory(0, 1)).AsTask();
        _probe.ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || t.Result == 0)
                try { _gone.Cancel(); } catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public bool PeerGone => _gone.IsCancellationRequested;

    /// <summary>Karşı taraf kapanınca (ya da zaten kapanmışsa hemen) çağrılır.</summary>
    public CancellationTokenRegistration OnPeerGone(Action action) => _gone.Token.Register(action);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var p = _probe;
        if (p is null) return await _inner.ReadAsync(buffer, ct).ConfigureAwait(false);
        if (buffer.IsEmpty) return 0;
        int n = await p.WaitAsync(ct).ConfigureAwait(false); // iptalde _probe yerinde kalır
        _probe = null;
        if (n == 0) return 0;
        buffer.Span[0] = _one[0];
        return 1;
    }

    public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => ReadAsync(b.AsMemory(o, c), ct).AsTask();
    public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) => _inner.WriteAsync(b, ct);
    public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) => _inner.WriteAsync(b, o, c, ct);
    public override void Write(byte[] b, int o, int c) => _inner.Write(b, o, c);
    public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) { _inner.Dispose(); _gone.Dispose(); } }
    public override async ValueTask DisposeAsync() { await _inner.DisposeAsync().ConfigureAwait(false); _gone.Dispose(); }
}

/// <summary>Uzak uç nokta adresini taşıyan akış sarmalayıcı (throttle anahtarı için).</summary>
public sealed class RemoteEndpointStream(Stream inner, string remoteEndPoint) : Stream
{
    public string RemoteEndPoint { get; } = remoteEndPoint;
    internal Stream Inner => inner;
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override int Read(byte[] b, int o, int c) => inner.Read(b, o, c);
    public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => inner.ReadAsync(b, ct);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) => inner.WriteAsync(b, ct);
    public override void Write(byte[] b, int o, int c) => inner.Write(b, o, c);
    public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); }
    public override async ValueTask DisposeAsync() => await inner.DisposeAsync().ConfigureAwait(false);
}
