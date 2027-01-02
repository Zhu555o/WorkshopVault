using System.Text.Json;
using System.Text.Json.Serialization;
using WorkshopVault.Core;

namespace WorkshopVault.App.Settings;

/// <summary>
/// Preferences live in settings.json under the default WorkshopVault data directory.
/// The parent is %LOCALAPPDATA% on Windows, $XDG_DATA_HOME (default ~/.local/share)
/// on Linux or ~/Library/Application Support on macOS. --data-dir leaves this path unchanged.
/// </summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;
    public const string DefaultTemplate = "{id}-{manifest}-{date}";
    public const int MinConcurrency = 1;
    public const int MaxConcurrency = 8;

    public static readonly IReadOnlyList<string> TemplatePresets =
    [
        "{id}-{manifest}-{date}",
        "{id}-{manifest}",
        "{appid}/{id}-{title}-{manifest}",
        "{title}-{date}-{manifest}",
        "{id}/{date}-{manifest}",
        "{appid}/{id}/{manifest}"
    ];

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string OutputDirectory { get; set; } = GetDefaultOutputDirectory();
    public string FolderTemplate { get; set; } = DefaultTemplate;
    public int ConcurrentDownloads { get; set; } = 2;
    public double MaxDownloadGb { get; set; } = WorkshopOptions.DefaultMaxTotalBytes / (double)(1L << 30);
    public int MaxFileCount { get; set; } = WorkshopOptions.DefaultMaxFileCount;
    public string? ProxyUrl { get; set; }
    public string? BasisDirectory { get; set; }
    public bool WriteMetadataSidecar { get; set; } = true;
    public bool PreserveTimestamps { get; set; } = true;
    public bool AutoLoginWithSavedAccount { get; set; } = true;
    public string? DataDirectory { get; set; }
    public List<string> RecentQueries { get; set; } = [];

    public static string GetDefaultOutputDirectory()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile)) profile = Path.GetTempPath();
        return Path.Combine(profile, "Downloads", "WorkshopVault");
    }

    public AppSettings Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        OutputDirectory = OutputDirectory,
        FolderTemplate = FolderTemplate,
        ConcurrentDownloads = ConcurrentDownloads,
        MaxDownloadGb = MaxDownloadGb,
        MaxFileCount = MaxFileCount,
        ProxyUrl = ProxyUrl,
        BasisDirectory = BasisDirectory,
        WriteMetadataSidecar = WriteMetadataSidecar,
        PreserveTimestamps = PreserveTimestamps,
        AutoLoginWithSavedAccount = AutoLoginWithSavedAccount,
        DataDirectory = DataDirectory,
        RecentQueries = [.. RecentQueries]
    };

    /// <summary>Clamps out-of-range values and fills blanks with defaults. Returns this instance.</summary>
    public AppSettings Normalize()
    {
        SchemaVersion = CurrentSchemaVersion;
        if (string.IsNullOrWhiteSpace(OutputDirectory)) OutputDirectory = GetDefaultOutputDirectory();
        OutputDirectory = OutputDirectory.Trim();
        if (string.IsNullOrWhiteSpace(FolderTemplate)) FolderTemplate = DefaultTemplate;
        FolderTemplate = FolderTemplate.Trim();
        ConcurrentDownloads = Math.Clamp(ConcurrentDownloads, MinConcurrency, MaxConcurrency);
        if (double.IsNaN(MaxDownloadGb) || double.IsInfinity(MaxDownloadGb) || MaxDownloadGb <= 0)
            MaxDownloadGb = WorkshopOptions.DefaultMaxTotalBytes / (double)(1L << 30);
        MaxDownloadGb = Math.Clamp(MaxDownloadGb, 0.01, 4096);
        if (MaxFileCount <= 0) MaxFileCount = WorkshopOptions.DefaultMaxFileCount;
        MaxFileCount = Math.Clamp(MaxFileCount, 1, 10_000_000);
        ProxyUrl = string.IsNullOrWhiteSpace(ProxyUrl) ? null : ProxyUrl.Trim();
        if (ProxyUrl != null && ValidateProxy(ProxyUrl) != null)
            ProxyUrl = null;
        BasisDirectory = string.IsNullOrWhiteSpace(BasisDirectory) ? null : BasisDirectory.Trim();
        DataDirectory = string.IsNullOrWhiteSpace(DataDirectory) ? null : DataDirectory.Trim();
        RecentQueries ??= [];
        RecentQueries = RecentQueries
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Select(q => q.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();
        return this;
    }

    public void PushRecentQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return;
        var q = query.Trim();
        RecentQueries.RemoveAll(x => string.Equals(x, q, StringComparison.OrdinalIgnoreCase));
        RecentQueries.Insert(0, q);
        if (RecentQueries.Count > 20) RecentQueries.RemoveRange(20, RecentQueries.Count - 20);
    }

    /// <summary>Validates a proxy URL; returns null when valid (or empty) or a user-facing error.</summary>
    public static string? ValidateProxy(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy)) return null;
        if (!Uri.TryCreate(proxy.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "socks5" or "socks4" or "socks4a") ||
            string.IsNullOrEmpty(uri.Host))
            return "代理地址无效，示例：http://127.0.0.1:7890";
        return null;
    }

    public ulong MaxTotalBytes => (ulong)Math.Max(1, Math.Round(MaxDownloadGb * (1L << 30)));

    public WorkshopOptions ToWorkshopOptions() => new()
    {
        DataDirectory = string.IsNullOrWhiteSpace(DataDirectory) ? WorkshopOptions.GetDefaultDataDirectory() : DataDirectory!,
        ProxyUrl = ProxyUrl,
        MaxTotalBytes = MaxTotalBytes,
        MaxFileCount = MaxFileCount,
        DefaultFolderTemplate = string.IsNullOrWhiteSpace(FolderTemplate) ? DefaultTemplate : FolderTemplate
    };
}

/// <summary>Loads and atomically saves <see cref="AppSettings"/> as indented JSON.</summary>
public sealed class SettingsStore
{
    public const string FileName = "settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    public SettingsStore(string? path = null)
    {
        FilePath = string.IsNullOrWhiteSpace(path) ? DefaultPath : Path.GetFullPath(path);
    }

    public string FilePath { get; }

    public static string DefaultPath => Path.Combine(WorkshopOptions.GetDefaultDataDirectory(), FileName);

    /// <summary>Last load problem (corrupt JSON, IO error), or null when the file loaded cleanly or was absent.</summary>
    public string? LastError { get; private set; }

    public AppSettings Load()
    {
        LastError = null;
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings().Normalize();
            var bytes = File.ReadAllBytes(FilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(bytes, JsonOptions);
            return (settings ?? new AppSettings()).Normalize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            LastError = ex.Message;
            return new AppSettings().Normalize();
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = settings.Clone().Normalize();
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
