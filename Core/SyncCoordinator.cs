using System.Diagnostics;
using System.Text.RegularExpressions;

namespace LocalSync.Core;

public sealed class SyncCoordinator : IDisposable
{
    public SyncEngine Engine { get; }
    public AccountProfileService Profiles { get; }

    private readonly object _syncLock = new();
    private CancellationTokenSource? _runCts;
    private Process? _activeProcess;
    private Process? _loginProcess;
    private string _loginAccountName = "";
    private string _loginProvider = "";
    private ActiveRunInfo? _activeRun;
    private DateTimeOffset? _nextInAppRunAt;
    private DateTimeOffset _suppressWatchUntil = DateTimeOffset.MinValue;
    private System.Threading.Timer? _schedulerTimer;
    private System.Threading.Timer? _debounceTimer;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly HashSet<string> _pendingWatchJobIds = new(StringComparer.Ordinal);
    private bool _hasError;
    private bool _paused;
    private bool _watchLocalChanges = true;

    public event Action? StateChanged;
    public event Action<string, string, bool>? NotificationRequested;

    public SyncCoordinator(SyncEngine engine)
    {
        Engine = engine;
        Profiles = new AccountProfileService(engine.DataDir);
        var cfg = Engine.LoadConfig();
        _paused = cfg.Paused;
        _watchLocalChanges = cfg.WatchLocalChanges;
        _hasError = cfg.Jobs.Any(j => j.Enabled && j.LastStatus == "error");
        ResetInAppTimer(cfg.Schedule);

        // Warm caches, fetch account display profiles, and attach watchers off the UI thread
        _ = Task.Run(async () =>
        {
            RebuildWatchers(cfg);
            Engine.WarmSlowCaches();
            RaiseStateChanged();
            if (await Profiles.RefreshAllAsync(Engine, forceRefresh: false))
            {
                RaiseStateChanged();
            }
        });
    }

    public bool IsRunning
    {
        get { lock (_syncLock) return _activeRun is not null; }
    }

    public bool IsPaused
    {
        get { lock (_syncLock) return _paused; }
    }

    public string GetTrayState()
    {
        lock (_syncLock)
        {
            if (_activeRun is not null) return "syncing";
            if (_paused) return "paused";
            if (_hasError) return "error";
            return "idle";
        }
    }

    public AppStatusPayload GetStatusSnapshot()
    {
        // Pure in-memory + direct file read (< 2 ms, zero child process spawns!)
        var engineInfo = Engine.GetEngineInfoFast();
        var config = Engine.LoadConfig();
        var accounts = Engine.ListAccounts();
        foreach (var acc in accounts)
        {
            var prof = Profiles.GetCached(acc.Name);
            if (prof is not null)
            {
                acc.DisplayName = prof.DisplayName;
                acc.Email = prof.Email;
                acc.UsedBytes = prof.UsedBytes;
                acc.TotalBytes = prof.TotalBytes;
            }
        }
        var scheduleStatus = Engine.GetScheduleStatusCached();

        ActiveRunInfo? activeCopy = null;
        string? nextRunIso = null;
        string trayState;
        bool hasError;
        bool paused;
        bool watchLocal;
        bool loginPending;
        string loginName;
        string loginProvider;

        lock (_syncLock)
        {
            paused = _paused;
            watchLocal = _watchLocalChanges;
            loginPending = _loginProcess is not null;
            loginName = _loginAccountName;
            loginProvider = _loginProvider;
            hasError = config.Jobs.Any(j => j.Enabled && j.LastStatus == "error");
            _hasError = hasError;
            trayState = _activeRun is not null ? "syncing" : (paused ? "paused" : (hasError ? "error" : "idle"));

            if (_activeRun is not null)
            {
                activeCopy = new ActiveRunInfo
                {
                    JobId = _activeRun.JobId,
                    JobName = _activeRun.JobName,
                    DryRun = _activeRun.DryRun,
                    StartedAt = _activeRun.StartedAt,
                    Transfers = _activeRun.Transfers,
                    Bytes = _activeRun.Bytes,
                    Deletes = _activeRun.Deletes,
                    SpeedMBs = _activeRun.SpeedMBs,
                    CurrentFile = _activeRun.CurrentFile,
                    QueueTotal = _activeRun.QueueTotal,
                    QueueIndex = _activeRun.QueueIndex,
                };
            }
            if (_nextInAppRunAt.HasValue && config.Schedule.Enabled && !paused)
            {
                nextRunIso = _nextInAppRunAt.Value.ToString("o");
            }
        }

        return new AppStatusPayload
        {
            EngineReady = engineInfo.Ready,
            Engine = engineInfo,
            Accounts = accounts,
            Config = config,
            ScheduleStatus = scheduleStatus,
            AutoStart = Engine.IsAutoStartEnabled(),
            Paused = paused,
            WatchLocalChanges = watchLocal,
            HasError = hasError,
            TrayState = trayState,
            NextInAppRunAt = nextRunIso,
            SuggestedFolder = Engine.GetSuggestedFolderCached(),
            LoginPending = loginPending,
            LoginAccountName = loginName,
            LoginProvider = loginProvider,
            HasDefaultGoogleClient = SecureOAuthStore.HasSavedCredentials(Engine.DataDir),
            Drives = Engine.GetDrivesCached(),
            ActiveRun = activeCopy,
            ExternalSyncActive = activeCopy is null && Engine.IsExternalLockActive(),
        };
    }

