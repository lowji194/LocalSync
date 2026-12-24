using System.Text.Json.Serialization;

namespace LocalSync.Core;

public static class SyncConstants
{
    public const string AppName = "LocalSync";
    public const string TaskName = "LocalSync-AutoSync";
    public const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunValueName = "LocalSync";
    public const string VirtualHost = "localsync.local";

    public static readonly string[] DefaultExcludes =
    [
        "node_modules/**",
        ".git/**",
        "target/**",
        "dist/**",
        "build/**",
        ".next/**",
        ".cache/**",
        "__pycache__/**",
        "*.tmp",
        "*.temp",
        "*.log",
        "~$*",
        "Thumbs.db",
        "desktop.ini",
        ".tmp.driveupload/**",
        ".tmp.drivedownload/**",
    ];

    public static readonly HashSet<string> ValidModes = new(StringComparer.Ordinal)
    {
        "two_way", "upload", "download", "copy_up", "copy_down"
    };

    public static string GetModeLabel(string? mode) => mode switch
    {
        "two_way" => "Đồng bộ hai chiều",
        "upload" => "Chỉ gửi lên đám mây",
        "download" => "Chỉ tải về máy tính",
        "copy_up" => "Sao chép lên đám mây",
        "copy_down" => "Sao chép về máy tính",
        _ => "Đồng bộ hai chiều",
    };
}

public sealed class SyncConfig
{
    [JsonPropertyName("schedule")]
    public ScheduleConfig Schedule { get; set; } = new();

    [JsonPropertyName("globalExcludes")]
    public List<string> GlobalExcludes { get; set; } = [.. SyncConstants.DefaultExcludes];

    [JsonPropertyName("bandwidthLimitMBs")]
    public double BandwidthLimitMBs { get; set; }

    [JsonPropertyName("paused")]
    public bool Paused { get; set; }

    [JsonPropertyName("watchLocalChanges")]
    public bool WatchLocalChanges { get; set; } = true;

    [JsonPropertyName("jobs")]
    public List<SyncJob> Jobs { get; set; } = [];
}

public sealed class ScheduleConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("intervalMinutes")]
    public int IntervalMinutes { get; set; } = 15;

    [JsonPropertyName("pauseOnMetered")]
    public bool PauseOnMetered { get; set; }

    [JsonPropertyName("runWhenClosed")]
    public bool RunWhenClosed { get; set; }
}

public sealed class SyncJob
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("localPath")]
    public string LocalPath { get; set; } = "";

    [JsonPropertyName("remoteName")]
    public string RemoteName { get; set; } = "";

    [JsonPropertyName("remotePath")]
    public string RemotePath { get; set; } = "";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "two_way";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("excludes")]
    public List<string> Excludes { get; set; } = [];

    [JsonPropertyName("initialized")]
    public bool Initialized { get; set; }

    [JsonPropertyName("lastRunAt")]
    public string? LastRunAt { get; set; }

    [JsonPropertyName("lastStatus")]
    public string LastStatus { get; set; } = "idle";

    [JsonPropertyName("lastSummary")]
    public string LastSummary { get; set; } = "";
}

public sealed class FileAction
{
    [JsonPropertyName("file")]
    public string File { get; set; } = "";

    [JsonPropertyName("action")]
    public string Action { get; set; } = "";
}

public sealed class HistoryEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("at")]
    public string At { get; set; } = "";

    [JsonPropertyName("jobId")]
    public string JobId { get; set; } = "";

    [JsonPropertyName("jobName")]
    public string JobName { get; set; } = "";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "two_way";

    [JsonPropertyName("dryRun")]
    public bool DryRun { get; set; }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("canceled")]
    public bool Canceled { get; set; }

    [JsonPropertyName("transfers")]
    public long Transfers { get; set; }

    [JsonPropertyName("bytes")]
    public long Bytes { get; set; }

    [JsonPropertyName("deletes")]
    public long Deletes { get; set; }

    [JsonPropertyName("durationSec")]
    public int DurationSec { get; set; }

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";

    [JsonPropertyName("actions")]
    public List<FileAction> Actions { get; set; } = [];
}

