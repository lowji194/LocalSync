using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalSync.Core;

public sealed class AccountProfileCacheEntry
{
    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = "";

    [JsonPropertyName("email")]
    public string Email { get; set; } = "";

    [JsonPropertyName("usedBytes")]
    public long UsedBytes { get; set; }

    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; set; }

    [JsonPropertyName("fetchedAt")]
    public string FetchedAt { get; set; } = "";
}

public sealed class AccountProfileService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private readonly string _cachePath;
    private readonly object _lock = new();
    private Dictionary<string, AccountProfileCacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    public AccountProfileService(string dataDir)
    {
        _cachePath = Path.Combine(dataDir, "account-profiles.json");
        LoadFromDisk();
    }

    private void LoadFromDisk()
    {
        lock (_lock)
        {
            if (!File.Exists(_cachePath)) return;
            try
            {
                var raw = File.ReadAllText(_cachePath, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize<Dictionary<string, AccountProfileCacheEntry>>(raw, JsonOpts);
                if (parsed is not null)
                {
                    _cache = new Dictionary<string, AccountProfileCacheEntry>(parsed, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch { }
        }
    }

    private void SaveToDisk()
    {
        lock (_lock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_cachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = $"{_cachePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_cache, JsonOpts), new UTF8Encoding(false));
                File.Move(tmp, _cachePath, overwrite: true);
            }
            catch { }
        }
    }

    public AccountProfileCacheEntry? GetCached(string accountName)
    {
        lock (_lock)
        {
            return _cache.TryGetValue(accountName, out var entry) ? entry : null;
        }
    }

    public void Remove(string accountName)
    {
        lock (_lock)
        {
            if (_cache.Remove(accountName)) SaveToDisk();
        }
    }

    public async Task<bool> RefreshAllAsync(SyncEngine engine, bool forceRefresh = false)
    {
        var accounts = engine.ListAccounts();
        if (accounts.Count == 0) return false;

        var anyChanged = false;
        foreach (var acc in accounts)
        {
            var cached = GetCached(acc.Name);
            if (!forceRefresh && cached is not null && !string.IsNullOrEmpty(cached.Email))
            {
                if (DateTimeOffset.TryParse(cached.FetchedAt, out var dt) && DateTimeOffset.UtcNow - dt < TimeSpan.FromHours(6))
                {
                    continue;
                }
            }

            var updated = await FetchProfileSafeAsync(engine, acc.Name, acc.Type);
            if (updated is not null)
            {
                lock (_lock)
                {
                    _cache[acc.Name] = updated;
                }
                anyChanged = true;
            }
        }

        if (anyChanged) SaveToDisk();
        return anyChanged;
    }

    private static async Task<AccountProfileCacheEntry?> FetchProfileSafeAsync(SyncEngine engine, string accountName, string type)
    {
        var cleanType = (type ?? "").ToLowerInvariant();
        if (cleanType != "drive" && cleanType != "onedrive") return null;

        // First trigger lightweight token refresh via `rclone about --json` so we also get accurate quota bytes
        var (used, total) = await FetchQuotaViaEngineAsync(engine, accountName);

        // Read freshly refreshed access_token strictly in memory (never logged or returned)
        var accessToken = ReadAccessTokenInMemory(accountName);
        if (string.IsNullOrEmpty(accessToken))
        {
            return (used > 0 || total > 0)
                ? new AccountProfileCacheEntry { UsedBytes = used, TotalBytes = total, FetchedAt = DateTimeOffset.UtcNow.ToString("o") }
                : null;
        }

        var entry = new AccountProfileCacheEntry
        {
            UsedBytes = used,
            TotalBytes = total,
            FetchedAt = DateTimeOffset.UtcNow.ToString("o"),
        };

        try
        {
            if (cleanType == "drive")
            {
                using var req = new HttpRequestMessage(HttpMethod.Get,
                    "https://www.googleapis.com/drive/v3/about?fields=user(displayName,emailAddress),storageQuota(limit,usage)");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var resp = await Http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    if (doc.RootElement.TryGetProperty("user", out var user))
                    {
                        if (user.TryGetProperty("displayName", out var dn)) entry.DisplayName = dn.GetString() ?? "";
                        if (user.TryGetProperty("emailAddress", out var em)) entry.Email = em.GetString() ?? "";
                    }
                    if (doc.RootElement.TryGetProperty("storageQuota", out var q))
                    {
                        if (q.TryGetProperty("usage", out var u) && long.TryParse(u.GetString(), out var uv)) entry.UsedBytes = uv;
                        if (q.TryGetProperty("limit", out var l) && long.TryParse(l.GetString(), out var lv)) entry.TotalBytes = lv;
                    }
                }
            }
            else if (cleanType == "onedrive")
            {
                using var req = new HttpRequestMessage(HttpMethod.Get,
                    "https://graph.microsoft.com/v1.0/me/drive?$select=owner,quota");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var resp = await Http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    if (doc.RootElement.TryGetProperty("owner", out var owner)
                        && owner.TryGetProperty("user", out var u))
                    {
                        if (u.TryGetProperty("displayName", out var dn)) entry.DisplayName = dn.GetString() ?? "";
                        if (u.TryGetProperty("email", out var em)) entry.Email = em.GetString() ?? "";
                    }
                    if (doc.RootElement.TryGetProperty("quota", out var q))
                    {
                        if (q.TryGetProperty("used", out var uVal) && uVal.TryGetInt64(out var uv)) entry.UsedBytes = uv;
                        if (q.TryGetProperty("total", out var tVal) && tVal.TryGetInt64(out var tv)) entry.TotalBytes = tv;
                    }
                }

                // Fallback to /me for Microsoft accounts where drive.owner omits email
                if (string.IsNullOrEmpty(entry.Email) || string.IsNullOrEmpty(entry.DisplayName))
                {
                    using var reqMe = new HttpRequestMessage(HttpMethod.Get,
                        "https://graph.microsoft.com/v1.0/me?$select=displayName,userPrincipalName,mail");
                    reqMe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                    using var respMe = await Http.SendAsync(reqMe);
                    if (respMe.IsSuccessStatusCode)
                    {
                        using var docMe = JsonDocument.Parse(await respMe.Content.ReadAsStringAsync());
                        if (string.IsNullOrEmpty(entry.DisplayName) && docMe.RootElement.TryGetProperty("displayName", out var dn))
                            entry.DisplayName = dn.GetString() ?? "";
                        if (string.IsNullOrEmpty(entry.Email))
                        {
                            if (docMe.RootElement.TryGetProperty("mail", out var m) && !string.IsNullOrWhiteSpace(m.GetString()))
                                entry.Email = m.GetString()!;
                            else if (docMe.RootElement.TryGetProperty("userPrincipalName", out var upn) && !string.IsNullOrWhiteSpace(upn.GetString()))
                                entry.Email = upn.GetString()!;
                        }
                    }
                }
            }
        }
        catch { }

        return (!string.IsNullOrEmpty(entry.Email) || !string.IsNullOrEmpty(entry.DisplayName) || entry.TotalBytes > 0)
            ? entry
            : null;
    }

    private static async Task<(long used, long total)> FetchQuotaViaEngineAsync(SyncEngine engine, string accountName)
    {
        var exe = engine.FindEnginePath();
        if (string.IsNullOrEmpty(exe)) return (0, 0);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("about");
            psi.ArgumentList.Add($"{accountName}:");
            psi.ArgumentList.Add("--json");

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return (0, 0);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var stdout = await proc.StandardOutput.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return (0, 0);

            using var doc = JsonDocument.Parse(stdout);
            var used = doc.RootElement.TryGetProperty("used", out var u) && u.TryGetInt64(out var uv) ? uv : 0;
            var total = doc.RootElement.TryGetProperty("total", out var t) && t.TryGetInt64(out var tv) ? tv : 0;
            return (used, total);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static string ReadAccessTokenInMemory(string accountName)
    {
        var envConf = Environment.GetEnvironmentVariable("RCLONE_CONFIG");
        var confPath = !string.IsNullOrWhiteSpace(envConf)
            ? envConf.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "rclone", "rclone.conf");
        if (!File.Exists(confPath)) return "";

        try
        {
            var current = "";
            foreach (var rawLine in File.ReadLines(confPath))
            {
                var line = rawLine.Trim();
                if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
                {
                    current = line[1..^1].Trim();
                    continue;
                }
                if (!string.Equals(current, accountName, StringComparison.OrdinalIgnoreCase)) continue;
                if (line.StartsWith("token", StringComparison.OrdinalIgnoreCase))
                {
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var json = line[(eq + 1)..].Trim();
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("access_token", out var at))
                    {
                        return at.GetString() ?? "";
                    }
                }
            }
        }
        catch { }
        return "";
    }
}
