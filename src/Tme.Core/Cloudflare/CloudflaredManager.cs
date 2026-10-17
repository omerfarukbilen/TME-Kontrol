using System.Text.RegularExpressions;

namespace Tme.Core.Cloudflare;

public enum CloudflaredState { Stopped, Starting, Running, Missing, Error }

public sealed class CloudflaredOptions
{
    /// <summary>Beklenmedik ölümde en çok kaç kez yeniden başlatılır.</summary>
    public int MaxRestarts { get; init; } = 3;
    /// <summary>İlk yeniden deneme beklemesi; her denemede iki katına çıkar (2, 4, 8 sn).</summary>
    public TimeSpan RestartBaseDelay { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>StartAsync'in adres/bağlantı için en çok bekleyeceği süre.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(45);
}

/// <summary>
/// Cloudflare'in resmi cloudflared aracını yönetir.
/// Hızlı tünel: <c>cloudflared tunnel --url http://127.0.0.1:PORT --no-autoupdate</c>, adres çıktıdan okunur.
/// Kalıcı tünel: <c>cloudflared tunnel --no-autoupdate run</c>; token TUNNEL_TOKEN ortam değişkeniyle verilir
/// (komut satırında görünmez), genel adres kullanıcıdan gelir.
/// </summary>
public sealed class CloudflaredManager : IDisposable
{
    private static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);
    private static readonly Regex QuickUrl =
        new(@"https://(?!api\.)[a-z0-9][a-z0-9-]*\.trycloudflare\.com\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ErrLine = new(@"\b(ERR|FTL|error)\b", RegexOptions.Compiled);

    private readonly object _gate = new();
    private readonly CloudflaredLocator _locator;
    private readonly IProcessLauncher _launcher;
    private readonly CloudflaredOptions _opt;

    private ILaunchedProcess? _proc;
    private int _generation;          // her Start/Stop/Fail'de artar; eski süreç olayları yok sayılır
    private int _restarts;
    private CancellationTokenSource? _sessionCts;
    private TaskCompletionSource<bool>? _ready;
    private ProcessLaunchSpec? _spec;
    private string? _secret;
    private string? _fixedUrl;        // kalıcı tünelde kullanıcının girdiği adres
    private string? _lastOutputError;
    private bool _disposed;

    private CloudflaredState _state = CloudflaredState.Stopped;
    private string? _publicUrl;
    private string? _lastError;

    public CloudflaredManager(CloudflaredLocator? locator = null, IProcessLauncher? launcher = null,
        CloudflaredOptions? options = null)
    {
        _locator = locator ?? new CloudflaredLocator();
        _launcher = launcher ?? new SystemProcessLauncher();
        _opt = options ?? new CloudflaredOptions();
    }

    public CloudflaredState State { get { lock (_gate) return _state; } }
    public string? PublicUrl { get { lock (_gate) return _publicUrl; } }
    /// <summary>Son hata; token her zaman maskelenmiş olur.</summary>
    public string? LastError { get { lock (_gate) return _lastError; } }
    /// <summary>Son StartAsync'te yapılan arama (missing ise InstallHint/InstallUrl buradadır).</summary>
    public CloudflaredLocation? Location { get; private set; }

    public event EventHandler<CloudflaredState>? StateChanged;
    /// <summary>cloudflared çıktı satırları (ANSI temizlenmiş, token maskelenmiş) — tanılama için.</summary>
    public event Action<string>? OutputLine;

    /// <summary>Hızlı tünel açar. Çalışırsa trycloudflare adresini, olmazsa null döner (State/LastError'a bakın).</summary>
    public Task<string?> StartAsync(int localPort, CancellationToken ct = default)
    {
        if (localPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(localPort));
        var args = new[] { "tunnel", "--url", $"http://127.0.0.1:{localPort}", "--no-autoupdate" };
        return StartCoreAsync(args, env: null, secret: null, fixedUrl: null, ct);
    }

    /// <summary>
    /// Kullanıcının kendi Cloudflare hesabındaki kalıcı tüneli token ile çalıştırır.
    /// Yönlendirme (genel adres → yerel port) Cloudflare panelinde tanımlıdır; publicUrl yalnız gösterim içindir.
    /// </summary>
    public Task<string?> StartWithTokenAsync(string token, string publicUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace))
            throw new ArgumentException("Geçersiz tünel token'ı.", nameof(token));
        if (!Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Genel adres https:// ile başlayan tam bir adres olmalı.", nameof(publicUrl));
        var args = new[] { "tunnel", "--no-autoupdate", "run" };
        var env = new Dictionary<string, string> { ["TUNNEL_TOKEN"] = token };
        return StartCoreAsync(args, env, token, uri.ToString().TrimEnd('/'), ct);
    }

