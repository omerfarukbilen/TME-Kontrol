using System.Collections.Concurrent;
using System.Security.Cryptography;
using Tme.Core.Cloudflare;

namespace Tme.Core.Tests.Cloudflare;

internal sealed class FakeProcess : ILaunchedProcess
{
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<string> _onLine;
    public ProcessLaunchSpec Spec { get; }
    public bool Killed { get; private set; }

    public FakeProcess(ProcessLaunchSpec spec, Action<string> onLine) { Spec = spec; _onLine = onLine; }

    public Task<int> Exited => _exit.Task;
    public void Emit(string line) => _onLine(line);
    public void Exit(int code) => _exit.TrySetResult(code);
    public void Kill() { Killed = true; _exit.TrySetResult(-1); }
    public void Dispose() { }
}

internal sealed class FakeLauncher : IProcessLauncher
{
    public ConcurrentQueue<FakeProcess> Started { get; } = new();
    /// <summary>Her yeni süreç başlatıldığında (Start dönmeden) çağrılır.</summary>
    public Action<FakeProcess>? OnStart { get; set; }

    public ILaunchedProcess Start(ProcessLaunchSpec spec, Action<string> onOutputLine)
    {
        var p = new FakeProcess(spec, onOutputLine);
        Started.Enqueue(p);
        if (OnStart != null) Task.Run(() => OnStart(p));
        return p;
    }
}

public class CloudflaredTests
{
    private const string FakeExe = @"C:\fake\cloudflared.exe";

    private static CloudflaredLocator FoundLocator() =>
        new(() => new[] { FakeExe }, p => p == FakeExe);

    private static CloudflaredOptions FastOptions(int maxRestarts = 3) => new()
    {
        MaxRestarts = maxRestarts,
        RestartBaseDelay = TimeSpan.FromMilliseconds(10),
        StartTimeout = TimeSpan.FromSeconds(10),
    };

    private const string QuickBanner = """
        2026-10-17T10:00:00Z INF Thank you for trying Cloudflare Tunnel.
        2026-10-17T10:00:00Z INF Requesting new quick Tunnel on trycloudflare.com...
        2026-10-17T10:00:01Z INF +--------------------------------------------------------------------------------------------+
        2026-10-17T10:00:01Z INF |  Your quick Tunnel has been created! Visit it at (it may take some time to be reachable):  |
        2026-10-17T10:00:01Z INF |  https://plain-river-quiet-hill.trycloudflare.com                                          |
        2026-10-17T10:00:01Z INF +--------------------------------------------------------------------------------------------+
        """;

    // ---- Adres ayrıştırma ----

    [Theory]
    [InlineData("2026-10-17T10:00:01Z INF |  https://plain-river-quiet-hill.trycloudflare.com   |", "https://plain-river-quiet-hill.trycloudflare.com")]
    [InlineData("\u001b[90m2026-10-17T10:00:01Z\u001b[0m \u001b[32mINF\u001b[0m |  https://abc-def-123.trycloudflare.com  |", "https://abc-def-123.trycloudflare.com")]
    [InlineData("INF url=https://Mixed-Case.TryCloudflare.com/ path", "https://mixed-case.trycloudflare.com")]
    public void Parses_Quick_Tunnel_Url_From_Log_Line(string line, string expected)
    {
        Assert.Equal(expected, CloudflaredManager.TryParseQuickTunnelUrl(line));
    }

    [Theory]
    [InlineData("2026-10-17T10:00:00Z INF Requesting new quick Tunnel on trycloudflare.com...")]
    [InlineData("ERR failed to request quick Tunnel: Post \"https://api.trycloudflare.com/tunnel\": dial tcp: i/o timeout")]
    [InlineData("INF Visit https://example.com for docs")]
    [InlineData("")]
    public void Ignores_Lines_Without_Quick_Tunnel_Url(string line)
    {
        Assert.Null(CloudflaredManager.TryParseQuickTunnelUrl(line));
    }

    [Fact]
    public async Task Start_Parses_Url_From_Multiline_Output_And_Becomes_Running()
    {
        var launcher = new FakeLauncher
        {
            OnStart = p => { foreach (var l in QuickBanner.Split('\n')) p.Emit(l.TrimEnd('\r')); }
        };
        using var m = new CloudflaredManager(FoundLocator(), launcher, FastOptions());
        var states = new ConcurrentQueue<CloudflaredState>();
        m.StateChanged += (_, s) => states.Enqueue(s);

        var url = await m.StartAsync(5050);

        Assert.Equal("https://plain-river-quiet-hill.trycloudflare.com", url);
        Assert.Equal(CloudflaredState.Running, m.State);
        Assert.Equal(url, m.PublicUrl);
        Assert.Contains(CloudflaredState.Starting, states);
        Assert.Contains(CloudflaredState.Running, states);

        Assert.True(launcher.Started.TryPeek(out var proc));
        Assert.Equal(FakeExe, proc!.Spec.FileName);
        Assert.Equal(new[] { "tunnel", "--url", "http://127.0.0.1:5050", "--no-autoupdate" }, proc.Spec.Arguments);
    }

