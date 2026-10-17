using System.Collections.Concurrent;
using Tme.Core.Protocol;

namespace Tme.Core.Net;

/// <summary>El sıkışma ilerleme bildirimi (controller arayüzü için).</summary>
public enum HandshakeProgress { Connecting, Sent, WaitingApproval, Authenticated }

/// <summary>Controller tarafı kimlik doğrulama başarısız olduğunda fırlatılır.</summary>
public sealed class AuthenticationFailedException(AuthFailReason reason)
    : Exception(reason switch
    {
        AuthFailReason.BadPassword => "Parola hatalı.",
        AuthFailReason.Rejected => "Bağlantı karşı tarafça reddedildi.",
        AuthFailReason.Locked => "Çok fazla hatalı deneme. Bir süre sonra tekrar deneyin.",
        AuthFailReason.Busy => "Karşı taraf meşgul.",
        _ => "Kimlik doğrulama başarısız.",
    })
{
    public AuthFailReason Reason { get; } = reason;
}

/// <summary>Host tarafında bir parola kaydı.</summary>
public readonly record struct HostCredential(string Password, bool IsPermanent);

/// <summary>Onay geri çağrısına verilen bağlam.</summary>
public sealed record AuthContext(bool UsedPermanentPassword, string RemoteEndPoint);

/// <summary>Host kullanıcısının gelen bağlantı için kararı.</summary>
public enum AuthDecision { Accept, Reject }

/// <summary>Host tarafı kimlik doğrulama seçenekleri.</summary>
public sealed class HostAuthOptions
{
    public required string HostId { get; init; }
    public required byte[] Salt { get; init; }
    public int Iterations { get; init; } = Wire.DefaultPbkdf2Iterations;
    /// <summary>O an geçerli parolaları döndürür (geçici + varsa kalıcı).</summary>
    public required Func<IReadOnlyList<HostCredential>> GetCredentials { get; init; }
    /// <summary>Client HMAC'i doğru bir parolayla eşleştikten SONRA çağrılır. null ise otomatik kabul.</summary>
    public Func<AuthContext, CancellationToken, Task<AuthDecision>>? Authorize { get; init; }
    public AuthThrottle Throttle { get; init; } = new();
}

/// <summary>
/// IP başına kaba kuvvet koruması: pencere içinde çok deneme → geçici kilit.
/// <see cref="SharedRelayKey"/> (gerçek IP'si bilinmeyen relay bağlantıları) kilitlenmez — kilit tüm relay
/// kullanıcılarını dışarıda bırakırdı. Onun yerine art arda <see cref="MaxFailures"/> hatadan sonra her deneme
/// artan gecikmeyle sıraya girer (<see cref="ReserveAttempt"/>): host ID'si başına küresel hız sınırı.
/// </summary>
public sealed class AuthThrottle
{
    /// <summary>IP'si bilinmeyen tüm relay bağlantılarının ortak sınırlama anahtarı.</summary>
    public const string SharedRelayKey = "relay";

    private readonly record struct Entry(int Failures, DateTimeOffset WindowStart, DateTimeOffset LockedUntil);
    private readonly ConcurrentDictionary<string, Entry> _map = new();

    private readonly record struct SharedEntry(int Failures, DateTimeOffset LastFailure, DateTimeOffset NextSlot);
    private readonly Dictionary<string, SharedEntry> _shared = new();

    public int MaxFailures { get; init; } = 5;
    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan Lockout { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan FailureDelay { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Ortak anahtarda denemeler arası azami gecikme.</summary>
    public TimeSpan MaxSharedDelay { get; init; } = TimeSpan.FromSeconds(60);

    public static bool IsShared(string key) => key == SharedRelayKey;

    public bool IsLocked(string ip)
    {
        if (IsShared(ip)) return false;
        var now = DateTimeOffset.UtcNow;
        return _map.TryGetValue(ip, out var e) && e.LockedUntil > now;
    }

    public void RegisterSuccess(string ip)
    {
        if (IsShared(ip)) { lock (_shared) _shared.Remove(ip); return; }
        _map.TryRemove(ip, out _);
    }

    /// <summary>
    /// Parola doğrulamasından önce beklenecek süre. Yalnız ortak anahtarda ve art arda <see cref="MaxFailures"/>
    /// hatadan sonra sıfırdan büyüktür: gecikme her hatada ikiye katlanır (FailureDelay·2^(n−Max), en çok
    /// <see cref="MaxSharedDelay"/>) ve eşzamanlı denemeler birbirinin ardına dizilir.
    /// </summary>
    public TimeSpan ReserveAttempt(string key)
    {
        if (!IsShared(key)) return TimeSpan.Zero;
        var now = DateTimeOffset.UtcNow;
        lock (_shared)
        {
            if (!_shared.TryGetValue(key, out var e)) return TimeSpan.Zero;
            if (now - e.LastFailure > Window) { _shared.Remove(key); return TimeSpan.Zero; }
            if (e.Failures < MaxFailures) return TimeSpan.Zero;
            var delay = SharedDelay(e.Failures);
            var slot = (e.NextSlot > now ? e.NextSlot : now) + delay;
            _shared[key] = e with { NextSlot = slot };
            return slot - now;
        }
    }

    private TimeSpan SharedDelay(int failures)
    {
        int exp = Math.Min(failures - MaxFailures, 16);
        var d = TimeSpan.FromTicks(FailureDelay.Ticks * (1L << exp));
        return d > MaxSharedDelay ? MaxSharedDelay : d;
    }

    /// <summary>Başarısızlığı kaydeder; artık kilitli ise true döner (ortak anahtar asla kilitlenmez).</summary>
    public bool RegisterFailure(string ip)
    {
        var now = DateTimeOffset.UtcNow;
        if (IsShared(ip))
        {
            lock (_shared)
            {
                _shared.TryGetValue(ip, out var e);
                int f = now - e.LastFailure > Window ? 1 : e.Failures + 1;
                _shared[ip] = new SharedEntry(f, now, e.NextSlot);
            }
            return false;
        }
        var updated = _map.AddOrUpdate(ip,
            _ => new Entry(1, now, DateTimeOffset.MinValue),
            (_, e) =>
            {
                if (now - e.WindowStart > Window) return new Entry(1, now, DateTimeOffset.MinValue);
                int f = e.Failures + 1;
                var locked = f >= MaxFailures ? now + Lockout : e.LockedUntil;
                return new Entry(f, e.WindowStart, locked);
            });
        return updated.LockedUntil > now;
    }
}