    private async Task<string?> StartCoreAsync(string[] args, IReadOnlyDictionary<string, string>? env,
        string? secret, string? fixedUrl, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await StopAsync().ConfigureAwait(false);

        var loc = _locator.Locate();
        Location = loc;
        if (!loc.Found)
        {
            Transition(() => { _state = CloudflaredState.Missing; _lastError = loc.InstallHint; _publicUrl = null; });
            return null;
        }

        int gen;
        TaskCompletionSource<bool> ready;
        lock (_gate)
        {
            gen = ++_generation;
            _restarts = 0;
            _spec = new ProcessLaunchSpec(loc.Path!, args, env);
            _secret = secret;
            _fixedUrl = fixedUrl;
            _lastOutputError = null;
            _sessionCts = new CancellationTokenSource();
            _ready = ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Transition(() => { _state = CloudflaredState.Starting; _lastError = null; _publicUrl = null; });
        Launch(gen);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_opt.StartTimeout);
        try
        {
            await ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) { await StopAsync().ConfigureAwait(false); throw; }
            Fail(gen, "Cloudflare tüneli zamanında açılamadı (zaman aşımı).");
            return null;
        }
        lock (_gate) return gen == _generation && _state == CloudflaredState.Running ? _publicUrl : null;
    }

    private void Launch(int gen)
    {
        ProcessLaunchSpec spec;
        lock (_gate)
        {
            if (gen != _generation) return;
            spec = _spec!;
        }

        ILaunchedProcess p;
        try
        {
            p = _launcher.Start(spec, line => OnLine(gen, line));
        }
        catch (Exception ex)
        {
            Fail(gen, "cloudflared başlatılamadı: " + ex.Message);
            return;
        }

        bool stale;
        lock (_gate)
        {
            stale = gen != _generation;
            if (!stale) _proc = p;
        }
        if (stale) { p.Kill(); p.Dispose(); return; }
        _ = MonitorAsync(gen, p);
    }

    private void OnLine(int gen, string raw)
    {
        string line;
        bool running = false;
        lock (_gate)
        {
            if (gen != _generation) return;
            line = SecretMasker.Apply(Ansi.Replace(raw, ""), _secret);

            if (_fixedUrl == null)
            {
                var url = TryParseQuickTunnelUrl(line);
                if (url != null && (_state != CloudflaredState.Running || _publicUrl != url))
                {
                    _publicUrl = url;
                    running = true;
                }
            }
            else if (_state != CloudflaredState.Running &&
                     line.Contains("Registered tunnel connection", StringComparison.OrdinalIgnoreCase))
            {
                _publicUrl = _fixedUrl;
                running = true;
            }

            if (ErrLine.IsMatch(line)) _lastOutputError = line.Trim();
        }

        OutputLine?.Invoke(line);
        if (running)
        {
            Transition(() => { _state = CloudflaredState.Running; _lastError = null; });
            lock (_gate) { if (gen == _generation) _ready?.TrySetResult(true); }
        }
    }

    private async Task MonitorAsync(int gen, ILaunchedProcess p)
    {
        int code;
        try { code = await p.Exited.ConfigureAwait(false); } catch { code = -1; }

        TimeSpan delay;
        CancellationToken token;
        string? failMessage = null;
        lock (_gate)
        {
            if (gen != _generation) return; // bilerek durduruldu
            if (_proc == p) _proc = null;
            var detail = _lastOutputError != null ? $" Son hata: {_lastOutputError}" : "";
            if (_restarts >= _opt.MaxRestarts)
            {
                failMessage = $"cloudflared beklenmedik şekilde kapandı (çıkış kodu {code}); " +
                              $"{_opt.MaxRestarts} yeniden deneme tükendi.{detail}";
                delay = default; token = default;
            }
            else
            {
                _restarts++;
                delay = TimeSpan.FromTicks(_opt.RestartBaseDelay.Ticks * (1L << (_restarts - 1)));
                token = _sessionCts!.Token;
                _lastError = SecretMasker.Apply(
                    $"cloudflared beklenmedik şekilde kapandı (çıkış kodu {code}); " +
                    $"yeniden deneme {_restarts}/{_opt.MaxRestarts}.{detail}", _secret);
            }
        }
        p.Dispose();

        if (failMessage != null) { Fail(gen, failMessage); return; }

        Transition(() => { if (gen == _generation) { _state = CloudflaredState.Starting; _publicUrl = null; } });
        try { await Task.Delay(delay, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        Launch(gen);
    }

    private void Fail(int gen, string message)
    {
        ILaunchedProcess? p;
        bool changed;
        CloudflaredState state;
        lock (_gate)
        {
            if (gen != _generation) return;
            _generation++;
            p = _proc; _proc = null;
            _sessionCts?.Cancel();
            _ready?.TrySetResult(false);
            changed = _state != CloudflaredState.Error;
            _state = state = CloudflaredState.Error;
            _lastError = SecretMasker.Apply(message, _secret);
            _publicUrl = null;
        }
        if (p != null) { p.Kill(); p.Dispose(); }
        if (changed) StateChanged?.Invoke(this, state);
    }

    /// <summary>Süreci (ve alt süreçlerini) sonlandırır; State=Stopped olur.</summary>
    public async Task StopAsync()
    {
        ILaunchedProcess? p = StopCore(out var changed);
        if (p != null)
        {
            p.Kill();
            try { await p.Exited.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            p.Dispose();
        }
        if (changed) StateChanged?.Invoke(this, CloudflaredState.Stopped);
    }

    private ILaunchedProcess? StopCore(out bool changed)
    {
        lock (_gate)
        {
            _generation++;
            var p = _proc; _proc = null;
            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
            _sessionCts = null;
            _ready?.TrySetResult(false);
            _ready = null;
            changed = _state != CloudflaredState.Stopped;
            _state = CloudflaredState.Stopped;
            _publicUrl = null;
            return p;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var p = StopCore(out _);
        if (p != null) { p.Kill(); p.Dispose(); }
    }

    /// <summary>Bir çıktı satırından hızlı tünel adresini ayıklar (ANSI ve log önekleri sorun değildir).</summary>
    public static string? TryParseQuickTunnelUrl(string line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        var m = QuickUrl.Match(Ansi.Replace(line, ""));
        return m.Success ? m.Value.ToLowerInvariant() : null;
    }

    private void Transition(Action mutate)
    {
        CloudflaredState before, after;
        lock (_gate)
        {
            before = _state;
            mutate();
            after = _state;
        }
        if (before != after) StateChanged?.Invoke(this, after);
    }
}
