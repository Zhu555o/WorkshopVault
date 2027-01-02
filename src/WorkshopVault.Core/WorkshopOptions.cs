namespace WorkshopVault.Core;

public sealed class WorkshopOptions
{
    public const ulong DefaultMaxTotalBytes = 64UL << 30; // 64 GiB
    public const int DefaultMaxFileCount = 500_000;
    public const uint DefaultMaxChunkBytes = 8_388_608; // 8 MiB
    public const int DefaultMaxHistoryEntries = 50_000; // 0 = unlimited
    public const int DefaultCdnParallelism = 24;
    public const int DefaultManifestCacheBytes = 8 << 20;
    public const int DefaultChunkCacheBytes = 32 << 20;
    public const int DefaultSharedChunkBudgetBytes = 32 << 20;

    /// <summary>
    /// Root directory for CM directory cache, history cache, and saved login metadata/lock files.
    /// Defaults to <c>%LOCALAPPDATA%\WorkshopVault</c> on Windows, <c>$XDG_DATA_HOME/WorkshopVault</c>
    /// (or <c>~/.local/share/WorkshopVault</c>) on Linux, and <c>~/Library/Application Support/WorkshopVault</c> on macOS.
    /// </summary>
    public string DataDirectory { get; init; } = GetDefaultDataDirectory();

    /// <summary>
    /// Optional explicit path for the DPAPI-protected credential file on Windows (also used to scope
    /// the credential key and sibling lock file on Linux/macOS).
    /// Defaults to <c>{DataDirectory}/accounts/steam-login-v1.dpapi</c>.
    /// </summary>
    public string? CredentialFilePath { get; init; }

    /// <summary>
    /// Optional HTTP/HTTPS proxy URL (e.g. <c>http://127.0.0.1:7890</c>).
    /// When null or empty, system proxy settings are used.
    /// </summary>
    public string? ProxyUrl { get; init; }

    /// <summary>Maximum allowed uncompressed bytes per manifest/download. Default: 64 GiB.</summary>
    public ulong MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;

    /// <summary>Maximum allowed file entries per manifest. Default: 500,000.</summary>
    public int MaxFileCount { get; init; } = DefaultMaxFileCount;

    /// <summary>Maximum allowed uncompressed bytes per depot chunk. Default: 8 MiB.</summary>
    public uint MaxChunkBytes { get; init; } = DefaultMaxChunkBytes;

    /// <summary>Maximum history entries fetched or cached per item. Set to 0 for unlimited. Default: 50,000.</summary>
    public int MaxHistoryEntries { get; init; } = DefaultMaxHistoryEntries;

    /// <summary>Optional cap on history index file size in bytes. Default: 256 MiB.</summary>
    public long MaxHistoryIndexBytes { get; init; } = 256L << 20;

    /// <summary>Maximum concurrent chunk transfers per batch. Clamped to [1, 64]. Default: 24.</summary>
    public int CdnParallelism { get; init; } = DefaultCdnParallelism;

    /// <summary>Session LRU cache budget for manifests (anonymous sessions only). Default: 8 MiB.</summary>
    public int ManifestCacheBytes { get; init; } = DefaultManifestCacheBytes;

    /// <summary>Session LRU cache budget for chunks (anonymous sessions only). Default: 32 MiB.</summary>
    public int ChunkCacheBytes { get; init; } = DefaultChunkCacheBytes;

    /// <summary>In-manifest duplicate-chunk memory budget. Default: 32 MiB.</summary>
    public long SharedChunkBudgetBytes { get; init; } = DefaultSharedChunkBudgetBytes;

