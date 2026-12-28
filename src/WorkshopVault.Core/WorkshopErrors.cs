namespace WorkshopVault.Core;

public enum WorkshopErrorKind
{
    Unknown = 0,
    NotFound,
    AccessDenied,
    RequiresLogin,
    GameNotOwned,
    PurgedOrUnavailableManifest,
    RateLimited,
    LegacyNoUrl,
    IntegrityFailed,
    InvalidArgument,
    InvalidManifest,
    AuthFailed,
    AuthExpired,
    AuthCancelled,
    NetworkError,
    Timeout,
    Cancelled,
    IoError,
    PlatformNotSupported
}

/// <summary>
/// Typed error surfaced by WorkshopVault.Core without leaking secrets, refresh tokens,
/// or authenticated CDN URLs in exception messages.
/// </summary>
public sealed class WorkshopException : Exception
{
    public WorkshopErrorKind Kind { get; }
    public int? SteamResultCode { get; }
    public ulong? PublishedFileId { get; }
    public ulong? ManifestId { get; }
    public uint? AppId { get; }

    public WorkshopException(
        WorkshopErrorKind kind,
        string message,
        Exception? innerException = null,
        int? steamResultCode = null,
        ulong? publishedFileId = null,
        ulong? manifestId = null,
        uint? appId = null)
        : base(SanitizeMessage(message), innerException)
    {
        Kind = kind;
        SteamResultCode = steamResultCode;
        PublishedFileId = publishedFileId;
        ManifestId = manifestId;
        AppId = appId;
    }

    public static WorkshopException FromSteamResult(
        SteamKit2.EResult result,
        string operation,
        ulong? publishedFileId = null,
        ulong? manifestId = null,
        uint? appId = null,
        bool isAnonymous = false)
    {
        var code = (int)result;
        return result switch
        {
            SteamKit2.EResult.FileNotFound => new(
                WorkshopErrorKind.NotFound,
                $"{operation}: Steam reported the item or manifest was not found (EResult.FileNotFound).",
                steamResultCode: code, publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            SteamKit2.EResult.AccessDenied or SteamKit2.EResult.InsufficientPrivilege => new(
                isAnonymous ? WorkshopErrorKind.RequiresLogin : WorkshopErrorKind.AccessDenied,
                isAnonymous
                    ? $"{operation}: Steam denied anonymous access. Sign in with a Steam account that owns the game or can view this item."
                    : $"{operation}: Steam denied access to this item or depot (EResult.{result}). Confirm your account owns the app and can view the item.",
                steamResultCode: code, publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            SteamKit2.EResult.AccountLogonDenied or SteamKit2.EResult.AccountLoginDeniedNeedTwoFactor => new(
                WorkshopErrorKind.AuthFailed,
                $"{operation}: Steam Guard verification is required (EResult.{result}).",
                steamResultCode: code, publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            SteamKit2.EResult.Expired or SteamKit2.EResult.Revoked => new(
                WorkshopErrorKind.AuthExpired,
                $"{operation}: Saved Steam session expired or was revoked (EResult.{result}). Sign in again.",
                steamResultCode: code, publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            SteamKit2.EResult.InvalidPassword => new(
                WorkshopErrorKind.AuthFailed,
                $"{operation}: Steam rejected the password or saved credential (EResult.InvalidPassword).",
                steamResultCode: code, publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            SteamKit2.EResult.RateLimitExceeded or SteamKit2.EResult.LimitExceeded => new(
                WorkshopErrorKind.RateLimited,
                $"{operation}: Steam rate-limited the request (EResult.{result}). Wait a moment and retry.",
                steamResultCode: code, publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            SteamKit2.EResult.Timeout => new(
                WorkshopErrorKind.Timeout,
                $"{operation}: Steam timed out while processing the request (EResult.Timeout).",
                steamResultCode: code, publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            SteamKit2.EResult.NoConnection or SteamKit2.EResult.ServiceUnavailable or SteamKit2.EResult.Busy => new(
                WorkshopErrorKind.NetworkError,
                $"{operation}: Steam service is currently unavailable (EResult.{result}).",
                steamResultCode: code, publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            _ => new(
                WorkshopErrorKind.Unknown,
                $"{operation}: Steam returned EResult.{result} ({code}).",
                steamResultCode: code, publishedFileId: publishedFileId, manifestId: manifestId, appId: appId)
        };
    }

    public static WorkshopException FromHttpStatus(
        System.Net.HttpStatusCode statusCode,
        string operation,
        ulong? publishedFileId = null,
        ulong? manifestId = null,
        uint? appId = null,
        bool isAnonymous = false)
    {
        var code = (int)statusCode;
        return statusCode switch
        {
            System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone => new(
                manifestId.HasValue ? WorkshopErrorKind.PurgedOrUnavailableManifest : WorkshopErrorKind.NotFound,
                manifestId.HasValue
                    ? $"{operation}: Manifest {manifestId} returned HTTP {code} and may have been purged or retired by Steam."
                    : $"{operation}: Remote resource returned HTTP {code} (not found).",
                publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            System.Net.HttpStatusCode.Unauthorized => new(
                isAnonymous ? WorkshopErrorKind.RequiresLogin : WorkshopErrorKind.AccessDenied,
                $"{operation}: Remote endpoint rejected credentials (HTTP 401).",
                publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            System.Net.HttpStatusCode.Forbidden => new(
                manifestId.HasValue ? WorkshopErrorKind.AccessDenied : WorkshopErrorKind.AccessDenied,
                $"{operation}: Remote CDN refused access (HTTP 403).",
                publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            System.Net.HttpStatusCode.TooManyRequests => new(
                WorkshopErrorKind.RateLimited,
                $"{operation}: Remote endpoint rate-limited the request (HTTP 429). Retry shortly.",
                publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.GatewayTimeout => new(
                WorkshopErrorKind.Timeout,
                $"{operation}: Remote endpoint timed out (HTTP {code}).",
                publishedFileId: publishedFileId, manifestId: manifestId, appId: appId),
            _ => new(
                WorkshopErrorKind.NetworkError,
                $"{operation}: Remote request failed with HTTP {code}.",
                publishedFileId: publishedFileId, manifestId: manifestId, appId: appId)
        };
    }

    internal static string SanitizeMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "An unknown Workshop error occurred.";
        // Strip query strings from any accidentally embedded URLs so tokens never leak.
        var sanitized = System.Text.RegularExpressions.Regex.Replace(
            message,
            @"(https?://[^\s\?]+)\?[^\s""']+",
            "$1?[redacted]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return sanitized.Length > 1024 ? sanitized[..1024] : sanitized;
    }
}