public sealed class EngineInfo
{
    [JsonPropertyName("ready")]
    public bool Ready { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("isPortable")]
    public bool IsPortable { get; set; }
}

public sealed class CloudAccount
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("type")]
    public string Type { get; set; } = "drive";

    [JsonPropertyName("hasCustomClientId")]
    public bool HasCustomClientId { get; set; }

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = "";

    [JsonPropertyName("email")]
    public string Email { get; set; } = "";

    [JsonPropertyName("usedBytes")]
    public long UsedBytes { get; set; }

    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; set; }
}

public sealed class CloudFolderEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";
}

public sealed class ScheduleStatus
{
    [JsonPropertyName("registered")]
    public bool Registered { get; set; }

    [JsonPropertyName("nextRun")]
    public string NextRun { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";
}

public sealed class ActiveRunInfo
{
    [JsonPropertyName("jobId")]
    public string JobId { get; set; } = "";

    [JsonPropertyName("jobName")]
    public string JobName { get; set; } = "";

    [JsonPropertyName("dryRun")]
    public bool DryRun { get; set; }

    [JsonPropertyName("startedAt")]
    public string StartedAt { get; set; } = "";

    [JsonPropertyName("transfers")]
    public long Transfers { get; set; }

    [JsonPropertyName("bytes")]
    public long Bytes { get; set; }

    [JsonPropertyName("deletes")]
    public long Deletes { get; set; }

    [JsonPropertyName("speedMBs")]
    public double SpeedMBs { get; set; }

    [JsonPropertyName("currentFile")]
    public string CurrentFile { get; set; } = "";

    [JsonPropertyName("queueTotal")]
    public int QueueTotal { get; set; }

    [JsonPropertyName("queueIndex")]
    public int QueueIndex { get; set; }
}

public sealed class SyncRunResult
{
    public bool Ok { get; set; }
    public bool Canceled { get; set; }
    public int DurationSec { get; set; }
    public long Transfers { get; set; }
    public long Bytes { get; set; }
    public long Deletes { get; set; }
    public long Errors { get; set; }
    public string Summary { get; set; } = "";
    public List<FileAction> Actions { get; set; } = [];
}

public sealed class AppStatusPayload
{
    [JsonPropertyName("engineReady")]
    public bool EngineReady { get; set; }

    [JsonPropertyName("engine")]
    public EngineInfo Engine { get; set; } = new();

    [JsonPropertyName("accounts")]
    public List<CloudAccount> Accounts { get; set; } = [];

    [JsonPropertyName("config")]
    public SyncConfig Config { get; set; } = new();

    [JsonPropertyName("scheduleStatus")]
    public ScheduleStatus ScheduleStatus { get; set; } = new();

    [JsonPropertyName("autoStart")]
    public bool AutoStart { get; set; }

    [JsonPropertyName("paused")]
    public bool Paused { get; set; }

    [JsonPropertyName("watchLocalChanges")]
    public bool WatchLocalChanges { get; set; } = true;

    [JsonPropertyName("hasError")]
    public bool HasError { get; set; }

    [JsonPropertyName("trayState")]
    public string TrayState { get; set; } = "idle";

    [JsonPropertyName("nextInAppRunAt")]
    public string? NextInAppRunAt { get; set; }

    [JsonPropertyName("suggestedFolder")]
    public string SuggestedFolder { get; set; } = "";

    [JsonPropertyName("loginPending")]
    public bool LoginPending { get; set; }

    [JsonPropertyName("loginAccountName")]
    public string LoginAccountName { get; set; } = "";

    [JsonPropertyName("loginProvider")]
    public string LoginProvider { get; set; } = "";

    [JsonPropertyName("hasDefaultGoogleClient")]
    public bool HasDefaultGoogleClient { get; set; }

    [JsonPropertyName("drives")]
    public List<string> Drives { get; set; } = [];

    [JsonPropertyName("activeRun")]
    public ActiveRunInfo? ActiveRun { get; set; }

    [JsonPropertyName("externalSyncActive")]
    public bool ExternalSyncActive { get; set; }
}
