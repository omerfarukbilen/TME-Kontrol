namespace Tme.App;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        // Faz 2'de MainForm (WebView2 + LocalBridge) ile değiştirilecek.
        Application.Run(new Form { Text = "TME Kontrol" });
    }
}