    // ---- missing ----

    [Fact]
    public async Task Missing_Executable_Sets_Missing_State_With_Hint_And_Never_Launches()
    {
        var launcher = new FakeLauncher();
        var locator = new CloudflaredLocator(() => new[] { @"C:\yok\cloudflared.exe", "" }, _ => false);
        using var m = new CloudflaredManager(locator, launcher, FastOptions());

        var url = await m.StartAsync(5050);

        Assert.Null(url);
        Assert.Equal(CloudflaredState.Missing, m.State);
        Assert.NotNull(m.Location);
        Assert.Equal("missing", m.Location!.Status);
        Assert.Equal("https://github.com/cloudflare/cloudflared/releases/latest", m.Location.InstallUrl);
        Assert.False(string.IsNullOrWhiteSpace(m.Location.InstallHint));
        Assert.Equal(m.Location.InstallHint, m.LastError);
        Assert.Empty(launcher.Started);
    }

    [Fact]
    public void Locator_Finds_First_Existing_Candidate_In_Order()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tme-cf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "cloudflared.exe");
            File.WriteAllBytes(exe, Array.Empty<byte>());
            var loc = new CloudflaredLocator(() => new[] { Path.Combine(dir, "yok", "cloudflared.exe"), exe }).Locate();
            Assert.True(loc.Found);
            Assert.Equal("found", loc.Status);
            Assert.Equal(exe, loc.Path);
            Assert.Null(loc.InstallHint);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Default_Candidates_Include_AppDir_And_LocalAppData()
    {
        var c = CloudflaredLocator.DefaultCandidates().ToList();
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "cloudflared.exe"), c[0]);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Contains(Path.Combine(local, "TME-Kontrol", "cloudflared.exe"), c);
    }

    // ---- yeniden deneme ----

    [Fact]
    public async Task Unexpected_Death_Retries_At_Most_Three_Times_Then_Error()
    {
        var launcher = new FakeLauncher { OnStart = p => p.Exit(1) };
        using var m = new CloudflaredManager(FoundLocator(), launcher, FastOptions());

        var url = await m.StartAsync(5050);

        Assert.Null(url);
        Assert.Equal(CloudflaredState.Error, m.State);
        Assert.Equal(4, launcher.Started.Count); // ilk + 3 yeniden deneme
        Assert.Contains("3", m.LastError);
        await Task.Delay(100);
        Assert.Equal(4, launcher.Started.Count); // daha fazla denemez
    }

    [Fact]
    public async Task Running_Tunnel_That_Dies_Is_Restarted_With_New_Url()
    {
        int n = 0;
        var launcher = new FakeLauncher
        {
            OnStart = p => p.Emit($"INF |  https://tunnel-{Interlocked.Increment(ref n)}.trycloudflare.com  |")
        };
        using var m = new CloudflaredManager(FoundLocator(), launcher, FastOptions());
        var running = 0;
        m.StateChanged += (_, s) => { if (s == CloudflaredState.Running) Interlocked.Increment(ref running); };

        Assert.Equal("https://tunnel-1.trycloudflare.com", await m.StartAsync(5050));
        Assert.True(launcher.Started.TryPeek(out var first));
        first!.Exit(1);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (m.PublicUrl != "https://tunnel-2.trycloudflare.com" && DateTime.UtcNow < deadline) await Task.Delay(10);

        Assert.Equal(CloudflaredState.Running, m.State);
        Assert.Equal("https://tunnel-2.trycloudflare.com", m.PublicUrl);
        Assert.Equal(2, launcher.Started.Count);
        Assert.Equal(2, Volatile.Read(ref running));
    }

    // ---- Stop ----

    [Fact]
    public async Task Stop_Kills_Process_And_Sets_Stopped_Without_Restart()
    {
        var launcher = new FakeLauncher { OnStart = p => p.Emit("INF https://a-b.trycloudflare.com") };
        using var m = new CloudflaredManager(FoundLocator(), launcher, FastOptions());
        await m.StartAsync(5050);
        Assert.True(launcher.Started.TryPeek(out var proc));

        await m.StopAsync();

        Assert.Equal(CloudflaredState.Stopped, m.State);
        Assert.Null(m.PublicUrl);
        Assert.True(proc!.Killed);
        await Task.Delay(100);
        Assert.Single(launcher.Started); // öldürme beklenmedik ölüm sayılmaz
    }

    [Fact]
    public async Task Dispose_Kills_Running_Process()
    {
        var launcher = new FakeLauncher { OnStart = p => p.Emit("INF https://a-b.trycloudflare.com") };
        var m = new CloudflaredManager(FoundLocator(), launcher, FastOptions());
        await m.StartAsync(5050);
        Assert.True(launcher.Started.TryPeek(out var proc));

        m.Dispose();

        Assert.True(proc!.Killed);
        Assert.Equal(CloudflaredState.Stopped, m.State);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => m.StartAsync(5050));
    }

    [Fact]
    public async Task Start_Timeout_Sets_Error_And_Kills_Process()
    {
        var launcher = new FakeLauncher(); // hiç adres yazmaz
        var opt = new CloudflaredOptions { StartTimeout = TimeSpan.FromMilliseconds(100), RestartBaseDelay = TimeSpan.FromMilliseconds(10) };
        using var m = new CloudflaredManager(FoundLocator(), launcher, opt);

        Assert.Null(await m.StartAsync(5050));
        Assert.Equal(CloudflaredState.Error, m.State);
        Assert.True(launcher.Started.TryPeek(out var proc));
        Assert.True(proc!.Killed);
    }

    // ---- kalıcı tünel + token maskeleme ----

    private const string Token = "eyJhIjoiMTIzNDU2Nzg5MCIsInQiOiJzZWNyZXQtdHVubmVsIiwicyI6Inh5eiJ9";

    [Fact]
    public async Task Named_Tunnel_Passes_Token_Via_Environment_Not_Arguments()
    {
        var launcher = new FakeLauncher
        {
            OnStart = p => p.Emit("2026-10-17T10:00:02Z INF Registered tunnel connection connIndex=0 location=ist01 protocol=quic")
        };
        using var m = new CloudflaredManager(FoundLocator(), launcher, FastOptions());

        var url = await m.StartWithTokenAsync(Token, "https://uzak.ornek.com/");

        Assert.Equal("https://uzak.ornek.com", url);
        Assert.Equal(CloudflaredState.Running, m.State);
        Assert.True(launcher.Started.TryPeek(out var proc));
        Assert.Equal(new[] { "tunnel", "--no-autoupdate", "run" }, proc!.Spec.Arguments);
        Assert.DoesNotContain(proc.Spec.Arguments, a => a.Contains(Token));
        Assert.Equal(Token, proc.Spec.Environment!["TUNNEL_TOKEN"]);
    }

    [Fact]
    public async Task Token_Is_Masked_In_Output_And_LastError()
    {
        var lines = new ConcurrentQueue<string>();
        var launcher = new FakeLauncher
        {
            OnStart = p =>
            {
                p.Emit($"ERR Provided Tunnel token is not valid: {Token}");
                p.Exit(1);
            }
        };
        using var m = new CloudflaredManager(FoundLocator(), launcher, FastOptions(maxRestarts: 0));
        m.OutputLine += l => lines.Enqueue(l);

        Assert.Null(await m.StartWithTokenAsync(Token, "https://uzak.ornek.com"));

        Assert.Equal(CloudflaredState.Error, m.State);
        Assert.DoesNotContain(Token, m.LastError);
        Assert.Contains("***", m.LastError);
        Assert.NotEmpty(lines);
        Assert.All(lines, l => Assert.DoesNotContain(Token, l));
    }

    [Fact]
    public async Task Token_Is_Masked_When_Launcher_Throws()
    {
        var launcher = new ThrowingLauncher($"bad command: cloudflared tunnel run --token {Token}");
        using var m = new CloudflaredManager(FoundLocator(), launcher, FastOptions());

        Assert.Null(await m.StartWithTokenAsync(Token, "https://uzak.ornek.com"));
        Assert.Equal(CloudflaredState.Error, m.State);
        Assert.DoesNotContain(Token, m.LastError);
    }

    [Theory]
    [InlineData("cloudflared tunnel run --token abc.DEF-123", "cloudflared tunnel run --token ***")]
    [InlineData("args: --token=\"abc123\" --loglevel info", "args: --token=*** --loglevel info")]
    [InlineData("env TUNNEL_TOKEN=abc123 set", "env TUNNEL_TOKEN=*** set")]
    public void Masker_Hides_Token_Patterns_Even_Without_Known_Secret(string input, string expected)
    {
        Assert.Equal(expected, SecretMasker.Apply(input, null));
    }

    [Fact]
    public async Task Named_Tunnel_Validates_Inputs()
    {
        using var m = new CloudflaredManager(FoundLocator(), new FakeLauncher(), FastOptions());
        await Assert.ThrowsAsync<ArgumentException>(() => m.StartWithTokenAsync("", "https://a.com"));
        await Assert.ThrowsAsync<ArgumentException>(() => m.StartWithTokenAsync("a b", "https://a.com"));
        await Assert.ThrowsAsync<ArgumentException>(() => m.StartWithTokenAsync(Token, "http://a.com"));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = m.StartAsync(0); });
    }

    // ---- DPAPI ----

    [Fact]
    public void SecretProtector_RoundTrips_And_Hides_Plaintext()
    {
        var plain = Token + " ğüşİöç";
        var enc = SecretProtector.Protect(plain);

        Assert.DoesNotContain(Token, enc);
        Assert.Equal(plain, SecretProtector.Unprotect(enc));
    }

    [Fact]
    public void SecretProtector_Rejects_Tampered_Data()
    {
        var bytes = Convert.FromBase64String(SecretProtector.Protect("gizli"));
        bytes[^1] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => SecretProtector.Unprotect(Convert.ToBase64String(bytes)));
    }

    private sealed class ThrowingLauncher(string message) : IProcessLauncher
    {
        public ILaunchedProcess Start(ProcessLaunchSpec spec, Action<string> onOutputLine) =>
            throw new InvalidOperationException(message);
    }
}