    public (bool started, string message) StartOAuthLoginTracked(
        string? requestedName,
        string? provider,
        string? clientId,
        string? clientSecret,
        Action<string>? onConnected)
    {
        var cleanProvider = string.Equals(provider, "onedrive", StringComparison.OrdinalIgnoreCase) ? "onedrive" : "drive";
        var providerLabel = cleanProvider == "onedrive" ? "OneDrive" : "Google Drive";
        var cleanClientId = (clientId ?? "").Trim();
        var cleanClientSecret = (clientSecret ?? "").Trim();

        if (!string.IsNullOrEmpty(cleanClientId) != !string.IsNullOrEmpty(cleanClientSecret))
        {
            throw new InvalidOperationException("Vui lòng nhập đầy đủ cả Client ID và Client Secret (hoặc để trống cả hai).");
        }

        // Automatically use saved default Google Client ID/Secret from Settings when none provided inline
        if (cleanProvider == "drive" && string.IsNullOrEmpty(cleanClientId) && string.IsNullOrEmpty(cleanClientSecret))
        {
            var saved = SecureOAuthStore.LoadCredentials(Engine.DataDir);
            if (saved is not null)
            {
                cleanClientId = saved.Value.clientId;
                cleanClientSecret = saved.Value.clientSecret;
            }
        }

        lock (_syncLock)
        {
            if (_loginProcess is not null)
            {
                return (false, $"Đang có phiên đăng nhập {(_loginProvider == "onedrive" ? "OneDrive" : "Google Drive")} chờ trên trình duyệt. Hãy hoàn tất hoặc bấm Hủy trước.");
            }
        }

        var existing = Engine.ListAccounts();
        string name;
        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            name = SyncEngine.SanitizeSlug(requestedName);
        }
        else
        {
            // Reuse a missing account name referenced by an existing job of the same provider if present
            var cfg = Engine.LoadConfig();
            var prefix = cleanProvider == "onedrive" ? "onedrive-" : "gdrive-";
            var missingRef = cfg.Jobs
                .Select(j => j.RemoteName)
                .FirstOrDefault(r => r.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && !existing.Any(a => string.Equals(a.Name, r, StringComparison.OrdinalIgnoreCase)));
            name = !string.IsNullOrEmpty(missingRef) ? missingRef : Engine.GenerateNextAccountName(cleanProvider);
        }

        if (name.Length < 2 || name.Length > 32)
        {
            throw new InvalidOperationException("Tên tài khoản chỉ gồm chữ cái không dấu, số, dấu gạch ngang (2 đến 32 ký tự).");
        }
        if (existing.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Tên tài khoản này đã tồn tại.");
        }

