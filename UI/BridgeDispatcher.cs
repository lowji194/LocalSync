using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using LocalSync.Core;
using Microsoft.Web.WebView2.Core;

namespace LocalSync.UI;

public static class WebAssetHelper
{
    private static readonly Assembly Asm = Assembly.GetExecutingAssembly();

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".ico"] = "image/x-icon",
        [".json"] = "application/json; charset=utf-8",
    };

    public static void AttachVirtualHost(CoreWebView2 webView)
    {
        webView.AddWebResourceRequestedFilter($"https://{SyncConstants.VirtualHost}/*", CoreWebView2WebResourceContext.All);
        webView.WebResourceRequested += (_, e) =>
        {
            if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri)) return;
            if (!string.Equals(uri.Host, SyncConstants.VirtualHost, StringComparison.OrdinalIgnoreCase)) return;

            var rel = uri.AbsolutePath.TrimStart('/');
            if (string.IsNullOrEmpty(rel)) rel = "index.html";
            rel = rel.Replace('/', '.').Replace('\\', '.');

            var resName = $"LocalSync.WebUI.{rel}";
            var stream = Asm.GetManifestResourceStream(resName);
            if (stream is null)
            {
                e.Response = webView.Environment.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain; charset=utf-8");
                return;
            }

            var ext = Path.GetExtension(uri.AbsolutePath);
            var mime = MimeTypes.TryGetValue(ext, out var m) ? m : "application/octet-stream";
            e.Response = webView.Environment.CreateWebResourceResponse(
                stream,
                200,
                "OK",
                $"Content-Type: {mime}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");
        };
    }

    public static Icon LoadEmbeddedIcon(string fileName)
    {
        var stream = Asm.GetManifestResourceStream($"LocalSync.Assets.{fileName}");
        if (stream is null) return SystemIcons.Application;
        using (stream)
        {
            return new Icon(stream);
        }
    }
}

