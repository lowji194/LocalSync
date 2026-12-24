using System.Runtime.InteropServices;
using LocalSync.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LocalSync.UI;

public sealed class MainWindow : Form
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private const int WmNclButtonDown = 0x00A1;
    private const int HtCaption = 0x02;
    private const int WmNcHitTest = 0x0084;
    private const int ResizeBorder = 6;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern nint SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    private readonly WebView2 _webView;
    private readonly Panel _splash;
    private readonly CoreWebView2Environment _env;
    private readonly BridgeDispatcher _bridge;
    private readonly Action _onMinimizedToTray;
    private readonly string _initialPath;
    private readonly object _initLock = new();
    private Task? _initTask;
    private bool _initialized;

    public bool AllowRealClose { get; set; }
    public CoreWebView2? CoreView => _initialized ? _webView.CoreWebView2 : null;

    public MainWindow(CoreWebView2Environment env, BridgeDispatcher bridge, Action onMinimizedToTray, string initialPath = "index.html")
    {
        _env = env;
        _bridge = bridge;
        _onMinimizedToTray = onMinimizedToTray;
        _initialPath = initialPath;

        Text = "LocalSync";
        Icon = WebAssetHelper.LoadEmbeddedIcon("app.ico");
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1080, 720);
        MinimumSize = new Size(760, 500);
        Padding = new Padding(0);
        BackColor = Color.FromArgb(220, 232, 251);

        _splash = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(220, 232, 251),
        };
        var logoPic = new PictureBox
        {
            Size = new Size(60, 60),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.Transparent,
        };
        try { logoPic.Image = Icon?.ToBitmap(); } catch { }
        var splashLabel = new Label
        {
            Text = "Đang mở LocalSync...",
            AutoSize = true,
            Font = new Font("Segoe UI", 10f, FontStyle.Regular),
            ForeColor = Color.FromArgb(22, 34, 56),
        };
        void CenterSplash()
        {
            logoPic.Location = new Point((_splash.Width - logoPic.Width) / 2, (_splash.Height - 96) / 2);
            splashLabel.Location = new Point((_splash.Width - splashLabel.Width) / 2, logoPic.Bottom + 14);
        }
        _splash.Controls.Add(logoPic);
        _splash.Controls.Add(splashLabel);
        _splash.Resize += (_, _) => CenterSplash();

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(220, 232, 251),
            Visible = false,
        };
        Controls.Add(_webView);
        Controls.Add(_splash);
        CenterSplash();

        Load += async (_, _) => await EnsureInitializedAsync();
        FormClosing += OnMainClosing;
        Resize += (_, _) =>
        {
            // Keep rounded corners clean when restored, flat when maximized
            ApplyCornerStyle();
        };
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
        ApplyCornerStyle();
        // Keep maximized bounds strictly inside the monitor's WorkingArea (do not cover taskbar!)
        MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
    }

    private void ApplyCornerStyle()
    {
        try
        {
            var pref = WindowState == FormWindowState.Maximized ? 1 : DwmwcpRound;
            _ = DwmSetWindowAttribute(Handle, DwmwaWindowCornerPreference, ref pref, sizeof(int));
        }
        catch { }
    }

    public void StartNativeDrag()
    {
        if (WindowState == FormWindowState.Maximized) return;
        ReleaseCapture();
        SendMessage(Handle, WmNclButtonDown, HtCaption, 0);
    }

    public void HandleWindowAction(string action)
    {
        switch (action)
        {
            case "minimize":
                WindowState = FormWindowState.Minimized;
                break;
            case "maximize":
                MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
                WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
                break;
            case "close":
                Hide();
                _onMinimizedToTray();
                break;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmNcHitTest && WindowState == FormWindowState.Normal)
        {
            base.WndProc(ref m);
            var screenPt = new Point(m.LParam.ToInt32());
            var pt = PointToClient(screenPt);
            var left = pt.X < ResizeBorder;
            var right = pt.X >= ClientSize.Width - ResizeBorder;
            var top = pt.Y < ResizeBorder;
            var bottom = pt.Y >= ClientSize.Height - ResizeBorder;
            if (top && left) { m.Result = (nint)13; return; }
            if (top && right) { m.Result = (nint)14; return; }
            if (bottom && left) { m.Result = (nint)16; return; }
            if (bottom && right) { m.Result = (nint)17; return; }
            if (left) { m.Result = (nint)10; return; }
            if (right) { m.Result = (nint)11; return; }
            if (top) { m.Result = (nint)12; return; }
            if (bottom) { m.Result = (nint)15; return; }
            return;
        }
        base.WndProc(ref m);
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
        core.Settings.AreDefaultScriptDialogsEnabled = true;

        WebAssetHelper.AttachVirtualHost(core);
        core.WebMessageReceived += _bridge.HandleWebMessage;
        core.NewWindowRequested += (_, e) => { e.Handled = true; };
        core.NavigationCompleted += (_, _) =>
        {
            if (!_webView.Visible)
            {
                _webView.Visible = true;
                _splash.Visible = false;
            }
        };

        _initialized = true;
        core.Navigate($"https://{SyncConstants.VirtualHost}/{_initialPath}");
    }

    private void OnMainClosing(object? sender, FormClosingEventArgs e)
    {
        if (AllowRealClose || e.CloseReason == CloseReason.WindowsShutDown)
        {
            return;
        }
        e.Cancel = true;
        Hide();
        _onMinimizedToTray();
    }

    public void BringToFrontClean()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }
        Activate();
        BringToFront();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _webView.Dispose();
            Icon?.Dispose();
        }
        base.Dispose(disposing);
    }
}
