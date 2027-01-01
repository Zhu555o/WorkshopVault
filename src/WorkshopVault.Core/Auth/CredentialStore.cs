using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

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
    private const int MaxBlobBytes = CredentialPayloadCodec.MaxBlobBytes;
    private readonly string _path = Path.GetFullPath(filePath);

    public string FilePath => _path;

    internal string LockPath => CredentialPayloadCodec.SiblingLockPathFor(_path);

    public bool HasSavedLogin() => Load() != null;

    public string? GetSavedAccountName() => Load()?.AccountName;

    public CredentialRecord? Load()
    {
        try { return LoadStrict(); }
        catch (WorkshopException) { return null; }
    }

    internal CredentialRecord? LoadStrict()
    {
        if (!OperatingSystem.IsWindows())
            throw new WorkshopException(WorkshopErrorKind.PlatformNotSupported, "Windows DPAPI is unavailable on this platform.");

        static WorkshopException ReadFailure() => new(WorkshopErrorKind.IoError,
            "Cannot read the saved Steam login. Check file access or explicitly forget the login before retrying.");

        try
        {
            using var stream = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = stream.Length;
            if (length is <= 0 or > MaxBlobBytes) throw ReadFailure();
            var blob = new byte[length];
            stream.ReadExactly(blob);
            var plaintext = ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
            try
            {
                var dto = JsonSerializer.Deserialize<StoredDto>(plaintext);
                if (string.IsNullOrWhiteSpace(dto?.AccountName) || string.IsNullOrWhiteSpace(dto.RefreshToken))
                    throw ReadFailure();
                return new CredentialRecord(dto.AccountName, dto.RefreshToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && IsConfirmedAbsent())
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            // Decryption and parser diagnostics can contain credential data.
            throw ReadFailure();
        }
    }

    private bool IsConfirmedAbsent()
    {
        // Windows also reports PATH_NOT_FOUND for a missing drive or a file in the
        // middle of the path. Only a missing suffix under a real directory is new.
        for (var path = _path; path != null; path = Path.GetDirectoryName(path))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }

            if (path == _path || (attributes & FileAttributes.Directory) == 0) return false;
            if ((attributes & FileAttributes.ReparsePoint) == 0) return Directory.Exists(path);

            // Directory.Exists can succeed on the junction itself. Follow it and verify the target.
            const uint readAttributes = 0x80;
            const uint backupSemantics = 0x02000000;
            using var target = CreateFileW(path, readAttributes, FileShare.ReadWrite | FileShare.Delete,
                0, FileMode.Open, backupSemantics, 0);
            return !target.IsInvalid && (File.GetAttributes(target) & FileAttributes.Directory) != 0;
        }
        return false;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, FileMode creation, uint flags, nint template);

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

        if (blob.Length > MaxBlobBytes)
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Protected credential exceeds 64 KiB.");

        var parentDir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);

        using var lockHandle = AcquireLock();
        if (checkExpectedPrevious && !Matches(LoadStrict(), expectedPrevious))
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
        try
        {
            // File.Exists hides access errors and File.Delete silently accepts missing paths.
            var attributes = File.GetAttributes(_path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new WorkshopException(WorkshopErrorKind.IoError, "The saved Steam login path is not a regular file.");
            File.Delete(_path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && IsConfirmedAbsent())
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.IoError, "Cannot remove the saved Steam login. Check file access.");
        }
    }

    public bool ForgetMatching(CredentialRecord expected)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var lockHandle = AcquireLock();
        if (!Matches(Load(), expected)) return false;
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
        if (!remember) return null;
        return () => Save(value, previous, checkExpectedPrevious: true);
    }

    private FileStream AcquireLock() => CredentialPayloadCodec.AcquireLock(LockPath)!;

    private static bool Matches(CredentialRecord? a, CredentialRecord? b) =>
        a?.AccountName == b?.AccountName && a?.RefreshToken == b?.RefreshToken;

    private sealed record StoredDto(string AccountName, string RefreshToken);
}
