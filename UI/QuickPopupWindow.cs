using System.Runtime.InteropServices;
using LocalSync.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LocalSync.UI;

public sealed class QuickPopupWindow : Form
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly WebView2 _webView;
    private readonly CoreWebView2Environment _env;
    private readonly BridgeDispatcher _bridge;
    private readonly object _initLock = new();
    private Task? _initTask;
    private bool _initialized;
    private DateTime _lastHiddenAt = DateTime.MinValue;

    public CoreWebView2? CoreView => _initialized ? _webView.CoreWebView2 : null;
    public bool JustHidden => (DateTime.UtcNow - _lastHiddenAt).TotalMilliseconds < 250;

    public QuickPopupWindow(CoreWebView2Environment env, BridgeDispatcher bridge)
    {
        _env = env;
        _bridge = bridge;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(360, 260);
        BackColor = Color.FromArgb(245, 248, 253);
        KeyPreview = true;

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(255, 255, 255),
        };
        Controls.Add(_webView);

        Deactivate += (_, _) => HidePopup();
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) HidePopup(); };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            var pref = DwmwcpRound;
            _ = DwmSetWindowAttribute(Handle, DwmwaWindowCornerPreference, ref pref, sizeof(int));
        }
        catch { }
    }

    public Task EnsureInitializedAsync()
    {
        lock (_initLock)
        {
            if (_initTask is null)
            {
                if (!IsHandleCreated) CreateHandle();
                _initTask = InitializeWebViewOnceAsync();
            }
            return _initTask;
        }
    }

    private async Task InitializeWebViewOnceAsync()
    {
        await _webView.EnsureCoreWebView2Async(_env);

        var core = _webView.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;

        WebAssetHelper.AttachVirtualHost(core);
        core.WebMessageReceived += _bridge.HandleWebMessage;
        core.NewWindowRequested += (_, e) => { e.Handled = true; };

        _initialized = true;
        core.Navigate($"https://{SyncConstants.VirtualHost}/popup.html");
    }

    public async void ToggleNearTray()
    {
        if (Visible)
        {
            HidePopup();
            return;
        }
        if (JustHidden) return;

        await EnsureInitializedAsync();
        PositionNearCursor();
        Show();
        Activate();
        BridgeDispatcher.PushEvent(CoreView, "stateChanged", null);
    }

    public void HidePopup()
    {
        if (!Visible) return;
        _lastHiddenAt = DateTime.UtcNow;
        Hide();
    }

    public void ResizeToContent(int desiredHeight)
    {
        var clamped = Math.Clamp(desiredHeight, 175, 450);
        if (Math.Abs(Height - clamped) <= 2) return;
        var bottom = Bottom;
        Height = clamped;
        Top = Math.Max(Screen.FromHandle(Handle).WorkingArea.Top + 12, bottom - Height);
    }

    private void PositionNearCursor()
    {
        var cursor = Cursor.Position;
        var screen = Screen.FromPoint(cursor);
        var wa = screen.WorkingArea;
        const int margin = 12;

        var x = Math.Clamp(cursor.X - Width / 2, wa.Left + margin, wa.Right - Width - margin);
        var y = wa.Bottom - Height - margin;

        if (cursor.Y < wa.Top + 120)
        {
            y = wa.Top + margin;
        }
        Location = new Point(x, y);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _webView.Dispose();
        }
        base.Dispose(disposing);
    }
}
