using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Tme.App;

public sealed class MainForm : Form
{
    private readonly WebView2 _web = new();
    private readonly string _url;
    private readonly bool _destek;

    private const string WebView2Url = "https://developer.microsoft.com/microsoft-edge/webview2/";

    public MainForm(string url, bool destek = false)
    {
        _url = url;
        _destek = destek;
        Text = destek ? "TME Destek" : "TME Kontrol";
        Width = destek ? 720 : 1180;
        Height = destek ? 640 : 760;
        MinimumSize = destek ? new Size(520, 520) : new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(0x1A, 0x18, 0x15);
        try { Icon = SystemIcons.Application; } catch { }

        _web.Dock = DockStyle.Fill;
        Controls.Add(_web);
        Load += OnLoad;
    }

    /// <summary>
    /// WebView2 çalışma zamanı var mı? Yoksa Türkçe yönlendirme gösterir ve false döner.
    /// Uygulama çalışma zamanını kendisi indirmez/kurmaz.
    /// </summary>
    public static bool EnsureWebView2Runtime(bool destek)
    {
        try
        {
            if (!string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString())) return true;
        }
        catch (WebView2RuntimeNotFoundException) { }
        catch (Exception) { return true; } // belirsiz hata: açmayı dene, OnLoad ayrıca bildirir
        MessageBox.Show(
            "Bu uygulama için Microsoft Edge WebView2 Runtime gerekli, ancak bilgisayarınızda bulunamadı.\n\n" +
            "Windows 11'de normalde kuruludur. Kurmak için Microsoft'un resmi sayfasından \"Evergreen Bootstrapper\"ı " +
            "indirip çalıştırın, sonra uygulamayı yeniden açın:\n\n" + WebView2Url,
            destek ? "TME Destek" : "TME Kontrol", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }

    private async void OnLoad(object? sender, EventArgs e)
    {
        try
        {
            // Destek ayrı veri klasörü kullanır (kontrol uygulamasıyla aynı makinede de çalışabilsin).
            string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                _destek ? "TME-Destek" : "TME-Kontrol", "WebView2");
            Directory.CreateDirectory(dataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await _web.EnsureCoreWebView2Async(env);
            _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _web.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _web.CoreWebView2.Settings.AreDevToolsEnabled = !_destek;
            _web.CoreWebView2.Navigate(_url);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "WebView2 çalışma zamanı başlatılamadı. Microsoft Edge WebView2 Runtime kurulu olduğundan emin olun.\n\n" + ex.Message,
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
