using System.Collections.Concurrent;
using System.Text.Json;
using Tme.Core.Devices;
using Tme.Core.Ether;
using Tme.Core.Net;
using Tme.Core.Screen;

namespace Tme.Core.Sessions;

/// <summary>Controller tarafı: bağlantı kurar ve birden çok ControllerSession'ı yönetir.</summary>
public sealed class ControllerManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Entry> _sessions = new();

    public string DisplayName { get; set; } = Environment.MachineName;
    public string RelayAddress { get; set; } = "";
    /// <summary>El sıkışma + karşı taraf onayı için azami süre; host onay beklemesinden (60 sn) uzun olmalı.</summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(75);

    public event Action<object>? SessionState;   // UI'ya session.state
    public event Action<string, string>? SessionClosed; // sessionId, reason
    public event Action<JsonElement>? InventoryReceived; // host envanteri (control olayı)
    public event Action<EtherState>? EtherUpdated;       // UI'ya ether.update
    public event Action<DeviceState>? DevicesUpdated;    // UI'ya device.update

    public sealed class Entry
    {
        public required ControllerSession Session { get; init; }
        public string Target = "";
        public string RemoteName = "";
        public string? Os;
        public string State = "connecting";
        public string Via = "direct";
        public string? Error;
        public Perms Perms = Perms.ViewOnly;
        public List<MonitorInfo> Monitors = new();
        public int MonitorIndex;
    }

    public IEnumerable<Entry> Sessions => _sessions.Values;
    public Entry? Get(string id) => _sessions.TryGetValue(id, out var e) ? e : null;

    /// <summary>sessionId verilmişse o oturum; verilmemişse tek açık oturum (birden çoksa null).</summary>
    public Entry? Resolve(string? id)
    {
        if (!string.IsNullOrEmpty(id)) return Get(id);
        var all = _sessions.Values.ToList();
        return all.Count == 1 ? all[0] : null;
    }

    public async Task<string> ConnectAsync(string target, string password, string mode, CancellationToken ct)
    {
        string digits = new(target.Where(char.IsDigit).ToArray());
        bool useRelay = mode == "relay" || (mode == "auto" && digits.Length == 9 && !target.Contains('.'));

        Stream raw;
        string via;
        if (useRelay)
        {
            if (string.IsNullOrWhiteSpace(RelayAddress)) throw new InvalidOperationException("Relay adresi ayarlı değil.");
            raw = await RelayConnector.ConnectAsync(RelayAddress, digits, ct).ConfigureAwait(false);
            via = "relay";
        }
        else
        {
            raw = await DirectConnector.ConnectAsync(target, ct).ConfigureAwait(false);
            via = "direct";
        }

        // Geçici sessionId (el sıkışma ilerlemesi için)
        string tempId = Guid.NewGuid().ToString("N")[..12];
        EmitState(tempId, target, via, "handshake", null, null);

        SecureChannel channel;
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshakeCts.CancelAfter(HandshakeTimeout);
        try
        {
            channel = await SecureChannel.ConnectAsClientAsync(raw, password,
                p =>
                {
                    if (p == HandshakeProgress.WaitingApproval)
                        EmitState(tempId, target, via, "waiting-approval", null, null);
                }, handshakeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await raw.DisposeAsync().ConfigureAwait(false);
            const string msg = "Karşı taraf yanıt vermedi (zaman aşımı).";
            EmitState(tempId, target, via, "failed", msg, null);
            throw new TimeoutException(msg);
        }
        catch (AuthenticationFailedException ex)
        {
            EmitState(tempId, target, via, "failed", ex.Message, null);
            throw;
        }
        catch (Exception ex)
        {
            EmitState(tempId, target, via, "failed", ex.Message, null);
            throw;
        }

        var session = new ControllerSession(channel, via);
        var entry = new Entry { Session = session, Target = target, Via = via, State = "connected" };
        _sessions[session.SessionId] = entry;

        session.ControlReceived += el => OnControl(entry, el);
        session.Peripherals.EtherUpdated += st => EtherUpdated?.Invoke(st);
        session.Peripherals.DevicesUpdated += st => DevicesUpdated?.Invoke(st);
        session.Closed += reason =>
        {
            entry.State = "closed";
            _sessions.TryRemove(session.SessionId, out _);
            SessionClosed?.Invoke(session.SessionId, reason);
        };
        session.Start(DisplayName, ControllerSession.DefaultCodecs);

        // tempId kapandı; gerçek session.state yayınla
        EmitEntry(entry, session.SessionId);
        return session.SessionId;
    }

    private void OnControl(Entry entry, JsonElement el)
    {
        if (!el.TryGetProperty("type", out var t)) return;
        switch (t.GetString())
        {
            case "welcome":
                entry.RemoteName = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                entry.Os = el.TryGetProperty("os", out var o) ? o.GetString() : null;
                if (el.TryGetProperty("permissions", out var pe)) entry.Perms = pe.Deserialize<Perms>() ?? Perms.ViewOnly;
                if (el.TryGetProperty("monitors", out var m)) entry.Monitors = m.Deserialize<List<MonitorInfo>>() ?? new();
                if (el.TryGetProperty("monitorIndex", out var mi)) entry.MonitorIndex = mi.GetInt32();
                EmitEntry(entry, EntryId(entry));
                break;
            case "permissions":
                if (el.TryGetProperty("permissions", out var pp)) entry.Perms = pp.Deserialize<Perms>() ?? entry.Perms;
                EmitEntry(entry, EntryId(entry));
                break;
            case "monitors":
                if (el.TryGetProperty("monitors", out var m2)) entry.Monitors = m2.Deserialize<List<MonitorInfo>>() ?? new();
                EmitEntry(entry, EntryId(entry));
                break;
            case "inventory":
                if (el.TryGetProperty("data", out var inv)) InventoryReceived?.Invoke(inv.Clone());
                break;
        }
    }

    private string EntryId(Entry entry) => _sessions.FirstOrDefault(kv => kv.Value == entry).Key ?? "";

    private void EmitEntry(Entry e, string id) => SessionState?.Invoke(new
    {
        sessionId = id, target = e.Target, remoteName = e.RemoteName, os = e.Os,
        state = e.State, via = e.Via, error = e.Error, perms = e.Perms,
        monitors = e.Monitors, monitorIndex = e.MonitorIndex,
    });

    private void EmitState(string id, string target, string via, string state, string? error, string? _)
        => SessionState?.Invoke(new { sessionId = id, target, via, state, error });

    public async Task DisconnectAsync(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var e))
        {
            await e.Session.DisposeAsync().ConfigureAwait(false);
            SessionClosed?.Invoke(sessionId, "kapatıldı");
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var e in _sessions.Values) await e.Session.DisposeAsync().ConfigureAwait(false);
        _sessions.Clear();
    }
}
