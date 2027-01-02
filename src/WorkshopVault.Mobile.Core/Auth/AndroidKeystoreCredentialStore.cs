using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;

namespace WorkshopVault.Mobile.Core.Auth;

/// <summary>
/// Platform cryptographic seam backed by Android Keystore (AES-256-GCM) in production
/// and testable with managed <see cref="AesGcm"/> in pure <c>net10.0</c> unit tests.
/// </summary>
public interface IAndroidKeystoreCipher
{
    bool IsAvailable(out string? reason);
    byte[] Encrypt(string keyAlias, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData);
    byte[] Decrypt(string keyAlias, ReadOnlySpan<byte> blob, ReadOnlySpan<byte> associatedData);
    bool DeleteKey(string keyAlias);
}

/// <summary>
/// Fail-closed credential store encrypting Steam login tokens via Android Keystore (AES-256-GCM)
/// with AAD binding, sibling exclusive file locking, CAS concurrency checks, symlink/reparse-point
/// rejection, atomic temp-file writes, and zeroed plaintext buffers.
/// </summary>
public sealed class AndroidKeystoreCredentialStore : IPlatformCredentialStore
{
    public const string DefaultBackendName = "Android Keystore (AES-256-GCM)";
    public const int MaxBlobBytes = 65536;

    private readonly string _path;
    private readonly IAndroidKeystoreCipher _cipher;
    private readonly string _serviceName;
    private readonly byte[] _associatedData;
    private readonly string _lockPath;

    public AndroidKeystoreCredentialStore(
        string filePath,
        IAndroidKeystoreCipher cipher,
        string serviceName = "WorkshopVault")
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Credential file path is required.", nameof(filePath));
        ArgumentNullException.ThrowIfNull(cipher);
        if (string.IsNullOrWhiteSpace(serviceName))
            throw new ArgumentException("Service name is required.", nameof(serviceName));

