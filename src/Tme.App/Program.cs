using Tme.Core.Sessions;

namespace Tme.App;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        // TME Destek: "--destek" ya da TME-Destek.exe adıyla çalışan sade, sunucusuz kabuk (kontrol EDİLEN taraf).
        bool destek = AppMode.IsDestek(args);
        // Seri iz kaydı (varsayılan kapalı): TME_SERIAL_TRACE=<dosya>; Destek'te ayrıca %LOCALAPPDATA%\TME-Kontrol\serial-trace.on.
        Tme.Core.Devices.SerialTrace.StartFromEnvironment(allowOnFile: destek);
        if (!MainForm.EnsureWebView2Runtime(destek)) return;

        // Destek kullanıcının kalıcı ayarlarını okumaz/yazmaz: dinleyici, relay, keşif kapalı; onay zorunlu;
        // kalıcı parola yok; riskli izinler (köprü/USB/seri/tünel) varsayılan kapalı, onay penceresinde açılabilir.
        var config = destek
            ? new AppConfig
            {
                HostEnabled = false, UseRelay = false, AllowLanDiscovery = false, RequireConsent = true, PermanentPassword = null,
                PermView = true, PermInput = true, PermTunnel = false, PermSerial = false, PermEther = false, PermUsb = false,
            }
            : AppConfig.Load();
        var host = new HostService(config.ToHostSettings());
        var controllers = new ControllerManager { DisplayName = config.DisplayName, RelayAddress = config.RelayAddress };
        var invite = destek ? null : new InviteService(controllers);
        var destekClient = destek ? new DestekClient(host) : null;

        string wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var bridge = new LocalBridge(wwwroot, config, host, controllers, invite, destekClient);

        host.Start();
        bridge.Start();

        using var form = new MainForm(bridge.Url, destek);
        Application.Run(form);

        // İleti döngüsü bittikten sonra eşzamanlı kapat: FormClosed içindeki async devamlar döngü bitince
        // çalışmayabilir. host.DisposeAsync cloudflared'ı ve WS dinleyiciyi de kapatır (Job Object ayrıca güvence).
        Task.Run(async () =>
        {
            try { if (destekClient is not null) await destekClient.DisposeAsync(); } catch { }
            try { if (invite is not null) await invite.DisposeAsync(); } catch { }
            try { await bridge.DisposeAsync(); } catch { }
            try { await controllers.DisposeAsync(); } catch { }
            try { await host.DisposeAsync(); } catch { }
        }).Wait(TimeSpan.FromSeconds(5));
        Tme.Core.Devices.SerialTrace.Stop();
    }
}

internal static class AppMode
{
    public static bool IsDestek(string[] args)
        => args.Any(a => string.Equals(a, "--destek", StringComparison.OrdinalIgnoreCase))
        || string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "TME-Destek", StringComparison.OrdinalIgnoreCase);
}
