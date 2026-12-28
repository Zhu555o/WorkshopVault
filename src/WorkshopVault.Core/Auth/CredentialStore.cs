using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace WorkshopVault.Core.Auth;

/// <summary>
/// Holds a Steam account name and refresh token in memory.
/// Overrides <see cref="ToString"/> so tokens never leak into logs or exceptions.
/// </summary>
public sealed class CredentialRecord(string accountName, string refreshToken)
{
    public string AccountName { get; } = accountName;
    public string RefreshToken { get; } = refreshToken;

    public override string ToString() => $"CredentialRecord(Account={AccountName}, Token=<redacted>)";
}

public interface ICredentialStore
{
    CredentialRecord? Load();
    bool HasSavedLogin();
    string? GetSavedAccountName();
    void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false);
    bool Forget();
    bool ForgetMatching(CredentialRecord expected);
}

/// <summary>
/// Windows DPAPI (<see cref="DataProtectionScope.CurrentUser"/>) credential store with sibling
/// exclusive file lock, atomic temp-file replacement, and zeroed plaintext serialization buffers.
/// </summary>
public sealed class DpapiCredentialStore(string filePath) : ICredentialStore
{
    private const int MaxBlobBytes = 65536;
    private readonly string _path = Path.GetFullPath(filePath);

    public string FilePath => _path;

    private string LockPath
    {
        get
        {
            var dir = Path.GetDirectoryName(_path) ?? Path.GetTempPath();
            var trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return trimmed + ".wv-login.lock";
        }
    }

    public bool HasSavedLogin() => Load() != null;

    public string? GetSavedAccountName() => Load()?.AccountName;

    public CredentialRecord? Load()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return LoadWindows();
    }

    [SupportedOSPlatform("windows")]
    private CredentialRecord? LoadWindows()
    {
        try
        {
            using var stream = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxBlobBytes) return null;
            var blob = new byte[stream.Length];
            stream.ReadExactly(blob);
            var plaintext = ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
            try
            {
                var dto = JsonSerializer.Deserialize<StoredDto>(plaintext);
                return dto is { AccountName.Length: > 0, RefreshToken.Length: > 0 }
                    ? new CredentialRecord(dto.AccountName, dto.RefreshToken)
                    : null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new WorkshopException(
                WorkshopErrorKind.PlatformNotSupported,
                "Saved Steam login storage currently requires Windows DPAPI.");
        }
        if (string.IsNullOrWhiteSpace(credentials.AccountName) || string.IsNullOrWhiteSpace(credentials.RefreshToken))
        {
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Account name and refresh token are required.");
        }
        SaveWindows(credentials, expectedPrevious, checkExpectedPrevious);
    }

    [SupportedOSPlatform("windows")]
    private void SaveWindows(CredentialRecord credentials, CredentialRecord? expectedPrevious, bool checkExpectedPrevious)
    {
        var dto = new StoredDto(credentials.AccountName, credentials.RefreshToken);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(dto);
        byte[] blob;
        try
        {
            blob = ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        var parentDir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);

        using var lockHandle = AcquireLock();
        if (checkExpectedPrevious && !Matches(LoadWindows(), expectedPrevious))
        {
            throw new WorkshopException(
                WorkshopErrorKind.IoError,
                "Saved Steam login changed concurrently before the new credential could be written.");
        }

        var tempPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tempPath, blob);
            File.Move(tempPath, _path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public bool Forget()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var lockHandle = AcquireLock();
        if (!File.Exists(_path)) return false;
        File.Delete(_path);
        return true;
    }

    public bool ForgetMatching(CredentialRecord expected)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var lockHandle = AcquireLock();
        if (!Matches(LoadWindows(), expected)) return false;
        if (!File.Exists(_path)) return false;
        File.Delete(_path);
        return true;
    }

    /// <summary>
    /// Creates a deferred save action captured before sign-in so an async QR/Guard flow
    /// cannot overwrite a newer login or explicit forget performed while waiting.
    /// </summary>
    internal Action? CreateDeferredSave(CredentialRecord value, bool remember, CredentialRecord? previous)
    {
        if (!remember || !OperatingSystem.IsWindows()) return null;
        return () => Save(value, previous, checkExpectedPrevious: true);
    }

    private FileStream AcquireLock()
    {
        var lockDir = Path.GetDirectoryName(LockPath);
        if (!string.IsNullOrEmpty(lockDir)) Directory.CreateDirectory(lockDir);
        return File.Open(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static bool Matches(CredentialRecord? a, CredentialRecord? b) =>
        a?.AccountName == b?.AccountName && a?.RefreshToken == b?.RefreshToken;

    private sealed record StoredDto(string AccountName, string RefreshToken);
}
