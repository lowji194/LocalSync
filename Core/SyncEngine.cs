using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LocalSync.Core;

public sealed class SyncEngine
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(3),
    };

    public string AppDataRoot { get; }
    public string BinDir { get; }
    public string PortableEnginePath { get; }
    public string ExePortableEnginePath { get; }
    public string DataDir { get; }
    public string ConfigPath { get; }
    public string HistoryPath { get; }
    public string LockPath { get; }
    public string FiltersDir { get; }
    public string WorkDir { get; }
    public string WebViewDataDir { get; }
    public string ExecutablePath { get; }

    private readonly object _fileLock = new();
    private readonly object _historyLock = new();
    private readonly List<HistoryEntry> _sessionHistory = [];
    private readonly object _cacheLock = new();
    private string? _cachedEnginePath;
    private EngineInfo? _cachedEngineInfo;
    private ScheduleStatus? _cachedScheduleStatus;
    private string? _cachedSuggestedFolder;
    private List<string>? _cachedDrives;
    private bool _engineSearched;

    public SyncEngine(string? customDataRoot = null)
    {
        ExecutablePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? AppContext.BaseDirectory;
        var exeDir = Path.GetDirectoryName(ExecutablePath) ?? AppContext.BaseDirectory;

        AppDataRoot = string.IsNullOrWhiteSpace(customDataRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalSync")
            : customDataRoot;

        BinDir = Path.Combine(AppDataRoot, "bin");
        PortableEnginePath = Path.Combine(BinDir, "rclone.exe");
        ExePortableEnginePath = Path.Combine(exeDir, "bin", "rclone.exe");
        DataDir = Path.Combine(AppDataRoot, "data");
        ConfigPath = Path.Combine(DataDir, "config.json");
        HistoryPath = Path.Combine(DataDir, "history.json");
        LockPath = Path.Combine(DataDir, "sync.lock");
        FiltersDir = Path.Combine(DataDir, "filters");
        WorkDir = Path.Combine(DataDir, "state");
        WebViewDataDir = Path.Combine(AppDataRoot, "webview2");

        EnsureDataDirs();
        TryDeleteLegacyHistoryFile();
    }

    private void TryDeleteLegacyHistoryFile()
    {
        try
        {
            if (File.Exists(HistoryPath)) File.Delete(HistoryPath);
        }
        catch { }
    }

    public void EnsureDataDirs()
    {
        Directory.CreateDirectory(AppDataRoot);
        Directory.CreateDirectory(BinDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(FiltersDir);
        Directory.CreateDirectory(WorkDir);
        Directory.CreateDirectory(WebViewDataDir);

        lock (_fileLock)
        {
            if (!File.Exists(ConfigPath))
            {
                WriteAtomic(ConfigPath, JsonSerializer.Serialize(new SyncConfig(), JsonOpts));
            }
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public static string SanitizeSlug(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        return Regex.Replace(s.Trim(), @"[^a-zA-Z0-9_-]", "");
    }

    public SyncJob? NormalizeJob(SyncJob? j)
    {
        if (j is null) return null;
        var id = SanitizeSlug(j.Id);
        if (string.IsNullOrEmpty(id))
        {
            id = $"job-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():x}-{Guid.NewGuid().ToString("N")[..4]}";
        }
        var localPath = (j.LocalPath ?? "").Trim();
        var name = (j.Name ?? "").Trim();
        if (name.Length > 80) name = name[..80];
        if (string.IsNullOrEmpty(name))
        {
            try { name = Path.GetFileName(localPath.TrimEnd('\\', '/')); } catch { name = ""; }
            if (string.IsNullOrEmpty(name)) name = "Cặp thư mục";
        }
        var remoteName = SanitizeSlug(j.RemoteName);
        var remotePath = (j.RemotePath ?? "").Trim().Replace('\\', '/').TrimStart('/');
        var mode = SyncConstants.ValidModes.Contains(j.Mode ?? "") ? j.Mode! : "two_way";
        var excludes = (j.Excludes ?? [])
            .Select(x => (x ?? "").Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new SyncJob
        {
            Id = id,
            Name = name,
            LocalPath = localPath,
            RemoteName = remoteName,
            RemotePath = remotePath,
            Mode = mode,
            Enabled = j.Enabled,
            Excludes = excludes,
            Initialized = j.Initialized,
            LastRunAt = j.LastRunAt,
            LastStatus = string.IsNullOrWhiteSpace(j.LastStatus) ? "idle" : j.LastStatus,
            LastSummary = j.LastSummary ?? "",
        };
    }

    public SyncConfig LoadConfig()
    {
        EnsureDataDirs();
        lock (_fileLock)
        {
            try
            {
                var raw = File.ReadAllText(ConfigPath, Encoding.UTF8);
                var cfg = JsonSerializer.Deserialize<SyncConfig>(raw, JsonOpts) ?? new SyncConfig();
                cfg.Schedule ??= new ScheduleConfig();
                cfg.Schedule.IntervalMinutes = Math.Clamp(cfg.Schedule.IntervalMinutes <= 0 ? 15 : cfg.Schedule.IntervalMinutes, 5, 1440);
                cfg.BandwidthLimitMBs = Math.Clamp(cfg.BandwidthLimitMBs, 0, 1000);
                cfg.GlobalExcludes = cfg.GlobalExcludes is { Count: > 0 }
                    ? cfg.GlobalExcludes.Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct().ToList()
                    : [.. SyncConstants.DefaultExcludes];
                cfg.Jobs = (cfg.Jobs ?? []).Select(NormalizeJob).Where(j => j is not null).Cast<SyncJob>().ToList();
                return cfg;
            }
            catch
            {
                return new SyncConfig();
            }
        }
    }

    public SyncConfig SaveConfig(SyncConfig cfg)
    {
        EnsureDataDirs();
        var clean = new SyncConfig
        {
            Schedule = new ScheduleConfig
            {
                Enabled = cfg.Schedule?.Enabled ?? false,
                IntervalMinutes = Math.Clamp((cfg.Schedule?.IntervalMinutes ?? 15) <= 0 ? 15 : cfg.Schedule!.IntervalMinutes, 5, 1440),
                PauseOnMetered = cfg.Schedule?.PauseOnMetered ?? false,
                RunWhenClosed = false,
            },
            GlobalExcludes = (cfg.GlobalExcludes ?? [.. SyncConstants.DefaultExcludes])
                .Select(x => (x ?? "").Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            BandwidthLimitMBs = Math.Clamp(cfg.BandwidthLimitMBs, 0, 1000),
            Paused = cfg.Paused,
            WatchLocalChanges = cfg.WatchLocalChanges,
            Jobs = (cfg.Jobs ?? []).Select(NormalizeJob).Where(j => j is not null).Cast<SyncJob>().ToList(),
        };

        lock (_fileLock)
        {
            WriteAtomic(ConfigPath, JsonSerializer.Serialize(clean, JsonOpts));
        }
        return clean;
    }

    public List<HistoryEntry> LoadHistory()
    {
        lock (_historyLock)
        {
            return [.. _sessionHistory];
        }
    }

    public HistoryEntry AppendHistory(HistoryEntry entry)
    {
        entry.Id = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():x}-{Guid.NewGuid().ToString("N")[..4]}";
        entry.At = DateTime.UtcNow.ToString("o");
        lock (_historyLock)
        {
            _sessionHistory.Insert(0, entry);
            if (_sessionHistory.Count > 200)
            {
                _sessionHistory.RemoveRange(200, _sessionHistory.Count - 200);
            }
        }
        return entry;
    }

    public void ClearHistory()
    {
        lock (_historyLock)
        {
            _sessionHistory.Clear();
        }
        TryDeleteLegacyHistoryFile();
    }

    public string? FindEnginePath(bool forceRefresh = false)
    {
        lock (_cacheLock)
        {
            if (!forceRefresh && _engineSearched)
            {
                if (_cachedEnginePath is null || File.Exists(_cachedEnginePath))
                {
                    return _cachedEnginePath;
                }
            }
        }

        string? found = null;
        if (File.Exists(PortableEnginePath)) found = PortableEnginePath;
        else if (File.Exists(ExePortableEnginePath)) found = ExePortableEnginePath;

        if (found is null)
        {
            try
            {
                var psi = new ProcessStartInfo("where.exe", "rclone")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    var outText = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(3000);
                    found = outText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim())
                        .FirstOrDefault(File.Exists);
                }
            }
            catch { }
        }

        if (found is null)
        {
            var wingetRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetRoot))
            {
                var stack = new Stack<string>();
                stack.Push(wingetRoot);
                var visited = 0;
                while (stack.Count > 0 && visited < 300)
                {
                    visited++;
                    var dir = stack.Pop();
                    try
                    {
                        foreach (var f in Directory.EnumerateFiles(dir, "rclone.exe"))
                        {
                            found = f;
                            break;
                        }
                        if (found is not null) break;
                        foreach (var sub in Directory.EnumerateDirectories(dir))
                        {
                            if (Path.GetFileName(sub).Contains("rclone", StringComparison.OrdinalIgnoreCase))
                            {
                                stack.Push(sub);
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        lock (_cacheLock)
        {
            _cachedEnginePath = found;
            _engineSearched = true;
        }
        return found;
    }

    public EngineInfo GetEngineInfoFast()
    {
        lock (_cacheLock)
        {
            if (_cachedEngineInfo is not null) return _cachedEngineInfo;
        }
        // Zero-subprocess check so initial UI paint is instant
        if (File.Exists(PortableEnginePath) || File.Exists(ExePortableEnginePath))
        {
            return new EngineInfo { Ready = true, Version = "", IsPortable = true };
        }
        return new EngineInfo { Ready = true, Version = "", IsPortable = false };
    }

    public EngineInfo GetEngineInfo(bool forceRefresh = false)
    {
        lock (_cacheLock)
        {
            if (!forceRefresh && _cachedEngineInfo is not null) return _cachedEngineInfo;
        }

        var exe = FindEnginePath(forceRefresh);
        if (string.IsNullOrEmpty(exe))
        {
            var missing = new EngineInfo { Ready = false, Version = "", IsPortable = false };
            lock (_cacheLock) _cachedEngineInfo = missing;
            return missing;
        }

        var version = "";
        try
        {
            var outText = RunQuickCapture(exe, ["version"], 5000);
            var m = Regex.Match(outText, @"v\d+\.\d+(?:\.\d+)?");
            if (m.Success) version = m.Value;
        }
        catch { }

        var fullExe = Path.GetFullPath(exe);
        var isPortable = string.Equals(fullExe, Path.GetFullPath(PortableEnginePath), StringComparison.OrdinalIgnoreCase)
            || string.Equals(fullExe, Path.GetFullPath(ExePortableEnginePath), StringComparison.OrdinalIgnoreCase);

        var info = new EngineInfo { Ready = true, Version = version, IsPortable = isPortable };
        lock (_cacheLock) _cachedEngineInfo = info;
        return info;
    }

    public ScheduleStatus GetScheduleStatusCached()
    {
        lock (_cacheLock)
        {
            return _cachedScheduleStatus ?? new ScheduleStatus { Registered = false };
        }
    }

    public List<string> GetDrivesCached()
    {
        lock (_cacheLock)
        {
            return _cachedDrives ?? [];
        }
    }

    public string GetSuggestedFolderCached()
    {
        lock (_cacheLock)
        {
            if (!string.IsNullOrEmpty(_cachedSuggestedFolder)) return _cachedSuggestedFolder;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "LocalSync");
    }

    public void WarmSlowCaches()
    {
        RemoveLegacyScheduledTask();
        _ = GetEngineInfo(forceRefresh: true);
        var drives = ListLocalDrives();
        var suggested = SuggestDefaultLocalFolder();
        lock (_cacheLock)
        {
            _cachedScheduleStatus = new ScheduleStatus { Registered = false };
            _cachedDrives = drives;
            _cachedSuggestedFolder = suggested;
        }
    }

    public async Task<EngineInfo> InstallPortableEngineAsync(CancellationToken ct = default)
    {
        EnsureDataDirs();
        var tempRoot = Path.Combine(DataDir, $"engine-tmp-{Guid.NewGuid():N}");
        var zipPath = Path.Combine(tempRoot, "bundle.zip");
        var extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(extractDir);

        try
        {
            using (var resp = await Http.GetAsync("https://downloads.rclone.org/rclone-current-windows-amd64.zip", HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await netStream.CopyToAsync(fs, ct);
            }

            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            string? foundExe = null;
            foreach (var file in Directory.EnumerateFiles(extractDir, "rclone.exe", SearchOption.AllDirectories))
            {
                foundExe = file;
                break;
            }
            if (string.IsNullOrEmpty(foundExe))
            {
                throw new InvalidOperationException("BUNDLE_INVALID");
            }

            var verOut = RunQuickCapture(foundExe, ["version"], 8000);
            if (!verOut.Contains("rclone", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("BUNDLE_INVALID");
            }

            var staged = Path.Combine(BinDir, "rclone.exe.new");
            File.Copy(foundExe, staged, overwrite: true);
            File.Move(staged, PortableEnginePath, overwrite: true);

            return GetEngineInfo(forceRefresh: true);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static string ResolveRcloneConfigPath()
    {
        var envConf = Environment.GetEnvironmentVariable("RCLONE_CONFIG");
        if (!string.IsNullOrWhiteSpace(envConf)) return envConf.Trim();
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "rclone", "rclone.conf");
    }

    public List<CloudAccount> ListAccounts()
    {
        // Parse rclone.conf directly in C# (< 1 ms, zero subprocess spawn).
        // Never exposes token, client_id, or client_secret — only section name, type, and boolean flag.
        var confPath = ResolveRcloneConfigPath();
        var list = new List<CloudAccount>();
        if (!File.Exists(confPath)) return list;

        try
        {
            string currentName = "";
            string currentType = "";
            bool hasClientId = false;

            void Flush()
            {
                if (!string.IsNullOrEmpty(currentName) && !string.IsNullOrEmpty(currentType))
                {
                    list.Add(new CloudAccount
                    {
                        Name = currentName,
                        Type = currentType,
                        HasCustomClientId = hasClientId,
                    });
                }
            }

            foreach (var rawLine in File.ReadLines(confPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
                if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
                {
                    Flush();
                    currentName = line[1..^1].Trim();
                    currentType = "";
                    hasClientId = false;
                    continue;
                }
                if (string.IsNullOrEmpty(currentName)) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var val = line[(eq + 1)..].Trim();
                if (string.Equals(key, "type", StringComparison.OrdinalIgnoreCase))
                {
                    currentType = val;
                }
                else if (string.Equals(key, "client_id", StringComparison.OrdinalIgnoreCase) && val.Length > 0)
                {
                    hasClientId = true;
                }
            }
            Flush();
            return list;
        }
        catch
        {
            return [];
        }
    }

    public async Task<List<CloudFolderEntry>> ListCloudFoldersAsync(string remoteName, string? remotePath, CancellationToken ct = default)
    {
        var exe = FindEnginePath() ?? throw new InvalidOperationException("Chưa có thành phần đồng bộ trên máy.");
        var cleanRemote = SanitizeSlug(remoteName);
        if (string.IsNullOrEmpty(cleanRemote))
        {
            throw new InvalidOperationException("Tài khoản đám mây chưa hợp lệ.");
        }
        var cleanPath = (remotePath ?? "").Trim().Replace('\\', '/').Trim('/');
        var target = string.IsNullOrEmpty(cleanPath) ? $"{cleanRemote}:" : $"{cleanRemote}:{cleanPath}";

        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("lsjson");
        psi.ArgumentList.Add(target);
        psi.ArgumentList.Add("--dirs-only");
        psi.ArgumentList.Add("--no-modtime");
        psi.ArgumentList.Add("--no-mimetype");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Không thể kết nối đám mây.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(25));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new InvalidOperationException("Đám mây phản hồi quá chậm. Vui lòng thử lại.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException(FriendlyError(stderr));
        }

        var result = new List<CloudFolderEntry>();
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(stdout) ? "[]" : stdout);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    var name = el.TryGetProperty("Name", out var nProp) ? nProp.GetString() ?? "" : "";
                    if (string.IsNullOrEmpty(name)) continue;
                    var fullPath = string.IsNullOrEmpty(cleanPath) ? name : $"{cleanPath}/{name}";
                    result.Add(new CloudFolderEntry { Name = name, Path = fullPath });
                }
            }
        }
        catch
        {
            throw new InvalidOperationException("Không thể đọc danh sách thư mục trên đám mây.");
        }

        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        return result;
    }

    public Process StartOAuthLogin(string accountName, string provider, string? clientId, string? clientSecret, Action onExited)
    {
        var exe = FindEnginePath() ?? throw new InvalidOperationException("Chưa có thành phần đồng bộ trên máy.");
        var cleanProvider = string.Equals(provider, "onedrive", StringComparison.OrdinalIgnoreCase) ? "onedrive" : "drive";
        var cleanClientId = (clientId ?? "").Trim();
        var cleanClientSecret = (clientSecret ?? "").Trim();

        if (!string.IsNullOrEmpty(cleanClientId) != !string.IsNullOrEmpty(cleanClientSecret))
        {
            throw new InvalidOperationException("Vui lòng nhập đầy đủ cả Client ID và Client Secret (hoặc để trống cả hai).");
        }

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("config");
        psi.ArgumentList.Add("create");
        psi.ArgumentList.Add(accountName);
        psi.ArgumentList.Add(cleanProvider);
        if (cleanProvider == "drive")
        {
            psi.ArgumentList.Add("scope=drive");
        }
        if (!string.IsNullOrEmpty(cleanClientId) && !string.IsNullOrEmpty(cleanClientSecret))
        {
            psi.ArgumentList.Add($"client_id={cleanClientId}");
            psi.ArgumentList.Add($"client_secret={cleanClientSecret}");
        }
        psi.ArgumentList.Add("config_is_local=true");

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.Exited += (_, _) =>
        {
            try { onExited(); } catch { }
            proc.Dispose();
        };
        proc.Start();
        try { proc.StandardInput.Close(); } catch { }
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        return proc;
    }

    public void RemoveAccount(string accountName)
    {
        var exe = FindEnginePath() ?? throw new InvalidOperationException("Chưa có thành phần đồng bộ trên máy.");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("config");
        psi.ArgumentList.Add("delete");
        psi.ArgumentList.Add(accountName);
        using var proc = Process.Start(psi);
        proc?.WaitForExit(10000);
    }

    public string WriteFilterFile(SyncJob job, List<string> globalExcludes)
    {
        EnsureDataDirs();
        var rules = globalExcludes
            .Concat(job.Excludes ?? [])
            .Select(r => (r ?? "").Trim())
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Select(r => $"- {r}")
            .ToList();
        var filterPath = Path.Combine(FiltersDir, $"{SanitizeSlug(job.Id)}.txt");
        WriteAtomic(filterPath, rules.Count > 0 ? string.Join("\n", rules) + "\n" : "");
        return filterPath;
    }

    public List<string> BuildEngineArgs(SyncJob job, SyncConfig config, bool dryRun, bool firstSetup)
    {
        var remoteTarget = string.IsNullOrEmpty(job.RemotePath)
            ? $"{job.RemoteName}:"
            : $"{job.RemoteName}:{job.RemotePath}";
        var filterFile = WriteFilterFile(job, config.GlobalExcludes);

        var remoteType = ListAccounts()
            .FirstOrDefault(a => string.Equals(a.Name, job.RemoteName, StringComparison.OrdinalIgnoreCase))?.Type ?? "drive";

        var common = new List<string>
        {
            "--filter-from", filterFile,
            "--create-empty-src-dirs",
            "--transfers", "4",
            "--checkers", "8",
            "--retries", "5",
            "--low-level-retries", "10",
            "--timeout", "2m",
            "--contimeout", "30s",
            "--stats", "1s",
            "--stats-one-line",
            "--use-json-log",
            "--log-level", "INFO",
        };
        if (string.Equals(remoteType, "drive", StringComparison.OrdinalIgnoreCase))
        {
            common.Add("--drive-skip-gdocs");
            common.Add("--drive-chunk-size");
            common.Add("64M");
            common.Add("--fast-list");
        }
        if (config.BandwidthLimitMBs > 0)
        {
            common.Add("--bwlimit");
            common.Add($"{config.BandwidthLimitMBs:0.##}M");
        }
        if (dryRun)
        {
            common.Add("--dry-run");
        }

        var args = new List<string>();
        if (job.Mode == "two_way")
        {
            var jobWorkDir = Path.Combine(WorkDir, SanitizeSlug(job.Id));
            Directory.CreateDirectory(jobWorkDir);
            args.AddRange(["bisync", job.LocalPath, remoteTarget, "--workdir", jobWorkDir, "--conflict-resolve", "newer", "--resilient", "--recover"]);
            if (firstSetup || !job.Initialized)
            {
                args.Add("--resync");
            }
        }
        else if (job.Mode == "upload")
        {
            args.AddRange(["sync", job.LocalPath, remoteTarget]);
        }
        else if (job.Mode == "download")
        {
            args.AddRange(["sync", remoteTarget, job.LocalPath]);
        }
        else if (job.Mode == "copy_up")
        {
            args.AddRange(["copy", job.LocalPath, remoteTarget]);
        }
        else
        {
            args.AddRange(["copy", remoteTarget, job.LocalPath]);
        }

        args.AddRange(common);
        return args;
    }

    public static string StripAnsi(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return Regex.Replace(s, @"\x1B\[[0-9;]*m", "");
    }

    public static bool IsGenericBisyncWrapper(string? rawMsg)
    {
        var s = StripAnsi(rawMsg).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(s)) return true;
        if (s.Contains("prior lock file") || s.Contains("ratelimit") || s.Contains("rate limit")
            || s.Contains("duplicate") || s.Contains("invalid_grant") || s.Contains("token")
            || s.Contains("permission denied") || s.Contains("access is denied")
            || s.Contains("quota") || s.Contains("timeout") || s.Contains("timed out"))
        {
            return false;
        }
        return s.Contains("bisync aborted")
            || s.Contains("bisync critical error")
            || s.Contains("must run --resync")
            || s.Contains("cannot find prior path")
            || s.Contains("failed to bisync");
    }

    private static void CleanStaleJobLockFiles(string jobWorkDir)
    {
        try
        {
            if (!Directory.Exists(jobWorkDir)) return;
            foreach (var lckPath in Directory.EnumerateFiles(jobWorkDir, "*.lck"))
            {
                try
                {
                    var text = File.ReadAllText(lckPath);
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("PID", out var pidProp))
                    {
                        var pidStr = pidProp.ValueKind == JsonValueKind.String
                            ? pidProp.GetString()
                            : pidProp.ToString();
                        if (int.TryParse(pidStr, out var pid) && pid > 0)
                        {
                            var alive = false;
                            try
                            {
                                using var p = Process.GetProcessById(pid);
                                alive = !p.HasExited && p.ProcessName.Contains("rclone", StringComparison.OrdinalIgnoreCase);
                            }
                            catch { }
                            if (!alive)
                            {
                                File.Delete(lckPath);
                            }
                        }
                    }
                }
                catch
                {
                    try
                    {
                        var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(lckPath);
                        if (age > TimeSpan.FromMinutes(10)) File.Delete(lckPath);
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    public static string FriendlyError(string? rawMsg)
    {
        var s = (rawMsg ?? "").ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(s)) return "Chưa rõ nguyên nhân. Vui lòng thử lại.";
        if (s.Contains("directory not found") || s.Contains("cannot find the path") || s.Contains("does not exist"))
            return "Không tìm thấy thư mục cục bộ hoặc thư mục trên đám mây.";
        if ((s.Contains("token") && (s.Contains("expired") || s.Contains("invalid") || s.Contains("revoked"))) || s.Contains("aadsts") || s.Contains("invalid_grant"))
            return "Phiên đăng nhập đám mây đã hết hạn. Vui lòng đăng nhập lại tài khoản.";
        if (s.Contains("didn't find section") || s.Contains("failed to create file system"))
            return "Tài khoản đám mây chưa được thiết lập hoặc đã bị gỡ.";
        if (s.Contains("ratelimit") || s.Contains("rate limit") || s.Contains("too many requests") || s.Contains("error 403") || s.Contains("error 429") || s.Contains("userRateLimitExceeded".ToLowerInvariant()))
            return "Đám mây đang giới hạn tốc độ tạm thời. Hãy thử lại sau vài phút.";
        if (s.Contains("duplicate"))
            return "Phát hiện tệp hoặc thư mục trùng tên trên đám mây.";
        if (s.Contains("access is denied") || s.Contains("permission denied") || s.Contains("used by another process"))
            return "Không đủ quyền truy cập hoặc tệp đang được ứng dụng khác mở.";
        if (s.Contains("lock file"))
            return "Cặp thư mục đang có một lượt đồng bộ khác chạy dở.";
        if (s.Contains("no such host") || s.Contains("timeout") || s.Contains("timed out") || s.Contains("connection") || s.Contains("eof"))
            return "Kết nối mạng bị gián đoạn hoặc đám mây phản hồi chậm.";
        if (s.Contains("quota") || s.Contains("storage"))
            return "Dung lượng đám mây đã đầy hoặc đạt giới hạn tạm thời.";
        if (s.Contains("error reading") || s.Contains("failed to list"))
            return "Không đọc trọn vẹn được danh sách tệp. Hãy kiểm tra lại kết nối mạng hoặc thư mục.";
        if (s.Contains("must run --resync") || s.Contains("cannot find prior path") || s.Contains("resync"))
            return "Cần chạy thiết lập ban đầu cho cặp đồng bộ hai chiều trước khi đồng bộ tự động.";
        return "Đồng bộ chưa hoàn tất. Hãy kiểm tra lại đường dẫn, kết nối mạng hoặc thử chạy lại.";
    }

    public async Task<SyncRunResult> RunJobProcessAsync(
        string engineExe,
        SyncJob job,
        SyncConfig config,
        bool dryRun,
        bool firstSetup,
        Action<Process>? onSpawn,
        Action<long, long, long, double, string>? onProgress,
        CancellationToken ct)
    {
        var args = BuildEngineArgs(job, config, dryRun, firstSetup);
        if (job.Mode == "two_way" && !dryRun)
        {
            CleanStaleJobLockFiles(Path.Combine(WorkDir, SanitizeSlug(job.Id)));
        }
        var sw = Stopwatch.StartNew();
        long transfers = 0, bytes = 0, deletes = 0, errors = 0;
        double speedMBs = 0;
        string currentFile = "";
        string rootErrorRaw = "";
        string lastErrorRaw = "";
        var recentActions = new List<FileAction>();
        var actionLock = new object();

        var psi = new ProcessStartInfo(engineExe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            return new SyncRunResult
            {
                Ok = false,
                DurationSec = 1,
                Errors = 1,
                Summary = FriendlyError(ex.Message),
            };
        }

        onSpawn?.Invoke(proc);

        void HandleLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var trimmed = line.Trim();
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                var statsUpdated = false;
                if (root.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
                {
                    if (stats.TryGetProperty("transfers", out var t)) transfers = t.GetInt64();
                    if (stats.TryGetProperty("bytes", out var b)) bytes = b.GetInt64();
                    if (stats.TryGetProperty("deletes", out var d)) deletes = d.GetInt64();
                    if (stats.TryGetProperty("errors", out var e)) errors = e.GetInt64();
                    if (stats.TryGetProperty("speed", out var sp)) speedMBs = sp.GetDouble() / (1024.0 * 1024.0);
                    if (stats.TryGetProperty("lastError", out var le) && le.ValueKind == JsonValueKind.String)
                    {
                        var errText = StripAnsi(le.GetString());
                        if (!string.IsNullOrWhiteSpace(errText))
                        {
                            lastErrorRaw = errText;
                            if (string.IsNullOrEmpty(rootErrorRaw) && !IsGenericBisyncWrapper(errText))
                            {
                                rootErrorRaw = errText;
                            }
                        }
                    }
                    statsUpdated = true;
                }
                if (root.TryGetProperty("level", out var lvl))
                {
                    var l = lvl.GetString() ?? "";
                    if (l is "error" or "critical" or "notice")
                    {
                        if (root.TryGetProperty("msg", out var m))
                        {
                            var msgText = StripAnsi(m.GetString());
                            var isNoticeFailure = l != "notice"
                                || msgText.Contains("failed to ", StringComparison.OrdinalIgnoreCase)
                                || msgText.Contains("prior lock file", StringComparison.OrdinalIgnoreCase);
                            if (isNoticeFailure && !string.IsNullOrWhiteSpace(msgText))
                            {
                                lastErrorRaw = msgText;
                                if (string.IsNullOrEmpty(rootErrorRaw) && !IsGenericBisyncWrapper(msgText))
                                {
                                    rootErrorRaw = msgText;
                                }
                            }
                        }
                    }
                }
                if (root.TryGetProperty("object", out var objProp) && root.TryGetProperty("msg", out var msgProp))
                {
                    var objName = objProp.GetString() ?? "";
                    var msg = (msgProp.GetString() ?? "").ToLowerInvariant();
                    if (!string.IsNullOrEmpty(objName))
                    {
                        currentFile = objName;
                        if (msg.Contains("copied") || msg.Contains("deleted") || msg.Contains("moved"))
                        {
                            lock (actionLock)
                            {
                                if (recentActions.Count < 40)
                                {
                                    recentActions.Add(new FileAction
                                    {
                                        File = objName,
                                        Action = msg.Contains("deleted") ? "Xóa" : msg.Contains("moved") ? "Di chuyển" : "Cập nhật",
                                    });
                                }
                            }
                        }
                        statsUpdated = true;
                    }
                }
                if (statsUpdated)
                {
                    onProgress?.Invoke(transfers, bytes, deletes, speedMBs, currentFile);
                }
            }
            catch
            {
                var low = trimmed.ToLowerInvariant();
                if (low.Contains("error") || low.Contains("failed"))
                {
                    lastErrorRaw = trimmed;
                    if (string.IsNullOrEmpty(rootErrorRaw) && !IsGenericBisyncWrapper(trimmed))
                    {
                        rootErrorRaw = trimmed;
                    }
                }
            }
        }

        var stdoutTask = ReadStreamLinesAsync(proc.StandardOutput, HandleLine);
        var stderrTask = ReadStreamLinesAsync(proc.StandardError, HandleLine);

        var canceled = false;
        using var reg = ct.Register(() =>
        {
            canceled = true;
            try { proc.Kill(entireProcessTree: true); } catch { }
        });

        await proc.WaitForExitAsync();
        await Task.WhenAll(stdoutTask, stderrTask);
        sw.Stop();

        var durationSec = Math.Max(1, (int)Math.Round(sw.Elapsed.TotalSeconds));
        if (canceled || ct.IsCancellationRequested)
        {
            return new SyncRunResult
            {
                Ok = false,
                Canceled = true,
                DurationSec = durationSec,
                Transfers = transfers,
                Bytes = bytes,
                Deletes = deletes,
                Errors = errors,
                Summary = "Đã dừng theo yêu cầu.",
                Actions = recentActions,
            };
        }

        var ok = proc.ExitCode == 0 && errors == 0;
        var summary = ok
            ? FormatCompactSummary(dryRun, transfers, bytes, deletes, durationSec)
            : FriendlyError(string.IsNullOrEmpty(rootErrorRaw) ? lastErrorRaw : rootErrorRaw);

        return new SyncRunResult
        {
            Ok = ok,
            Canceled = false,
            DurationSec = durationSec,
            Transfers = transfers,
            Bytes = bytes,
            Deletes = deletes,
            Errors = errors,
            Summary = summary,
            Actions = recentActions,
        };
    }

    private static string FormatDurationShort(int seconds)
    {
        if (seconds < 60) return $"{seconds}s";
        var mins = seconds / 60;
        var secs = seconds % 60;
        return secs > 0 ? $"{mins}p{secs:00}s" : $"{mins}p";
    }

    private static string FormatCompactSummary(bool dryRun, long transfers, long bytes, long deletes, int durationSec)
    {
        var dur = FormatDurationShort(durationSec);
        var parts = new List<string>();
        if (transfers > 0)
        {
            var mb = bytes / (1024.0 * 1024.0);
            parts.Add(mb >= 0.1 ? $"{transfers} tệp ({mb:0.0} MB)" : $"{transfers} tệp");
        }
        if (deletes > 0)
        {
            parts.Add($"xóa {deletes}");
        }
        var prefix = dryRun ? "Chạy thử: " : "";
        if (parts.Count == 0)
        {
            return $"{prefix}Đã đồng bộ · {dur}";
        }
        return $"{prefix}{string.Join(", ", parts)} · {dur}";
    }

    private static async Task ReadStreamLinesAsync(StreamReader reader, Action<string?> onLine)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                onLine(line);
            }
        }
        catch { }
    }

    public bool IsExternalLockActive()
    {
        try
        {
            if (!File.Exists(LockPath)) return false;
            var text = File.ReadAllText(LockPath).Trim();
            if (int.TryParse(text, out var pid) && pid > 0)
            {
                if (pid == Environment.ProcessId) return false;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    return !p.HasExited;
                }
                catch
                {
                    return false;
                }
            }
            var info = new FileInfo(LockPath);
            return DateTime.UtcNow - info.LastWriteTimeUtc < TimeSpan.FromHours(2);
        }
        catch
        {
            return false;
        }
    }

    public bool AcquireLock()
    {
        EnsureDataDirs();
        try
        {
            if (File.Exists(LockPath))
            {
                var text = File.ReadAllText(LockPath).Trim();
                if (int.TryParse(text, out var pid) && pid > 0)
                {
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        if (!p.HasExited) return false;
                    }
                    catch { }
                }
                else
                {
                    var info = new FileInfo(LockPath);
                    if (DateTime.UtcNow - info.LastWriteTimeUtc < TimeSpan.FromHours(2))
                    {
                        return false;
                    }
                }
                File.Delete(LockPath);
            }
            WriteAtomic(LockPath, Environment.ProcessId.ToString());
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void ReleaseLock()
    {
        try
        {
            if (File.Exists(LockPath)) File.Delete(LockPath);
        }
        catch { }
    }

    public void RemoveLegacyScheduledTask()
    {
        try
        {
            var psiDel = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psiDel.ArgumentList.Add("/Delete");
            psiDel.ArgumentList.Add("/TN");
            psiDel.ArgumentList.Add(SyncConstants.TaskName);
            psiDel.ArgumentList.Add("/F");
            using var p = Process.Start(psiDel);
            p?.WaitForExit(5000);
        }
        catch { }
    }

    public ScheduleStatus GetScheduleStatus()
    {
        return new ScheduleStatus { Registered = false };
    }

    public ScheduleStatus ApplyWindowsSchedule(ScheduleConfig schedule)
    {
        RemoveLegacyScheduledTask();
        var st = new ScheduleStatus { Registered = false };
        lock (_cacheLock) _cachedScheduleStatus = st;
        return st;
    }

    public bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SyncConstants.RunRegistryKey, false);
            var val = key?.GetValue(SyncConstants.RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public void SetAutoStart(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(SyncConstants.RunRegistryKey, true)
            ?? Registry.CurrentUser.CreateSubKey(SyncConstants.RunRegistryKey, true);
        if (enabled)
        {
            key.SetValue(SyncConstants.RunValueName, $"\"{ExecutablePath}\" --tray");
        }
        else
        {
            key.DeleteValue(SyncConstants.RunValueName, throwOnMissingValue: false);
        }
    }

    public static List<string> ListLocalDrives()
    {
        var list = new List<string>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady) list.Add(d.Name);
            }
            catch { }
        }
        return list;
    }

    public static string SuggestDefaultLocalFolder()
    {
        try
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var existing = Path.Combine(userProfile, "LocalSync");

            var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var dataDrive = DriveInfo.GetDrives()
                .Where(d =>
                {
                    try { return d.IsReady && d.DriveType == DriveType.Fixed && !string.Equals(d.Name, systemRoot, StringComparison.OrdinalIgnoreCase); }
                    catch { return false; }
                })
                .OrderByDescending(d => { try { return d.AvailableFreeSpace; } catch { return 0L; } })
                .FirstOrDefault();

            if (dataDrive is not null)
            {
                return Path.Combine(dataDrive.Name, "LocalSync");
            }
            return existing;
        }
        catch
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "LocalSync");
        }
    }

    public string GenerateNextAccountName(string provider = "drive")
    {
        var prefix = string.Equals(provider, "onedrive", StringComparison.OrdinalIgnoreCase) ? "onedrive" : "gdrive";
        var existing = ListAccounts()
            .Select(a => a.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i <= 99; i++)
        {
            var candidate = $"{prefix}-{i}";
            if (!existing.Contains(candidate)) return candidate;
        }
        return $"{prefix}-{Guid.NewGuid().ToString("N")[..4]}";
    }

    private static string RunQuickCapture(string fileName, IEnumerable<string> args, int timeoutMs)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("PROCESS_FAILED");
        var outText = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(timeoutMs);
        if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(outText))
        {
            throw new InvalidOperationException("PROCESS_NONZERO");
        }
        return outText;
    }
}
