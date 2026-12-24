using System.Diagnostics;
using LocalSync.Core;
using Microsoft.Web.WebView2.Core;

namespace LocalSync.UI;

public sealed class TrayAppContext : ApplicationContext
{
    private readonly SyncEngine _engine;
    private readonly SyncCoordinator _coordinator;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _itemOpen;
    private readonly ToolStripMenuItem _itemSyncAll;
    private readonly ToolStripMenuItem _itemPause;
    private readonly ToolStripMenuItem _itemFolders;
    private readonly ToolStripMenuItem _itemAutoStart;
    private readonly ToolStripMenuItem _itemExit;

    private readonly Icon _iconIdle;
    private readonly Icon _iconSyncing;
    private readonly Icon _iconPaused;
    private readonly Icon _iconError;

    private readonly Control _uiInvoker;
    private readonly EventWaitHandle? _showMainSignal;
    private readonly CancellationTokenSource _signalCts = new();

    private CoreWebView2Environment? _webEnv;
    private BridgeDispatcher? _bridge;
    private MainWindow? _mainWindow;
    private QuickPopupWindow? _popupWindow;

    private bool _shownMinimizeHint;
    private bool _exiting;
    private readonly bool _qaMode;
    private readonly string _qaLogPath;

    public TrayAppContext(SyncEngine engine, bool startHidden, bool openSettingsOnStart, bool qaMode, EventWaitHandle? showMainSignal)
    {
        _engine = engine;
        _qaMode = qaMode;
        _qaLogPath = Path.Combine(engine.DataDir, "qa-events.log");
        _showMainSignal = showMainSignal;

        _uiInvoker = new Control();
        _ = _uiInvoker.Handle;

        _iconIdle = WebAssetHelper.LoadEmbeddedIcon("app.ico");
        _iconSyncing = WebAssetHelper.LoadEmbeddedIcon("tray-syncing.ico");
        _iconPaused = WebAssetHelper.LoadEmbeddedIcon("tray-paused.ico");
        _iconError = WebAssetHelper.LoadEmbeddedIcon("tray-error.ico");

        _coordinator = new SyncCoordinator(engine);
        _coordinator.StateChanged += () => RunOnUi(OnStateChanged);
        _coordinator.NotificationRequested += (title, body, isErr) => RunOnUi(() => ShowNotification(title, body, isErr));

        // Context menu
        _menu = new ContextMenuStrip
        {
            ShowImageMargin = true,
            Font = new Font("Segoe UI", 9.5f),
        };
        _itemOpen = new ToolStripMenuItem("Mở LocalSync") { Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        _itemOpen.Click += (_, _) => ShowMainWindow();

        _itemSyncAll = new ToolStripMenuItem("Đồng bộ tất cả ngay");
        _itemSyncAll.Click += async (_, _) =>
        {
            var (started, err) = await _coordinator.RunAllJobsAsync(isAutoTriggered: false);
            if (!started && !string.IsNullOrEmpty(err))
            {
                ShowNotification("LocalSync", err, true);
            }
        };

        _itemPause = new ToolStripMenuItem("Tạm dừng tự động");
        _itemPause.Click += (_, _) =>
        {
            _coordinator.SetPaused(!_coordinator.IsPaused);
            ShowNotification("LocalSync", _coordinator.IsPaused ? "Đã tạm dừng đồng bộ tự động." : "Đã tiếp tục đồng bộ tự động.", false);
        };

        _itemFolders = new ToolStripMenuItem("Mở thư mục đã liên kết");

        _itemAutoStart = new ToolStripMenuItem("Tự khởi động cùng Windows") { CheckOnClick = true };
        _itemAutoStart.CheckedChanged += (_, _) =>
        {
            try
            {
                _engine.SetAutoStart(_itemAutoStart.Checked);
                _coordinator.RaiseStateChanged();
            }
            catch
            {
                _itemAutoStart.Checked = _engine.IsAutoStartEnabled();
                ShowNotification("LocalSync", "Không thể thay đổi tùy chọn khởi động cùng Windows.", true);
            }
        };

        _itemExit = new ToolStripMenuItem("Thoát hẳn");
        _itemExit.Click += (_, _) => ExitCompletely();

        _menu.Items.Add(_itemOpen);
        _menu.Items.Add(_itemSyncAll);
        _menu.Items.Add(_itemPause);
        _menu.Items.Add(_itemFolders);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_itemAutoStart);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_itemExit);
        _menu.Opening += (_, _) => RefreshContextMenu();

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconIdle,
            Text = "LocalSync: Đã sẵn sàng",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                TogglePopupWindow();
            }
        };
        _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();

        UpdateTrayVisuals();
        StartSingleInstanceListener();

        _ = InitializeAsync(startHidden, openSettingsOnStart);
    }

    private async Task InitializeAsync(bool startHidden, bool openSettingsOnStart)
    {
        try
        {
            _bridge = new BridgeDispatcher(
                _coordinator,
                showMainWindow: ShowMainWindow,
                showSettingsWindow: ShowSettingsWindow,
                hidePopupWindow: () => _popupWindow?.HidePopup(),
                resizePopup: h => RunOnUi(() => _popupWindow?.ResizeToContent(h)),
                windowAction: act => RunOnUi(() => _mainWindow?.HandleWindowAction(act)),
                startWindowDrag: () => RunOnUi(() => _mainWindow?.StartNativeDrag()),
                exitApp: ExitCompletely,
                pickLocalFolder: PickLocalFolderNative,
                notify: ShowNotification,
                qaLog: _qaMode ? msg =>
                {
                    try { File.AppendAllText(_qaLogPath, $"{DateTime.Now:HH:mm:ss} {msg}\n"); } catch { }
                } : null);

            var webOpts = new CoreWebView2EnvironmentOptions(
                additionalBrowserArguments: "--no-first-run --disable-background-networking --disable-component-update --disable-default-apps --disable-sync --disable-features=msSmartScreenProtection");

            // Show window shell immediately while WebView2 runtime initializes asynchronously
            _webEnv = await CoreWebView2Environment.CreateAsync(null, _engine.WebViewDataDir, webOpts);
            _mainWindow = new MainWindow(
                _webEnv,
                _bridge,
                OnMainMinimizedToTray,
                openSettingsOnStart ? "index.html?tab=settings" : "index.html");
            _popupWindow = new QuickPopupWindow(_webEnv, _bridge);

            if (!startHidden)
            {
                _mainWindow.Show();
                await _mainWindow.EnsureInitializedAsync();
            }
        }
        catch (Exception ex)
        {
            if (_qaMode)
            {
                try { File.AppendAllText(_qaLogPath, $"INIT_ERROR {ex.GetType().Name}: {ex.Message}\n"); } catch { }
            }
            MessageBox.Show(
                "Không thể khởi tạo giao diện ứng dụng trên máy tính này. Hãy kiểm tra Microsoft Edge WebView2 Runtime.",
                "LocalSync",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            ExitCompletely();
        }
    }

    private void StartSingleInstanceListener()
    {
        if (_showMainSignal is null) return;
        _ = Task.Run(() =>
        {
            var handles = new WaitHandle[] { _showMainSignal, _signalCts.Token.WaitHandle };
            while (!_signalCts.IsCancellationRequested)
            {
                try
                {
                    var idx = WaitHandle.WaitAny(handles);
                    if (idx == 0)
                    {
                        RunOnUi(ShowMainWindow);
                    }
                    else
                    {
                        break;
                    }
                }
                catch
                {
                    break;
                }
            }
        });
    }

    private void RunOnUi(Action action)
    {
        if (_exiting) return;
        if (_uiInvoker.IsDisposed || !_uiInvoker.IsHandleCreated) return;
        if (_uiInvoker.InvokeRequired)
        {
            try { _uiInvoker.BeginInvoke(action); } catch { }
        }
        else
        {
            action();
        }
    }

    private async void ShowMainWindow()
    {
        if (_exiting || _webEnv is null || _bridge is null) return;
        if (_mainWindow is null || _mainWindow.IsDisposed)
        {
            _mainWindow = new MainWindow(_webEnv, _bridge, OnMainMinimizedToTray);
        }
        _popupWindow?.HidePopup();
        _mainWindow.BringToFrontClean();
        await _mainWindow.EnsureInitializedAsync();
        BridgeDispatcher.PushEvent(_mainWindow.CoreView, "stateChanged", null);
    }

    private async void ShowSettingsWindow()
    {
        if (_exiting || _webEnv is null || _bridge is null) return;
        if (_mainWindow is null || _mainWindow.IsDisposed)
        {
            _mainWindow = new MainWindow(_webEnv, _bridge, OnMainMinimizedToTray);
        }
        _popupWindow?.HidePopup();
        _mainWindow.BringToFrontClean();
        await _mainWindow.EnsureInitializedAsync();
        BridgeDispatcher.PushEvent(_mainWindow.CoreView, "openSettings", null);
    }

    private void TogglePopupWindow()
    {
        _popupWindow?.ToggleNearTray();
    }

    private void OnMainMinimizedToTray()
    {
        if (_shownMinimizeHint) return;
        _shownMinimizeHint = true;
        ShowNotification("LocalSync đang chạy ở khay hệ thống", "Bấm biểu tượng LocalSync ở góc phải thanh tác vụ để mở nhanh hoặc chọn Thoát hẳn.", false);
    }

    private void OnStateChanged()
    {
        UpdateTrayVisuals();
        BridgeDispatcher.PushEvent(_mainWindow?.CoreView, "stateChanged", null);
        BridgeDispatcher.PushEvent(_popupWindow?.CoreView, "stateChanged", null);
    }

    private void UpdateTrayVisuals()
    {
        var state = _coordinator.GetTrayState();
        _notifyIcon.Icon = state switch
        {
            "syncing" => _iconSyncing,
            "paused" => _iconPaused,
            "error" => _iconError,
            _ => _iconIdle,
        };
        var tip = state switch
        {
            "syncing" => "LocalSync: Đang đồng bộ...",
            "paused" => "LocalSync: Đã tạm dừng tự động",
            "error" => "LocalSync: Có thư mục cần chú ý",
            _ => "LocalSync: Đã sẵn sàng",
        };
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private void RefreshContextMenu()
    {
        var running = _coordinator.IsRunning;
        var paused = _coordinator.IsPaused;
        var cfg = _engine.LoadConfig();

        _itemSyncAll.Enabled = !running && cfg.Jobs.Any(j => j.Enabled);
        _itemSyncAll.Text = running ? "Đang đồng bộ..." : "Đồng bộ tất cả ngay";
        _itemPause.Text = paused ? "Tiếp tục tự động" : "Tạm dừng tự động";

        var oldAuto = _engine.IsAutoStartEnabled();
        if (_itemAutoStart.Checked != oldAuto)
        {
            _itemAutoStart.Checked = oldAuto;
        }

        _itemFolders.DropDownItems.Clear();
        if (cfg.Jobs.Count == 0)
        {
            var empty = new ToolStripMenuItem("Chưa có cặp thư mục nào") { Enabled = false };
            _itemFolders.DropDownItems.Add(empty);
        }
        else
        {
            foreach (var job in cfg.Jobs)
            {
                var path = job.LocalPath;
                var mi = new ToolStripMenuItem(job.Name);
                mi.Click += (_, _) =>
                {
                    if (Directory.Exists(path))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
                    }
                    else
                    {
                        ShowNotification("LocalSync", $"Không tìm thấy thư mục của \"{job.Name}\".", true);
                    }
                };
                _itemFolders.DropDownItems.Add(mi);
            }
        }
    }

    private string? PickLocalFolderNative()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Chọn thư mục trên máy tính để đồng bộ",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        IWin32Window? owner = _mainWindow is { Visible: true } ? _mainWindow : null;
        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.SelectedPath : null;
    }

    private void ShowNotification(string title, string body, bool isError)
    {
        try
        {
            _notifyIcon.BalloonTipTitle = title;
            _notifyIcon.BalloonTipText = body;
            _notifyIcon.BalloonTipIcon = isError ? ToolTipIcon.Warning : ToolTipIcon.Info;
            _notifyIcon.ShowBalloonTip(4000);
        }
        catch { }
    }

    private void ExitCompletely()
    {
        if (_exiting) return;
        _exiting = true;
        _signalCts.Cancel();

        try { _coordinator.Dispose(); } catch { }
        try { _notifyIcon.Visible = false; _notifyIcon.Dispose(); } catch { }
        try
        {
            if (_mainWindow is not null)
            {
                _mainWindow.AllowRealClose = true;
                _mainWindow.Close();
                _mainWindow.Dispose();
            }
        }
        catch { }
        try { _popupWindow?.Dispose(); } catch { }
        try { _menu.Dispose(); } catch { }
        try { _iconIdle.Dispose(); _iconSyncing.Dispose(); _iconPaused.Dispose(); _iconError.Dispose(); } catch { }
        try { _uiInvoker.Dispose(); } catch { }

        ExitThread();
    }
}
