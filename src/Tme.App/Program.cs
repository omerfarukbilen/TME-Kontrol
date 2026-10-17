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
        form.FormClosed += async (_, _) =>
        {
            await bridge.DisposeAsync();
            await controllers.DisposeAsync();
            await host.DisposeAsync();
        };
        Application.Run(form);
    }
}
