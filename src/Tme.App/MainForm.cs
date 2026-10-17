using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Tme.App;

public sealed class MainForm : Form
{
    private readonly WebView2 _web = new();
    private readonly string _url;

    public MainForm(string url)
    {
        _url = url;
        Text = "TME Kontrol";
        Width = 1180;
        Height = 760;
        MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(0x1A, 0x18, 0x15);
        try { Icon = SystemIcons.Application; } catch { }

        _web.Dock = DockStyle.Fill;
        Controls.Add(_web);
        Load += OnLoad;
    }

    private async void OnLoad(object? sender, EventArgs e)
    {
        try
        {
            string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TME-Kontrol", "WebView2");
            Directory.CreateDirectory(dataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await _web.EnsureCoreWebView2Async(env);
            _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _web.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _web.CoreWebView2.Settings.AreDevToolsEnabled = true;
            _web.CoreWebView2.Navigate(_url);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "WebView2 çalışma zamanı başlatılamadı. Microsoft Edge WebView2 Runtime kurulu olduğundan emin olun.\n\n" + ex.Message,
                "TME Kontrol", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
