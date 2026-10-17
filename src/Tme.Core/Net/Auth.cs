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

/// <summary>IP başına kaba kuvvet koruması: pencere içinde çok deneme → geçici kilit.</summary>
public sealed class AuthThrottle
{
    private readonly record struct Entry(int Failures, DateTimeOffset WindowStart, DateTimeOffset LockedUntil);
    private readonly ConcurrentDictionary<string, Entry> _map = new();

    public int MaxFailures { get; init; } = 5;
    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan Lockout { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan FailureDelay { get; init; } = TimeSpan.FromSeconds(1);

    public bool IsLocked(string ip)
    {
        var now = DateTimeOffset.UtcNow;
        return _map.TryGetValue(ip, out var e) && e.LockedUntil > now;
    }

    public void RegisterSuccess(string ip) => _map.TryRemove(ip, out _);

    /// <summary>Başarısızlığı kaydeder; artık kilitli ise true döner.</summary>
    public bool RegisterFailure(string ip)
    {
        var now = DateTimeOffset.UtcNow;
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
