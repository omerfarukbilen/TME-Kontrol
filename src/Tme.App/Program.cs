using Tme.Core.Sessions;

namespace Tme.App;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();

        var config = AppConfig.Load();
        var host = new HostService(config.ToHostSettings());
        var controllers = new ControllerManager { DisplayName = config.DisplayName, RelayAddress = config.RelayAddress };

        string wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var bridge = new LocalBridge(wwwroot, config, host, controllers);

        host.Start();
        bridge.Start();

        using var form = new MainForm(bridge.Url);
        Application.Run(form);

        // İleti döngüsü bittikten sonra eşzamanlı kapat: FormClosed içindeki async devamlar döngü bitince
        // çalışmayabilir. host.DisposeAsync cloudflared'ı ve WS dinleyiciyi de kapatır (Job Object ayrıca güvence).
        Task.Run(async () =>
        {
            try { await bridge.DisposeAsync(); } catch { }
            try { await controllers.DisposeAsync(); } catch { }
            try { await host.DisposeAsync(); } catch { }
        }).Wait(TimeSpan.FromSeconds(5));
    }
}