        _path = Path.GetFullPath(filePath);
        _cipher = cipher;
        _serviceName = serviceName.Trim();
        KeyAlias = BuildKeyAlias(_serviceName, _path);
        _associatedData = Encoding.UTF8.GetBytes($"{_serviceName}|{KeyAlias}");
        _lockPath = ResolveSiblingLockPath(_path);
    }

    public string BackendName => DefaultBackendName;
    public string FilePath => _path;
    public string KeyAlias { get; }
    internal string LockPath => _lockPath;

    public bool CheckAvailability(out string? reason) => _cipher.IsAvailable(out reason);

    public bool HasSavedLogin() => Load() != null;

    public string? GetSavedAccountName() => Load()?.AccountName;

    public CredentialRecord? Load()
    {
        try { return LoadStrict(); }
        catch (WorkshopException) { return null; }
    }

    public CredentialRecord? LoadStrict()
    {
        EnsureAvailable();

        try
        {
            var attributes = File.GetAttributes(_path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw ReadFailure();

            using var stream = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = stream.Length;
            if (length is <= 0 or > MaxBlobBytes)
                throw ReadFailure();

            var blob = new byte[length];
            stream.ReadExactly(blob);

            byte[] plaintext;
            try
            {
                plaintext = _cipher.Decrypt(KeyAlias, blob, _associatedData);
            }
            catch (WorkshopException ex) when (ex.Kind == WorkshopErrorKind.PlatformNotSupported)
            {
                throw;
            }
            catch (Exception)
            {
                // Never propagate raw cryptographic exception details or plaintext fragments.
                throw ReadFailure();
            }

            if (plaintext == null)
                throw ReadFailure();

            try
            {
                if (plaintext.Length is <= 0 or > MaxBlobBytes)
                    throw ReadFailure();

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
        catch (WorkshopException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && IsConfirmedAbsent())
        {
            return null;
        }
        catch (Exception)
        {
            // Never propagate parser or filesystem details that could leak credential metadata.
            throw ReadFailure();
        }
    }

    public void Save(
        CredentialRecord credentials,
        CredentialRecord? expectedPrevious = null,
        bool checkExpectedPrevious = false)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (string.IsNullOrWhiteSpace(credentials.AccountName) || string.IsNullOrWhiteSpace(credentials.RefreshToken))
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Account name and refresh token are required.");

        EnsureAvailable();

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(new StoredDto(credentials.AccountName, credentials.RefreshToken));
        try
        {
            if (plaintext.Length > MaxBlobBytes)
                throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Credential payload exceeds 64 KiB.");

            EnsureParentDirectorySafeForWrite();

            using var lockHandle = AcquireLock();

            RejectUnsafeExistingTarget();

            if (checkExpectedPrevious)
            {
                var current = LoadStrict();
                if (!Matches(current, expectedPrevious))
                {
                    throw new WorkshopException(
                        WorkshopErrorKind.IoError,
                        "Saved Steam login changed concurrently before the new credential could be written.");
                }
            }

            byte[] blob;
            try
            {
                blob = _cipher.Encrypt(KeyAlias, plaintext, _associatedData);
            }
            catch (WorkshopException ex) when (ex.Kind == WorkshopErrorKind.PlatformNotSupported)
            {
                throw;
            }
            catch (Exception)
            {
                throw new WorkshopException(
                    WorkshopErrorKind.IoError,
                    "Cannot protect the Steam login with Android Keystore.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }

            if (blob == null || blob.Length == 0)
                throw new WorkshopException(WorkshopErrorKind.IoError, "Android Keystore produced an empty credential payload.");
            if (blob.Length > MaxBlobBytes)
                throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Protected credential exceeds 64 KiB.");

            var tempPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                WriteAtomicTempFile(tempPath, blob);
                RejectUnsafeExistingTarget();
                File.Move(tempPath, _path, overwrite: true);
            }
            catch (WorkshopException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new WorkshopException(
                    WorkshopErrorKind.IoError,
                    "Cannot write the saved Steam login file. Check storage access.");
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public bool Forget()
    {
        var parentDir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
        {
            if (!IsConfirmedAbsent())
                throw new WorkshopException(WorkshopErrorKind.IoError, "Cannot remove the saved Steam login. Check file access.");
            return TryDeleteKeySafe();
        }

        using var lockHandle = AcquireLock();
        var fileDeleted = false;
        try
        {
            var attributes = File.GetAttributes(_path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new WorkshopException(WorkshopErrorKind.IoError, "The saved Steam login path is not a regular file.");

            File.Delete(_path);
            fileDeleted = true;
        }
        catch (WorkshopException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && IsConfirmedAbsent())
        {
            fileDeleted = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.IoError, "Cannot remove the saved Steam login. Check file access.");
        }

        var keyDeleted = TryDeleteKeySafe();
        return fileDeleted || keyDeleted;
    }

    public bool ForgetMatching(CredentialRecord expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        EnsureAvailable();

        var parentDir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
        {
            if (!IsConfirmedAbsent())
                throw ReadFailure();
            return false;
        }

        using var lockHandle = AcquireLock();
        var current = LoadStrict();
        if (current == null || !Matches(current, expected))
            return false;

        try
        {
            var attributes = File.GetAttributes(_path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new WorkshopException(WorkshopErrorKind.IoError, "The saved Steam login path is not a regular file.");

            File.Delete(_path);
        }
        catch (WorkshopException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && IsConfirmedAbsent())
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.IoError, "Cannot remove the saved Steam login. Check file access.");
        }

        TryDeleteKeySafe();
        return true;
    }

    private void EnsureAvailable()
    {
        if (!_cipher.IsAvailable(out var reason))
        {
            throw new WorkshopException(
                WorkshopErrorKind.PlatformNotSupported,
                string.IsNullOrWhiteSpace(reason)
                    ? "Android Keystore is unavailable on this device. Sign in without remembering credentials."
                    : reason);
        }
    }

    private bool TryDeleteKeySafe()
    {
        try
        {
            return _cipher.DeleteKey(KeyAlias);
        }
        catch (WorkshopException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new WorkshopException(
                WorkshopErrorKind.IoError,
                "Cannot remove the Android Keystore key for the saved Steam login.");
        }
    }

    private void EnsureParentDirectorySafeForWrite()
    {
        var parentDir = Path.GetDirectoryName(_path);
        if (string.IsNullOrEmpty(parentDir))
            return;

        if (!IsConfirmedAbsentOrExistingDirectory(parentDir))
            throw new WorkshopException(WorkshopErrorKind.IoError, "Cannot prepare the saved Steam login directory.");

        try
        {
            Directory.CreateDirectory(parentDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.IoError, "Cannot prepare the saved Steam login directory.");
        }
    }

    private void RejectUnsafeExistingTarget()
    {
        try
        {
            var attributes = File.GetAttributes(_path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new WorkshopException(WorkshopErrorKind.IoError, "The saved Steam login path is not a regular file.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Target file does not yet exist; safe to create.
        }
        catch (WorkshopException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.IoError, "Cannot inspect the saved Steam login path.");
        }
    }

    private static void WriteAtomicTempFile(string tempPath, byte[] blob)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using var stream = new FileStream(tempPath, options);
        stream.Write(blob, 0, blob.Length);
        stream.Flush(flushToDisk: true);
    }

    private FileStream AcquireLock()
    {
        var lockDir = Path.GetDirectoryName(_lockPath);
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        for (var retry = 0; ; retry++)
        {
            try
            {
                if (!string.IsNullOrEmpty(lockDir))
                    Directory.CreateDirectory(lockDir);
                return new FileStream(_lockPath, options);
            }
            catch (IOException ex) when (retry < 5 && (ex.HResult & 0xffff) is 32 or 33 or 11 or 35)
            {
                Thread.Sleep(10 << retry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new WorkshopException(WorkshopErrorKind.IoError, "Cannot acquire the saved login lock. Please retry.");
            }
        }
    }

    private bool IsConfirmedAbsent()
    {
        for (var current = _path; current != null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception)
            {
                return false;
            }

            // If _path itself exists (file, directory, or symlink), it is NOT absent.
            if (string.Equals(current, _path, StringComparison.Ordinal))
                return false;

            // A regular file occupying an ancestor directory path is an error, not absence.
            if ((attributes & FileAttributes.Directory) == 0)
                return false;

            if ((attributes & FileAttributes.ReparsePoint) == 0)
                return Directory.Exists(current);

            // Follow directory symlink/junction and confirm its final target is an existing directory.
            try
            {
                var target = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
                return target != null && Directory.Exists(target.FullName);
            }
            catch (Exception)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsConfirmedAbsentOrExistingDirectory(string directoryPath)
    {
        for (var current = directoryPath; current != null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception)
            {
                return false;
            }

            if ((attributes & FileAttributes.Directory) == 0)
                return false;

            if ((attributes & FileAttributes.ReparsePoint) == 0)
                return Directory.Exists(current);

            try
            {
                var target = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
                return target != null && Directory.Exists(target.FullName);
            }
            catch (Exception)
            {
                return false;
            }
        }

        return false;
    }

    private static string BuildKeyAlias(string serviceName, string fullPath)
    {
        var normalized = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(normalized))
            normalized = fullPath;

        var material = Encoding.UTF8.GetBytes($"{serviceName}\0{normalized}");
        var digest = SHA256.HashData(material);
        return "wv-login-v1-" + Convert.ToHexStringLower(digest)[..16];
    }

    private static string ResolveSiblingLockPath(string fullPath)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(dir))
            dir = Path.GetTempPath();
        return Path.Combine(dir, ".wv-login.lock");
    }

    private static WorkshopException ReadFailure() => new(
        WorkshopErrorKind.IoError,
        "Cannot read the saved Steam login. Check keystore access or explicitly forget the login before retrying.");

    private static bool Matches(CredentialRecord? a, CredentialRecord? b) =>
        a?.AccountName == b?.AccountName && a?.RefreshToken == b?.RefreshToken;

    private sealed record StoredDto(string AccountName, string RefreshToken);
}