    /// <summary>Freshness window for cached history indexes. Default: 15 minutes.</summary>
    public TimeSpan HistoryCacheTtl { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Freshness window for cached Steam CM server directory. Default: 2 hours.</summary>
    public TimeSpan DirectoryCacheTtl { get; init; } = TimeSpan.FromHours(2);

    /// <summary>Timeout for Steam CM connection and RPC operations. Default: 20 seconds.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Timeout for interactive login approval (QR or Steam Guard). Default: 120 seconds.</summary>
    public TimeSpan AuthTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>Timeout for individual HTTP directory discovery requests. Default: 5 seconds.</summary>
    public TimeSpan DirectoryRequestTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Friendly device name shown in Steam Guard during QR/credentials login.</summary>
    public string DeviceFriendlyName { get; init; } = "WorkshopVault";

    /// <summary>
    /// Optional game-specific requirement: require a non-empty About/About.xml file.
    /// False by default so WorkshopVault works with any Steam Workshop game.
    /// </summary>
    public bool RequireAboutXml { get; init; }

    /// <summary>
    /// Optional list of forbidden relative file or folder names (case-insensitive).
    /// Empty by default (no RimArcho-specific bans).
    /// </summary>
    public IReadOnlyList<string> ForbiddenNames { get; init; } = [];

    /// <summary>Default output folder naming template when a download request omits one.</summary>
    public string DefaultFolderTemplate { get; init; } = "{id}-{manifest}";

    /// <summary>Maximum number of changed paths returned by manifest comparisons when caller omits a cap.</summary>
    public int DefaultCompareMaxPaths { get; init; } = 1000;

    /// <summary>Maximum bytes per legacy UGC file_url download. Default: inherits <see cref="MaxTotalBytes"/>.</summary>
    public ulong? MaxLegacyFileBytes { get; init; }

    internal string CacheDirectory => Path.Combine(DataDirectory, "cache");
    internal string DirectoryCachePath => Path.Combine(CacheDirectory, "steam-cm-v1.bin");
    internal string HistoryCacheDirectory => Path.Combine(DataDirectory, "history");
    internal string ResolvedCredentialPath =>
        !string.IsNullOrWhiteSpace(CredentialFilePath)
            ? CredentialFilePath
            : Path.Combine(DataDirectory, "accounts", "steam-login-v1.dpapi");

    internal int EffectiveParallelism => Math.Clamp(CdnParallelism, 1, 64);

    private static Func<string?>? _androidDefaultDataDirectoryProvider;

    /// <summary>
    /// Registers a platform provider for the default Android data directory (for example,
    /// <c>Path.Combine(Context.FilesDir.AbsolutePath, "WorkshopVault")</c>). Pass <c>null</c> to clear.
    /// </summary>
    public static void RegisterAndroidDefaultDataDirectoryProvider(Func<string?>? provider) =>
        Volatile.Write(ref _androidDefaultDataDirectoryProvider, provider);

    public static string GetDefaultDataDirectory() =>
        ResolveDefaultDataDirectory(
            OperatingSystem.IsWindows(),
            OperatingSystem.IsLinux(),
            OperatingSystem.IsMacOS(),
            Environment.GetEnvironmentVariable,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.GetTempPath(),
            isAndroid: OperatingSystem.IsAndroid());

    internal static string ResolveDefaultDataDirectory(
        bool isWindows,
        bool isLinux,
        bool isMacOs,
        Func<string, string?> getEnv,
        string? localAppData,
        string? userProfile,
        string tempPath,
        bool isAndroid = false,
        Func<string?>? androidProvider = null)
    {
        if (isAndroid)
        {
            var effectiveProvider = androidProvider ?? Volatile.Read(ref _androidDefaultDataDirectoryProvider);
            var provided = effectiveProvider?.Invoke();
            if (!string.IsNullOrWhiteSpace(provided))
                return Path.GetFullPath(provided.Trim());

            if (!string.IsNullOrWhiteSpace(localAppData))
                return Path.Combine(localAppData.Trim(), "WorkshopVault");
            if (!string.IsNullOrWhiteSpace(userProfile))
                return Path.Combine(userProfile.Trim(), "WorkshopVault");
            if (!string.IsNullOrWhiteSpace(tempPath))
                return Path.Combine(tempPath.Trim(), "WorkshopVault");

            return Path.Combine(AppContext.BaseDirectory, "data");
        }

        string? baseDir = null;

        if (isLinux)
        {
            var xdg = getEnv("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg.Trim()))
                baseDir = xdg.Trim();
            else if (!string.IsNullOrWhiteSpace(localAppData))
                baseDir = localAppData;
            else if (!string.IsNullOrWhiteSpace(userProfile))
                baseDir = Path.Combine(userProfile, ".local", "share");
        }
        else if (isMacOs)
        {
            if (!string.IsNullOrWhiteSpace(localAppData))
                baseDir = localAppData;
            else if (!string.IsNullOrWhiteSpace(userProfile))
                baseDir = Path.Combine(userProfile, "Library", "Application Support");
        }
        else if (isWindows || !string.IsNullOrWhiteSpace(localAppData))
        {
            baseDir = localAppData;
        }

        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = tempPath;

        return Path.Combine(baseDir, "WorkshopVault");
    }
}