        Process? proc = null;
        lock (_syncLock)
        {
            if (_loginProcess is not null)
            {
                return (false, $"Đang có phiên đăng nhập chờ trên trình duyệt. Hãy hoàn tất hoặc bấm Hủy trước.");
            }
            _loginAccountName = name;
            _loginProvider = cleanProvider;
            proc = Engine.StartOAuthLogin(name, cleanProvider, cleanClientId, cleanClientSecret, () =>
            {
                lock (_syncLock)
                {
                    _loginProcess = null;
                    _loginAccountName = "";
                    _loginProvider = "";
                }
                var updated = Engine.ListAccounts();
                var connected = updated.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
                if (connected)
                {
                    onConnected?.Invoke(name);
                    _ = Task.Run(async () =>
                    {
                        if (await Profiles.RefreshAllAsync(Engine, forceRefresh: true))
                        {
                            RaiseStateChanged();
                        }
                    });
                }
                RaiseStateChanged();
            });
            _loginProcess = proc;
        }
        RaiseStateChanged();
        return (true, $"Trình duyệt đã mở trang đăng nhập {providerLabel}. Hoàn tất cấp quyền để quay lại ứng dụng.");
    }

    public void CancelPendingOAuthLogin()
    {
        Process? proc;
        lock (_syncLock)
        {
            proc = _loginProcess;
            _loginProcess = null;
            _loginAccountName = "";
            _loginProvider = "";
        }
        if (proc is not null)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { proc.WaitForExit(1500); } catch { }
        }
        RaiseStateChanged();
    }

    public void SetPaused(bool paused)
    {
        var cfg = Engine.LoadConfig();
        cfg.Paused = paused;
        Engine.SaveConfig(cfg);
        lock (_syncLock)
        {
            _paused = paused;
            if (paused) _pendingWatchJobIds.Clear();
        }
        ResetInAppTimer(cfg.Schedule);
        RebuildWatchers(cfg);
        if (paused)
        {
            StopCurrentRun();
        }
        RaiseStateChanged();
    }

    public void SetWatchLocalChanges(bool enabled)
    {
        var cfg = Engine.LoadConfig();
        cfg.WatchLocalChanges = enabled;
        Engine.SaveConfig(cfg);
        lock (_syncLock)
        {
            _watchLocalChanges = enabled;
            if (!enabled) _pendingWatchJobIds.Clear();
        }
        RebuildWatchers(cfg);
        RaiseStateChanged();
    }

    public void ResetInAppTimer(ScheduleConfig schedule)
    {
        lock (_syncLock)
        {
            _schedulerTimer?.Dispose();
            _schedulerTimer = null;

            if (!schedule.Enabled || _paused)
            {
                _nextInAppRunAt = null;
                return;
            }

            // Do not schedule a competing tick while a sync is still running;
            // the active run's finally block will start a fresh full countdown when done.
            if (_activeRun is not null)
            {
                _nextInAppRunAt = null;
                return;
            }

            var mins = Math.Clamp(schedule.IntervalMinutes <= 0 ? 15 : schedule.IntervalMinutes, 5, 1440);
            var interval = TimeSpan.FromMinutes(mins);
            _nextInAppRunAt = DateTimeOffset.Now.Add(interval);

            // One-shot timer so slow syncs never overlap or fire back-to-back.
            _schedulerTimer = new System.Threading.Timer(_ => OnInAppTimerTick(), null, interval, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnInAppTimerTick()
    {
        bool shouldWait = false;
        lock (_syncLock)
        {
            _schedulerTimer?.Dispose();
            _schedulerTimer = null;
            if (_paused)
            {
                _nextInAppRunAt = null;
                return;
            }
            if (_activeRun is not null)
            {
                _nextInAppRunAt = null;
                shouldWait = true;
            }
        }
        if (shouldWait)
        {
            RaiseStateChanged();
            return;
        }
        if (Engine.IsExternalLockActive())
        {
            // Another process is still syncing; re-check after a full interval instead of overlapping.
            ResetInAppTimer(Engine.LoadConfig().Schedule);
            RaiseStateChanged();
            return;
        }
        var (started, _) = RunAllJobsAsync(isAutoTriggered: true).GetAwaiter().GetResult();
        if (!started)
        {
            ResetInAppTimer(Engine.LoadConfig().Schedule);
            RaiseStateChanged();
        }
    }

    private void PauseSchedulerWhileRunningLocked()
    {
        _schedulerTimer?.Dispose();
        _schedulerTimer = null;
        _nextInAppRunAt = null;
    }

    public void RebuildWatchers(SyncConfig? cfg = null)
    {
        cfg ??= Engine.LoadConfig();
        lock (_syncLock)
        {
            foreach (var w in _watchers)
            {
                try
                {
                    w.EnableRaisingEvents = false;
                    w.Dispose();
                }
                catch { }
            }
            _watchers.Clear();

            if (!cfg.WatchLocalChanges || cfg.Paused) return;

            var excludeMatchers = BuildQuickExcludeMatchers(cfg.GlobalExcludes);

            foreach (var job in cfg.Jobs.Where(j => j.Enabled && Directory.Exists(j.LocalPath)))
            {
                try
                {
                    var jobId = job.Id;
                    var rootPath = Path.GetFullPath(job.LocalPath);
                    var jobMatchers = excludeMatchers.Concat(BuildQuickExcludeMatchers(job.Excludes)).ToList();

                    var watcher = new FileSystemWatcher(rootPath)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        InternalBufferSize = 32 * 1024,
                    };

                    void OnFsEvent(object _, FileSystemEventArgs e)
                    {
                        HandleWatcherEvent(jobId, rootPath, e.FullPath, jobMatchers);
                    }

                    void OnRenamed(object _, RenamedEventArgs e)
                    {
                        HandleWatcherEvent(jobId, rootPath, e.FullPath, jobMatchers);
                    }

                    watcher.Created += OnFsEvent;
                    watcher.Changed += OnFsEvent;
                    watcher.Deleted += OnFsEvent;
                    watcher.Renamed += OnRenamed;
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch { }
            }
        }
    }

    private void HandleWatcherEvent(string jobId, string rootPath, string fullPath, List<Regex> excludeMatchers)
    {
        lock (_syncLock)
        {
            if (_paused || !_watchLocalChanges) return;
            if (_activeRun is not null) return;
            if (DateTimeOffset.UtcNow < _suppressWatchUntil) return;
        }

        string rel;
        try
        {
            rel = Path.GetRelativePath(rootPath, fullPath).Replace('\\', '/');
        }
        catch
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(rel) || rel == ".") return;

        // Ignore excluded folders/files immediately without touching disk
        foreach (var rx in excludeMatchers)
        {
            if (rx.IsMatch(rel)) return;
        }

        lock (_syncLock)
        {
            _pendingWatchJobIds.Add(jobId);
            _debounceTimer?.Dispose();
            _debounceTimer = new System.Threading.Timer(_ => FlushPendingWatchJobs(), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        }
    }

    private void FlushPendingWatchJobs()
    {
        List<string> ids;
        lock (_syncLock)
        {
            if (_paused || !_watchLocalChanges || _pendingWatchJobIds.Count == 0) return;
            if (_activeRun is not null)
            {
                // Retry shortly after active run finishes
                _debounceTimer?.Dispose();
                _debounceTimer = new System.Threading.Timer(_ => FlushPendingWatchJobs(), null, TimeSpan.FromSeconds(4), Timeout.InfiniteTimeSpan);
                return;
            }
            ids = [.. _pendingWatchJobIds];
            _pendingWatchJobIds.Clear();
        }

        if (ids.Count == 1)
        {
            _ = StartSingleJobAsync(ids[0], dryRun: false);
        }
        else
        {
            _ = RunAllJobsAsync(isAutoTriggered: true);
        }
    }

    private static List<Regex> BuildQuickExcludeMatchers(IEnumerable<string> patterns)
    {
        var list = new List<Regex>();
        foreach (var raw in patterns)
        {
            var p = (raw ?? "").Trim().Replace('\\', '/');
            if (string.IsNullOrEmpty(p)) continue;

            if (p.EndsWith("/**", StringComparison.Ordinal))
            {
                var dir = Regex.Escape(p[..^3].Trim('/'));
                list.Add(new Regex($@"(^|/){dir}(/|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled));
            }
            else
            {
                var esc = Regex.Escape(p)
                    .Replace(@"\*\*", ".*")
                    .Replace(@"\*", "[^/]*")
                    .Replace(@"\?", ".");
                list.Add(new Regex($@"(^|/){esc}$", RegexOptions.IgnoreCase | RegexOptions.Compiled));
            }
        }
        return list;
    }

    public ScheduleStatus ApplySchedule(ScheduleConfig incoming)
    {
        var cfg = Engine.LoadConfig();
        cfg.Schedule = new ScheduleConfig
        {
            Enabled = incoming.Enabled,
            IntervalMinutes = Math.Clamp(incoming.IntervalMinutes <= 0 ? 15 : incoming.IntervalMinutes, 5, 1440),
            PauseOnMetered = incoming.PauseOnMetered,
            RunWhenClosed = false,
        };
        Engine.SaveConfig(cfg);
        ResetInAppTimer(cfg.Schedule);
        var status = Engine.ApplyWindowsSchedule(cfg.Schedule);
        RaiseStateChanged();
        return status;
    }

    public SyncJob SaveJob(SyncJob input)
    {
        var cfg = Engine.LoadConfig();
        var candidate = Engine.NormalizeJob(input) ?? throw new InvalidOperationException("Thông tin thư mục chưa hợp lệ.");
        if (string.IsNullOrWhiteSpace(candidate.LocalPath) || string.IsNullOrWhiteSpace(candidate.RemoteName))
        {
            throw new InvalidOperationException("Vui lòng chọn đầy đủ thư mục máy tính và tài khoản đám mây.");
        }
        if (!Directory.Exists(candidate.LocalPath))
        {
            throw new InvalidOperationException("Thư mục cục bộ chưa tồn tại trên máy.");
        }

        var idx = cfg.Jobs.FindIndex(j => j.Id == candidate.Id);
        if (idx < 0)
        {
            // Deduplicate identical local <-> remote mapping so repeated setup never creates duplicate rows
            idx = cfg.Jobs.FindIndex(j =>
                string.Equals(j.LocalPath.TrimEnd('\\', '/'), candidate.LocalPath.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
                && string.Equals(j.RemoteName, candidate.RemoteName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(j.RemotePath.Trim('/'), candidate.RemotePath.Trim('/'), StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                candidate.Id = cfg.Jobs[idx].Id;
            }
        }
        if (idx >= 0)
        {
            var prev = cfg.Jobs[idx];
            var pathChanged = !string.Equals(prev.LocalPath, candidate.LocalPath, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(prev.RemoteName, candidate.RemoteName, StringComparison.Ordinal)
                || !string.Equals(prev.RemotePath, candidate.RemotePath, StringComparison.Ordinal)
                || !string.Equals(prev.Mode, candidate.Mode, StringComparison.Ordinal);

            candidate.Initialized = pathChanged ? false : prev.Initialized;
            candidate.LastRunAt = prev.LastRunAt;
            candidate.LastStatus = pathChanged ? "idle" : prev.LastStatus;
            candidate.LastSummary = pathChanged ? "" : prev.LastSummary;
            cfg.Jobs[idx] = candidate;
        }
        else
        {
            cfg.Jobs.Add(candidate);
        }

        Engine.SaveConfig(cfg);
        RebuildWatchers(cfg);
        RaiseStateChanged();
        return candidate;
    }

    public async Task<(SyncJob job, bool started)> CompleteQuickSetupAsync(string localPath, string remoteName, string? remotePath)
    {
        var cleanLocal = (localPath ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanLocal))
        {
            throw new InvalidOperationException("Vui lòng chọn thư mục lưu trữ trên máy tính.");
        }
        try
        {
            Directory.CreateDirectory(cleanLocal);
        }
        catch
        {
            throw new InvalidOperationException("Không thể tạo thư mục ở vị trí này. Hãy chọn thư mục khác.");
        }

        var accounts = Engine.ListAccounts();
        var chosenRemote = SyncEngine.SanitizeSlug(remoteName);
        if (string.IsNullOrEmpty(chosenRemote))
        {
            chosenRemote = accounts.FirstOrDefault()?.Name ?? "";
        }
        if (string.IsNullOrEmpty(chosenRemote))
        {
            throw new InvalidOperationException("Vui lòng đăng nhập tài khoản Google Drive trước.");
        }

        var cleanRemotePath = (remotePath ?? "").Trim().Replace('\\', '/').Trim('/');
        var folderName = Path.GetFileName(cleanLocal.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(folderName)) folderName = "LocalSync";

        var cfg = Engine.LoadConfig();
        var job = new SyncJob
        {
            Name = folderName,
            LocalPath = cleanLocal,
            RemoteName = chosenRemote,
            RemotePath = cleanRemotePath,
            Mode = "two_way",
            Enabled = true,
            Initialized = false,
        };
        var saved = SaveJob(job);

        // Enable OneDrive/Google Drive style automatic two-way sync
        cfg = Engine.LoadConfig();
        cfg.WatchLocalChanges = true;
        cfg.Paused = false;
        if (!cfg.Schedule.Enabled)
        {
            cfg.Schedule.Enabled = true;
            cfg.Schedule.IntervalMinutes = 15;
        }
        Engine.SaveConfig(cfg);

        lock (_syncLock)
        {
            _watchLocalChanges = true;
            _paused = false;
        }
        ResetInAppTimer(cfg.Schedule);
        RebuildWatchers(cfg);
        RaiseStateChanged();

        var (started, _) = await StartSingleJobAsync(saved.Id, dryRun: false, firstSetup: true);
        return (saved, started);
    }

    public void DeleteJob(string id)
    {
        var cleanId = SyncEngine.SanitizeSlug(id);
        lock (_syncLock)
        {
            if (_activeRun is not null && _activeRun.JobId == cleanId)
            {
                throw new InvalidOperationException("Tác vụ đang chạy, hãy dừng trước khi xóa.");
            }
        }
        var cfg = Engine.LoadConfig();
        cfg.Jobs.RemoveAll(j => j.Id == cleanId);
        Engine.SaveConfig(cfg);
        RebuildWatchers(cfg);
        RaiseStateChanged();
    }

    public void StopCurrentRun()
    {
        CancellationTokenSource? cts;
        Process? proc;
        lock (_syncLock)
        {
            cts = _runCts;
            proc = _activeProcess;
        }
        try { cts?.Cancel(); } catch { }
        try { proc?.Kill(entireProcessTree: true); } catch { }
    }

    public Task<(bool started, string? error)> StartSingleJobAsync(string jobId, bool dryRun, bool firstSetup = false)
    {
        var cleanId = SyncEngine.SanitizeSlug(jobId);
        var cfg = Engine.LoadConfig();
        var job = cfg.Jobs.FirstOrDefault(j => j.Id == cleanId);
        if (job is null) return Task.FromResult<(bool, string?)>((false, "Không tìm thấy thư mục đồng bộ."));
        if (!Directory.Exists(job.LocalPath)) return Task.FromResult<(bool, string?)>((false, "Thư mục trên máy tính chưa tồn tại."));

        var engineExe = Engine.FindEnginePath();
        if (string.IsNullOrEmpty(engineExe)) return Task.FromResult<(bool, string?)>((false, "Chưa có thành phần đồng bộ trên máy."));

        lock (_syncLock)
        {
            if (_activeRun is not null)
            {
                return Task.FromResult<(bool, string?)>((false, $"Đang đồng bộ \"{_activeRun.JobName}\". Vui lòng chờ hoàn tất hoặc bấm Dừng."));
            }
        }

        if (!Engine.AcquireLock())
        {
            return Task.FromResult<(bool, string?)>((false, "Một lượt đồng bộ khác đang chạy nền. Vui lòng thử lại sau vài giây."));
        }

        var cts = new CancellationTokenSource();
        lock (_syncLock)
        {
            _runCts = cts;
            PauseSchedulerWhileRunningLocked();
            _activeRun = new ActiveRunInfo
            {
                JobId = job.Id,
                JobName = job.Name,
                DryRun = dryRun,
                StartedAt = DateTime.UtcNow.ToString("o"),
                QueueTotal = 1,
                QueueIndex = 1,
            };
        }
        RaiseStateChanged();

        _ = Task.Run(async () =>
        {
            try
            {
                var initFlag = firstSetup || (job.Mode == "two_way" && !job.Initialized);
                var result = await ExecuteOneAsync(engineExe, job, cfg, dryRun, initFlag, cts.Token);
                if (!result.Ok && !result.Canceled)
                {
                    NotificationRequested?.Invoke(
                        "LocalSync cần chú ý",
                        $"{job.Name}: {result.Summary}",
                        true);
                }
            }
            finally
            {
                lock (_syncLock)
                {
                    _activeRun = null;
                    _activeProcess = null;
                    _runCts?.Dispose();
                    _runCts = null;
                    _suppressWatchUntil = DateTimeOffset.UtcNow.AddSeconds(3);
                }
                Engine.ReleaseLock();
                ResetInAppTimer(Engine.LoadConfig().Schedule);
                RaiseStateChanged();
            }
        });

        return Task.FromResult<(bool, string?)>((true, null));
    }

    public Task<(bool started, string? error)> RunAllJobsAsync(bool isAutoTriggered = false)
    {
        var cfg = Engine.LoadConfig();
        if (isAutoTriggered && cfg.Paused) return Task.FromResult<(bool, string?)>((false, null));

        var jobs = cfg.Jobs.Where(j => j.Enabled && !string.IsNullOrWhiteSpace(j.LocalPath) && !string.IsNullOrWhiteSpace(j.RemoteName)).ToList();
        if (jobs.Count == 0)
        {
            return Task.FromResult<(bool, string?)>((false, isAutoTriggered ? null : "Chưa có thư mục nào đang bật để đồng bộ."));
        }

        var engineExe = Engine.FindEnginePath();
        if (string.IsNullOrEmpty(engineExe))
        {
            return Task.FromResult<(bool, string?)>((false, "Chưa có thành phần đồng bộ trên máy."));
        }

        lock (_syncLock)
        {
            if (_activeRun is not null)
            {
                return Task.FromResult<(bool, string?)>((false, $"Đang đồng bộ \"{_activeRun.JobName}\"."));
            }
        }

        if (!Engine.AcquireLock())
        {
            return Task.FromResult<(bool, string?)>((false, isAutoTriggered ? null : "Một lượt đồng bộ khác đang chạy nền."));
        }

        var cts = new CancellationTokenSource();
        lock (_syncLock)
        {
            _runCts = cts;
            PauseSchedulerWhileRunningLocked();
            _activeRun = new ActiveRunInfo
            {
                JobId = jobs[0].Id,
                JobName = jobs[0].Name,
                DryRun = false,
                StartedAt = DateTime.UtcNow.ToString("o"),
                QueueTotal = jobs.Count,
                QueueIndex = 1,
            };
        }
        RaiseStateChanged();

        _ = Task.Run(async () =>
        {
            var failedNames = new List<string>();
            try
            {
                for (var i = 0; i < jobs.Count; i++)
                {
                    if (cts.Token.IsCancellationRequested) break;
                    var job = jobs[i];
                    var latestCfg = Engine.LoadConfig();
                    lock (_syncLock)
                    {
                        if (_activeRun is not null)
                        {
                            _activeRun.JobId = job.Id;
                            _activeRun.JobName = job.Name;
                            _activeRun.QueueIndex = i + 1;
                            _activeRun.Transfers = 0;
                            _activeRun.Bytes = 0;
                            _activeRun.Deletes = 0;
                            _activeRun.SpeedMBs = 0;
                            _activeRun.CurrentFile = "";
                        }
                    }
                    RaiseStateChanged();

                    if (!Directory.Exists(job.LocalPath))
                    {
                        RecordJobFailure(job, "Thư mục trên máy tính chưa tồn tại.");
                        failedNames.Add(job.Name);
                        continue;
                    }

                    var initFlag = job.Mode == "two_way" && !job.Initialized;
                    var res = await ExecuteOneAsync(engineExe, job, latestCfg, false, initFlag, cts.Token);
                    if (!res.Ok && !res.Canceled)
                    {
                        failedNames.Add(job.Name);
                    }
                }

                if (failedNames.Count > 0)
                {
                    NotificationRequested?.Invoke(
                        "LocalSync cần chú ý",
                        $"Có {failedNames.Count} thư mục chưa đồng bộ xong: {string.Join(", ", failedNames)}.",
                        true);
                }
            }
            finally
            {
                lock (_syncLock)
                {
                    _activeRun = null;
                    _activeProcess = null;
                    _runCts?.Dispose();
                    _runCts = null;
                    _suppressWatchUntil = DateTimeOffset.UtcNow.AddSeconds(3);
                }
                Engine.ReleaseLock();
                ResetInAppTimer(Engine.LoadConfig().Schedule);
                RaiseStateChanged();
            }
        });

        return Task.FromResult<(bool, string?)>((true, null));
    }

    private async Task<SyncRunResult> ExecuteOneAsync(string engineExe, SyncJob job, SyncConfig cfg, bool dryRun, bool firstSetup, CancellationToken ct)
    {
        DateTime lastEmit = DateTime.MinValue;
        var res = await Engine.RunJobProcessAsync(
            engineExe,
            job,
            cfg,
            dryRun,
            firstSetup,
            onSpawn: p => { lock (_syncLock) _activeProcess = p; },
            onProgress: (transfers, bytes, deletes, speed, file) =>
            {
                lock (_syncLock)
                {
                    if (_activeRun is not null)
                    {
                        _activeRun.Transfers = transfers;
                        _activeRun.Bytes = bytes;
                        _activeRun.Deletes = deletes;
                        _activeRun.SpeedMBs = speed;
                        _activeRun.CurrentFile = file;
                    }
                }
                if ((DateTime.UtcNow - lastEmit).TotalMilliseconds >= 600)
                {
                    lastEmit = DateTime.UtcNow;
                    RaiseStateChanged();
                }
            },
            ct);

        var latest = Engine.LoadConfig();
        var target = latest.Jobs.FirstOrDefault(j => j.Id == job.Id);
        if (target is not null && !dryRun)
        {
            target.LastRunAt = DateTime.UtcNow.ToString("o");
            target.LastStatus = res.Ok ? "ok" : (res.Canceled ? "idle" : "error");
            target.LastSummary = res.Summary;
            if (res.Ok && target.Mode == "two_way")
            {
                target.Initialized = true;
            }
            Engine.SaveConfig(latest);
        }

        Engine.AppendHistory(new HistoryEntry
        {
            JobId = job.Id,
            JobName = job.Name,
            Mode = job.Mode,
            DryRun = dryRun,
            Ok = res.Ok,
            Canceled = res.Canceled,
            Transfers = res.Transfers,
            Bytes = res.Bytes,
            Deletes = res.Deletes,
            DurationSec = res.DurationSec,
            Summary = res.Summary,
            Actions = res.Actions,
        });

        return res;
    }

    private void RecordJobFailure(SyncJob job, string summary)
    {
        var latest = Engine.LoadConfig();
        var target = latest.Jobs.FirstOrDefault(j => j.Id == job.Id);
        if (target is not null)
        {
            target.LastRunAt = DateTime.UtcNow.ToString("o");
            target.LastStatus = "error";
            target.LastSummary = summary;
            Engine.SaveConfig(latest);
        }
        Engine.AppendHistory(new HistoryEntry
        {
            JobId = job.Id,
            JobName = job.Name,
            Mode = job.Mode,
            DryRun = false,
            Ok = false,
            Summary = summary,
        });
    }

    public void RaiseStateChanged() => StateChanged?.Invoke();

    public static async Task<int> RunHeadlessScheduledAsync(SyncEngine engine)
    {
        if (!engine.AcquireLock()) return 0;
        try
        {
            var cfg = engine.LoadConfig();
            if (cfg.Paused) return 0;

            var exe = engine.FindEnginePath();
            if (string.IsNullOrEmpty(exe))
            {
                engine.AppendHistory(new HistoryEntry
                {
                    JobId = "system",
                    JobName = "Đồng bộ tự động",
                    Mode = "auto",
                    Ok = false,
                    Summary = "Chưa tìm thấy thành phần đồng bộ trên máy.",
                });
                return 1;
            }

            var jobs = cfg.Jobs.Where(j => j.Enabled && !string.IsNullOrWhiteSpace(j.LocalPath) && !string.IsNullOrWhiteSpace(j.RemoteName)).ToList();
            if (jobs.Count == 0) return 0;

            var hasFail = false;
            foreach (var job in jobs)
            {
                if (!Directory.Exists(job.LocalPath))
                {
                    hasFail = true;
                    job.LastRunAt = DateTime.UtcNow.ToString("o");
                    job.LastStatus = "error";
                    job.LastSummary = "Thư mục trên máy tính chưa tồn tại.";
                    engine.SaveConfig(cfg);
                    engine.AppendHistory(new HistoryEntry
                    {
                        JobId = job.Id,
                        JobName = job.Name,
                        Mode = job.Mode,
                        Ok = false,
                        Summary = job.LastSummary,
                    });
                    continue;
                }

                var res = await engine.RunJobProcessAsync(
                    exe,
                    job,
                    cfg,
                    dryRun: false,
                    firstSetup: job.Mode == "two_way" && !job.Initialized,
                    onSpawn: null,
                    onProgress: null,
                    CancellationToken.None);

                job.LastRunAt = DateTime.UtcNow.ToString("o");
                job.LastStatus = res.Ok ? "ok" : "error";
                job.LastSummary = res.Summary;
                if (res.Ok && job.Mode == "two_way") job.Initialized = true;
                if (!res.Ok) hasFail = true;
                engine.SaveConfig(cfg);
                engine.AppendHistory(new HistoryEntry
                {
                    JobId = job.Id,
                    JobName = job.Name,
                    Mode = job.Mode,
                    Ok = res.Ok,
                    Transfers = res.Transfers,
                    Bytes = res.Bytes,
                    Deletes = res.Deletes,
                    DurationSec = res.DurationSec,
                    Summary = res.Summary,
                    Actions = res.Actions,
                });
            }
            return hasFail ? 2 : 0;
        }
        finally
        {
            engine.ReleaseLock();
        }
    }

    public void Dispose()
    {
        _schedulerTimer?.Dispose();
        _debounceTimer?.Dispose();
        lock (_syncLock)
        {
            foreach (var w in _watchers)
            {
                try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
            }
            _watchers.Clear();
        }
        CancelPendingOAuthLogin();
        StopCurrentRun();
    }
}