public sealed class BridgeDispatcher
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly SyncCoordinator _coordinator;
    private readonly Action _showMainWindow;
    private readonly Action _showSettingsWindow;
    private readonly Action _hidePopupWindow;
    private readonly Action<int> _resizePopup;
    private readonly Action<string> _windowAction;
    private readonly Action _startWindowDrag;
    private readonly Action _exitApp;
    private readonly Func<string?> _pickLocalFolder;
    private readonly Action<string, string, bool> _notify;
    private readonly Action<string>? _qaLog;

    public BridgeDispatcher(
        SyncCoordinator coordinator,
        Action showMainWindow,
        Action showSettingsWindow,
        Action hidePopupWindow,
        Action<int> resizePopup,
        Action<string> windowAction,
        Action startWindowDrag,
        Action exitApp,
        Func<string?> pickLocalFolder,
        Action<string, string, bool> notify,
        Action<string>? qaLog = null)
    {
        _coordinator = coordinator;
        _showMainWindow = showMainWindow;
        _showSettingsWindow = showSettingsWindow;
        _hidePopupWindow = hidePopupWindow;
        _resizePopup = resizePopup;
        _windowAction = windowAction;
        _startWindowDrag = startWindowDrag;
        _exitApp = exitApp;
        _pickLocalFolder = pickLocalFolder;
        _notify = notify;
        _qaLog = qaLog;
    }

    public async void HandleWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (sender is not CoreWebView2 webView) return;
        string id = "";
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
            var method = root.TryGetProperty("method", out var mProp) ? mProp.GetString() ?? "" : "";
            var payload = root.TryGetProperty("params", out var pProp) ? pProp : default;

            var result = await DispatchAsync(method, payload);
            SendResponse(webView, id, true, result, null);
        }
        catch (Exception ex)
        {
            var friendly = ex is InvalidOperationException ? ex.Message : "Không thể thực hiện yêu cầu. Vui lòng thử lại.";
            SendResponse(webView, id, false, null, friendly);
        }
    }

    private static void SendResponse(CoreWebView2 target, string id, bool ok, object? data, string? error)
    {
        try
        {
            var msg = JsonSerializer.Serialize(new { type = "response", id, ok, data, error });
            target.PostWebMessageAsJson(msg);
        }
        catch { }
    }

    public static void PushEvent(CoreWebView2? target, string eventName, object? data)
    {
        if (target is null) return;
        try
        {
            var msg = JsonSerializer.Serialize(new { type = "event", @event = eventName, data });
            target.PostWebMessageAsJson(msg);
        }
        catch { }
    }

    private async Task<object?> DispatchAsync(string method, JsonElement p)
    {
        var eng = _coordinator.Engine;

        switch (method)
        {
            case "status.get":
                return await Task.Run(_coordinator.GetStatusSnapshot);

            case "logs.get":
                return await Task.Run(() => new { items = eng.LoadHistory() });

            case "logs.clear":
                eng.ClearHistory();
                return new { ok = true };

            case "config.save":
            {
                var current = eng.LoadConfig();
                if (p.ValueKind == JsonValueKind.Object)
                {
                    if (p.TryGetProperty("globalExcludes", out var ge) && ge.ValueKind == JsonValueKind.Array)
                    {
                        current.GlobalExcludes = ge.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                    }
                    if (p.TryGetProperty("bandwidthLimitMBs", out var bw) && bw.TryGetDouble(out var bwVal))
                    {
                        current.BandwidthLimitMBs = bwVal;
                    }
                }
                var saved = eng.SaveConfig(current);
                _coordinator.RebuildWatchers(saved);
                _coordinator.RaiseStateChanged();
                return new { ok = true, config = saved };
            }

            case "watch.set":
            {
                var enabled = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("enabled", out var en) && en.GetBoolean();
                _coordinator.SetWatchLocalChanges(enabled);
                return new { ok = true, watchLocalChanges = enabled };
            }

            case "setup.complete":
            {
                var localPath = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("localPath", out var lp) ? lp.GetString() ?? "" : "";
                var remoteName = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("remoteName", out var rn) ? rn.GetString() ?? "" : "";
                var remotePath = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("remotePath", out var rp) ? rp.GetString() ?? "" : "";
                var (job, started) = await _coordinator.CompleteQuickSetupAsync(localPath, remoteName, remotePath);
                return new { ok = true, job, started };
            }

            case "schedule.apply":
            {
                var sched = JsonSerializer.Deserialize<ScheduleConfig>(p.GetRawText(), JsonOpts) ?? new ScheduleConfig();
                var status = _coordinator.ApplySchedule(sched);
                return new { ok = true, schedule = eng.LoadConfig().Schedule, scheduleStatus = status };
            }

            case "autostart.set":
            {
                var enabled = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("enabled", out var en) && en.GetBoolean();
                eng.SetAutoStart(enabled);
                _coordinator.RaiseStateChanged();
                return new { ok = true, autoStart = eng.IsAutoStartEnabled() };
            }

            case "pause.set":
            {
                var paused = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("paused", out var pv) && pv.GetBoolean();
                _coordinator.SetPaused(paused);
                return new { ok = true, paused = _coordinator.IsPaused };
            }

            case "jobs.save":
            {
                var incoming = JsonSerializer.Deserialize<SyncJob>(p.GetRawText(), JsonOpts)
                    ?? throw new InvalidOperationException("Dữ liệu cặp thư mục chưa hợp lệ.");
                var saved = _coordinator.SaveJob(incoming);
                return new { ok = true, job = saved, config = eng.LoadConfig() };
            }

            case "jobs.delete":
            {
                var jobId = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("id", out var jp) ? jp.GetString() ?? "" : "";
                _coordinator.DeleteJob(jobId);
                return new { ok = true, config = eng.LoadConfig() };
            }

            case "jobs.run":
            {
                var jobId = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("id", out var jp) ? jp.GetString() ?? "" : "";
                var dryRun = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("dryRun", out var dp) && dp.GetBoolean();
                var (started, err) = await _coordinator.StartSingleJobAsync(jobId, dryRun);
                if (!started) throw new InvalidOperationException(err ?? "Không thể bắt đầu đồng bộ.");
                return new { ok = true };
            }

            case "jobs.runAll":
            {
                var (started, err) = await _coordinator.RunAllJobsAsync(isAutoTriggered: false);
                if (!started) throw new InvalidOperationException(err ?? "Không thể bắt đầu đồng bộ.");
                return new { ok = true };
            }

            case "jobs.stop":
                _coordinator.StopCurrentRun();
                return new { ok = true };

            case "folder.pickLocal":
            {
                var selected = _pickLocalFolder();
                return new { path = selected ?? "" };
            }

            case "folder.openLocal":
            {
                var path = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("path", out var pp) ? pp.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                {
                    throw new InvalidOperationException("Thư mục không còn tồn tại trên máy tính.");
                }
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
                return new { ok = true };
            }

            case "cloud.listFolders":
            {
                var remote = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("remoteName", out var rp) ? rp.GetString() ?? "" : "";
                var path = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("path", out var pp) ? pp.GetString() ?? "" : "";
                var folders = await eng.ListCloudFoldersAsync(remote, path);
                return new { path = (path ?? "").Trim().Replace('\\', '/').Trim('/'), folders };
            }

            case "accounts.add":
            {
                var rawName = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                var provider = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("provider", out var pp) ? pp.GetString() ?? "drive" : "drive";
                var clientId = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("clientId", out var cid) ? cid.GetString() ?? "" : "";
                var clientSecret = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("clientSecret", out var csec) ? csec.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(eng.FindEnginePath()))
                {
                    throw new InvalidOperationException("Chưa có thành phần đồng bộ trên máy. Hãy cài đặt bản độc lập trước.");
                }
                var (started, message) = _coordinator.StartOAuthLoginTracked(rawName, provider, clientId, clientSecret, connectedName =>
                {
                    _notify("LocalSync", $"Đã đăng nhập tài khoản {connectedName}.", false);
                });
                return new
                {
                    ok = started,
                    alreadyPending = !started,
                    message,
                };
            }

            case "accounts.cancelLogin":
                _coordinator.CancelPendingOAuthLogin();
                return new { ok = true };

            case "oauth.saveDefault":
            {
                var clientId = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("clientId", out var cid) ? cid.GetString() ?? "" : "";
                var clientSecret = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("clientSecret", out var csec) ? csec.GetString() ?? "" : "";
                SecureOAuthStore.SaveCredentials(eng.DataDir, clientId, clientSecret);
                _coordinator.RaiseStateChanged();
                return new { ok = true, hasDefaultGoogleClient = true };
            }

            case "oauth.clearDefault":
                SecureOAuthStore.ClearCredentials(eng.DataDir);
                _coordinator.RaiseStateChanged();
                return new { ok = true, hasDefaultGoogleClient = false };

            case "accounts.remove":
            {
                var rawName = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                var name = SyncEngine.SanitizeSlug(rawName);
                if (string.IsNullOrEmpty(name)) throw new InvalidOperationException("Tên tài khoản chưa hợp lệ.");
                await Task.Run(() => eng.RemoveAccount(name));
                _coordinator.Profiles.Remove(name);
                _coordinator.RaiseStateChanged();
                return new { ok = true };
            }

            case "accounts.refreshProfiles":
            {
                await _coordinator.Profiles.RefreshAllAsync(eng, forceRefresh: true);
                _coordinator.RaiseStateChanged();
                return new { ok = true };
            }

            case "engine.install":
            {
                if (_coordinator.IsRunning)
                {
                    throw new InvalidOperationException("Đang có tác vụ đồng bộ chạy. Vui lòng chờ hoàn tất trước khi cài đặt.");
                }
                try
                {
                    var info = await eng.InstallPortableEngineAsync();
                    _coordinator.RaiseStateChanged();
                    return new { ok = true, engine = info };
                }
                catch
                {
                    throw new InvalidOperationException("Không thể tải hoặc cài đặt bản độc lập. Vui lòng kiểm tra kết nối mạng và thử lại.");
                }
            }

            case "app.openMain":
                _hidePopupWindow();
                _showMainWindow();
                return new { ok = true };

            case "app.openSettings":
                _hidePopupWindow();
                _showSettingsWindow();
                return new { ok = true };

            case "app.hidePopup":
                _hidePopupWindow();
                return new { ok = true };

            case "popup.resize":
            {
                var h = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("height", out var hp) && hp.TryGetInt32(out var hv) ? hv : 260;
                _resizePopup(h);
                return new { ok = true };
            }

            case "window.action":
            {
                var act = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("action", out var ap) ? ap.GetString() ?? "" : "";
                _windowAction(act);
                return new { ok = true };
            }

            case "window.drag":
                _startWindowDrag();
                return new { ok = true };

            case "app.exit":
                _exitApp();
                return new { ok = true };

            case "qa.error":
                if (_qaLog is not null && p.ValueKind == JsonValueKind.Object)
                {
                    _qaLog(p.TryGetProperty("message", out var mp) ? mp.GetString() ?? "" : "");
                }
                return new { ok = true };

            default:
                throw new InvalidOperationException("Không tìm thấy yêu cầu.");
        }
    }
}
