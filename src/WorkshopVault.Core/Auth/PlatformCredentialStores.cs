using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WorkshopVault.Core.Auth;

public sealed record ProcessCommandResult(int ExitCode, string StandardOutput, string StandardError);

/// <summary>
/// Process execution seam used by OS-backed credential stores so tests can verify
/// argument lists, stdin payloads, escaping, and error handling without spawning real tools.
/// </summary>
public interface ISecretProcessRunner
{
    ProcessCommandResult Run(
        string fileName,
        IReadOnlyList<string> arguments,
        string? standardInput = null,
        TimeSpan? timeout = null);
}

/// <summary>
/// Executes external keyring tools directly via <see cref="ProcessStartInfo.ArgumentList"/>
/// with UTF-8 (no BOM) streams and no shell interpolation.
/// </summary>
public sealed class SystemProcessRunner : ISecretProcessRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    public static readonly SystemProcessRunner Instance = new();
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public ProcessCommandResult Run(
        string fileName,
        IReadOnlyList<string> arguments,
        string? standardInput = null,
        TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        var effectiveTimeout = timeout ?? DefaultTimeout;
        var timeoutMs = (int)Math.Clamp(effectiveTimeout.TotalMilliseconds, 100, int.MaxValue);
        using var timeoutCts = new CancellationTokenSource();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdinWriter = process.StandardInput;
        var stdinTask = Task.Run(() =>
        {
            try
            {
                if (standardInput != null)
                {
                    stdinWriter.Write(standardInput);
                    stdinWriter.Flush();
                }
            }
            catch (IOException)
            {
                // Process may exit early on error before draining stdin; still collect exit code & stderr.
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                try { stdinWriter.Close(); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        });

        var workTask = Task.WhenAll(stdinTask, stdoutTask, stderrTask, process.WaitForExitAsync());
        var delayTask = Task.Delay(timeoutMs, timeoutCts.Token);
        var completed = Task.WhenAny(workTask, delayTask).GetAwaiter().GetResult();
        if (completed != workTask)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            _ = workTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw new WorkshopException(
                WorkshopErrorKind.Timeout,
                $"Credential helper '{Path.GetFileName(fileName)}' timed out after {effectiveTimeout.TotalSeconds:0}s.");
        }

        timeoutCts.Cancel();
        workTask.GetAwaiter().GetResult();
        return new ProcessCommandResult(
            process.ExitCode,
            stdoutTask.GetAwaiter().GetResult(),
            stderrTask.GetAwaiter().GetResult());
    }
}

internal static class CredentialPayloadCodec
{
    public const int MaxBlobBytes = 65536;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static byte[] SerializeUtf8(CredentialRecord credentials)
    {
        var dto = new StoredDto(credentials.AccountName, credentials.RefreshToken);
        return JsonSerializer.SerializeToUtf8Bytes(dto);
    }

    public static string SerializeUtf8String(CredentialRecord credentials, out byte[] utf8Buffer)
    {
        utf8Buffer = SerializeUtf8(credentials);
        return Utf8NoBom.GetString(utf8Buffer);
    }

    public static CredentialRecord? DeserializeUtf8(byte[] utf8Bytes)
    {
        if (utf8Bytes.Length is <= 0 or > MaxBlobBytes) return null;
        try
        {
            var dto = JsonSerializer.Deserialize<StoredDto>(utf8Bytes);
            return dto is { AccountName.Length: > 0, RefreshToken.Length: > 0 }
                ? new CredentialRecord(dto.AccountName, dto.RefreshToken)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static CredentialRecord? DeserializeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var byteCount = Utf8NoBom.GetByteCount(text);
        if (byteCount is <= 0 or > MaxBlobBytes) return null;

        var buffer = new byte[byteCount];
        try
        {
            var written = Utf8NoBom.GetBytes(text, buffer);
            return DeserializeUtf8(written == buffer.Length ? buffer : buffer[..written]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    public static bool Matches(CredentialRecord? a, CredentialRecord? b) =>
        a?.AccountName == b?.AccountName && a?.RefreshToken == b?.RefreshToken;

    public static void Validate(CredentialRecord credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (string.IsNullOrWhiteSpace(credentials.AccountName) || string.IsNullOrWhiteSpace(credentials.RefreshToken))
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Account name and refresh token are required.");
    }

    public static string SanitizeToolError(string? stderr, CredentialRecord? secretToScrub = null, string? hexPayloadToScrub = null)
    {
        var text = (stderr ?? string.Empty).Trim();
        if (secretToScrub != null && !string.IsNullOrEmpty(secretToScrub.RefreshToken))
        {
            var token = secretToScrub.RefreshToken;
            text = text.Replace(token, "<redacted>", StringComparison.Ordinal);

            var jsonSerialized = JsonSerializer.Serialize(token);
            if (jsonSerialized.Length >= 2)
            {
                var jsonEscaped = jsonSerialized[1..^1];
                if (!string.IsNullOrEmpty(jsonEscaped) && !string.Equals(jsonEscaped, token, StringComparison.Ordinal))
                    text = text.Replace(jsonEscaped, "<redacted>", StringComparison.Ordinal);
            }

            var tokenBytes = Utf8NoBom.GetBytes(token);
            try
            {
                var tokenHex = Convert.ToHexString(tokenBytes);
                if (!string.IsNullOrEmpty(tokenHex))
                    text = text.Replace(tokenHex, "<redacted>", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(tokenBytes);
            }
        }
        if (!string.IsNullOrEmpty(hexPayloadToScrub))
            text = text.Replace(hexPayloadToScrub, "<redacted>", StringComparison.OrdinalIgnoreCase);

        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length > 300 ? text[..300] : text;
    }

    public static bool IsExecutableMissing(Exception ex) =>
        ex is FileNotFoundException ||
        ex is Win32Exception w32 && (w32.NativeErrorCode == 2 || w32.NativeErrorCode == 3);

    public static string? ResolveLockPath(string? lockPath) =>
        string.IsNullOrWhiteSpace(lockPath) ? null : Path.GetFullPath(lockPath);

    public static FileStream? AcquireLock(string? resolvedLockPath)
    {
        if (resolvedLockPath == null) return null;
        var lockDir = Path.GetDirectoryName(resolvedLockPath);
        if (!string.IsNullOrEmpty(lockDir)) Directory.CreateDirectory(lockDir);

        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        return new FileStream(resolvedLockPath, options);
    }

    public static string? SiblingLockPathFor(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(full) ?? Path.GetTempPath();
        var trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0 || string.Equals(dir, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
            return Path.Combine(dir, ".wv-login.lock");
        return trimmed + ".wv-login.lock";
    }

    private sealed record StoredDto(string AccountName, string RefreshToken);
}

/// <summary>
/// Linux freedesktop.org Secret Service credential store backed by <c>secret-tool</c> (libsecret).
/// Secrets are passed exclusively over UTF-8 (no BOM) stdin and never placed in command-line arguments.
/// Never falls back to plaintext files on disk when Secret Service is unavailable.
/// </summary>
public sealed class SecretServiceCredentialStore : ICredentialStore
{
    public const string DefaultExecutable = "secret-tool";
    public const string DefaultServiceName = "WorkshopVault";
    public const string DefaultAccountKey = "steam-login-v1";
    private const string ApplicationAttribute = "WorkshopVault";
    private const string ItemLabel = "WorkshopVault Steam Login";

    private readonly string _service;
    private readonly string _account;
    private readonly string _executable;
    private readonly string? _lockPath;
    private readonly ISecretProcessRunner _runner;
    private readonly TimeSpan _timeout;

    public SecretServiceCredentialStore(
        string service = DefaultServiceName,
        string account = DefaultAccountKey,
        string? lockPath = null,
        string executable = DefaultExecutable,
        ISecretProcessRunner? processRunner = null,
        TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        _service = service;
        _account = account;
        _executable = executable;
        _lockPath = CredentialPayloadCodec.ResolveLockPath(lockPath);
        _runner = processRunner ?? SystemProcessRunner.Instance;
        _timeout = timeout ?? SystemProcessRunner.DefaultTimeout;
    }

    public string ServiceName => _service;
    public string AccountKey => _account;
    public string? LockPath => _lockPath;

    public bool HasSavedLogin() => Load() != null;

    public string? GetSavedAccountName() => Load()?.AccountName;

    public bool CheckAvailability(out string? reason)
    {
        if (!OperatingSystem.IsLinux())
        {
            reason = "Secret Service credential storage is only used on Linux.";
            return false;
        }

        if (!ExecutableExistsOnPath(_executable))
        {
            reason = "The 'secret-tool' command was not found on PATH. Install libsecret-tools (or libsecret) to enable saved logins.";
            return false;
        }

        var dbusAddress = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var hasRuntimeBus = !string.IsNullOrWhiteSpace(runtimeDir) && File.Exists(Path.Combine(runtimeDir, "bus"));
        if (string.IsNullOrWhiteSpace(dbusAddress) && !hasRuntimeBus)
        {
            reason = "No D-Bus session bus was detected (DBUS_SESSION_BUS_ADDRESS is unset). Start a Secret Service daemon (e.g. gnome-keyring or KWallet) or omit --remember.";
            return false;
        }

        reason = null;
        return true;
    }

    public CredentialRecord? Load() => LoadUnlocked();

    private CredentialRecord? LoadUnlocked()
    {
        ProcessCommandResult result;
        try
        {
            result = _runner.Run(_executable, BuildLookupArguments(), standardInput: null, timeout: _timeout);
        }
        catch (Exception ex) when (ex is WorkshopException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (result.ExitCode != 0 || string.IsNullOrEmpty(result.StandardOutput))
            return null;

        var trimmed = TrimSingleTrailingNewline(result.StandardOutput);
        return CredentialPayloadCodec.DeserializeText(trimmed);
    }

    public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false)
    {
        CredentialPayloadCodec.Validate(credentials);

        byte[] utf8 = [];
        string payload;
        try
        {
            payload = CredentialPayloadCodec.SerializeUtf8String(credentials, out utf8);
        }
        finally
        {
            if (utf8.Length > 0) CryptographicOperations.ZeroMemory(utf8);
        }

        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        if (checkExpectedPrevious && !CredentialPayloadCodec.Matches(LoadUnlocked(), expectedPrevious))
        {
            throw new WorkshopException(
                WorkshopErrorKind.IoError,
                "Saved Steam login changed concurrently before the new credential could be written.");
        }

        ProcessCommandResult result;
        try
        {
            // Secret payload is written strictly to stdin; argv carries only non-secret lookup attributes.
            result = _runner.Run(_executable, BuildStoreArguments(), standardInput: payload, timeout: _timeout);
        }
        catch (Exception ex) when (CredentialPayloadCodec.IsExecutableMissing(ex))
        {
            throw new WorkshopException(
                WorkshopErrorKind.PlatformNotSupported,
                "Cannot save Steam login: 'secret-tool' is not installed or not on PATH. Install libsecret-tools and ensure a Secret Service daemon (gnome-keyring, KWallet, or KeePassXC) is running, or sign in without --remember.",
                ex);
        }
        catch (Win32Exception ex)
        {
            throw new WorkshopException(
                WorkshopErrorKind.PlatformNotSupported,
                $"Cannot save Steam login: failed to launch '{_executable}' ({ex.Message}). Sign in without --remember.",
                ex);
        }

        if (result.ExitCode != 0)
        {
            var detail = CredentialPayloadCodec.SanitizeToolError(result.StandardError, credentials);
            throw BuildSecretServiceException("save", result.ExitCode, detail);
        }
    }

    public bool Forget()
    {
        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        if (LoadUnlocked() == null) return false;
        return ClearLocked();
    }

    public bool ForgetMatching(CredentialRecord expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        if (!CredentialPayloadCodec.Matches(LoadUnlocked(), expected)) return false;
        return ClearLocked();
    }

    private bool ClearLocked()
    {
        ProcessCommandResult result;
        try
        {
            result = _runner.Run(_executable, BuildClearArguments(), standardInput: null, timeout: _timeout);
        }
        catch (Exception ex) when (CredentialPayloadCodec.IsExecutableMissing(ex))
        {
            return false;
        }
        catch (Win32Exception)
        {
            return false;
        }

        if (result.ExitCode != 0)
        {
            var detail = CredentialPayloadCodec.SanitizeToolError(result.StandardError);
            if (string.IsNullOrEmpty(detail)) return false;
            throw BuildSecretServiceException("remove", result.ExitCode, detail);
        }

        return true;
    }

    internal IReadOnlyList<string> BuildStoreArguments() =>
        ["store", $"--label={ItemLabel}", "application", ApplicationAttribute, "service", _service, "account", _account];

    internal IReadOnlyList<string> BuildLookupArguments() =>
        ["lookup", "application", ApplicationAttribute, "service", _service, "account", _account];

    internal IReadOnlyList<string> BuildClearArguments() =>
        ["clear", "application", ApplicationAttribute, "service", _service, "account", _account];

    private static WorkshopException BuildSecretServiceException(string action, int exitCode, string detail)
    {
        var lower = detail.ToLowerInvariant();
        var hint = lower.Contains("dbus") || lower.Contains("org.freedesktop.secrets") || lower.Contains("autolaunch") || lower.Contains("service")
            ? " Ensure a Secret Service daemon (gnome-keyring, KWallet, or KeePassXC) is running and DBUS_SESSION_BUS_ADDRESS is set, or sign in without --remember."
            : lower.Contains("locked") || lower.Contains("dismissed") || lower.Contains("cancel")
                ? " Unlock your desktop keyring and try again, or sign in without --remember."
                : " Ensure 'secret-tool' (libsecret) and a Secret Service daemon are available, or sign in without --remember.";

        var message = string.IsNullOrEmpty(detail)
            ? $"Cannot {action} Steam login in Linux Secret Service ('secret-tool' exited with code {exitCode}).{hint}"
            : $"Cannot {action} Steam login in Linux Secret Service ('secret-tool' exited with code {exitCode}: {detail}).{hint}";

        return new WorkshopException(WorkshopErrorKind.PlatformNotSupported, message);
    }

    private static string TrimSingleTrailingNewline(string value)
    {
        if (value.EndsWith("\r\n", StringComparison.Ordinal)) return value[..^2];
        if (value.EndsWith('\n')) return value[..^1];
        return value;
    }

    private static bool ExecutableExistsOnPath(string executable)
    {
        if (Path.IsPathRooted(executable))
            return File.Exists(executable);

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return false;

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir, executable)))
                    return true;
            }
            catch (Exception) { }
        }
        return false;
    }
}

/// <summary>
/// macOS Keychain credential store backed by <c>/usr/bin/security</c>.
/// Stores secrets via interactive stdin (<c>security -i</c>) with hex encoding (<c>-X</c>) so secret
/// bytes never appear in process command-line arguments and arbitrary UTF-8 payloads round-trip cleanly.
/// Never falls back to plaintext files on disk when Keychain is unavailable or locked.
/// </summary>
public sealed class MacKeychainCredentialStore : ICredentialStore
{
    public const string DefaultExecutable = "/usr/bin/security";
    public const string DefaultServiceName = "WorkshopVault";
    public const string DefaultAccountKey = "steam-login-v1";
    private const string ItemLabel = "WorkshopVault Steam Login";

    private readonly string _service;
    private readonly string _account;
    private readonly string _executable;
    private readonly string? _lockPath;
    private readonly ISecretProcessRunner _runner;
    private readonly TimeSpan _timeout;

    public MacKeychainCredentialStore(
        string service = DefaultServiceName,
        string account = DefaultAccountKey,
        string? lockPath = null,
        string executable = DefaultExecutable,
        ISecretProcessRunner? processRunner = null,
        TimeSpan? timeout = null)
    {
        ValidateIdentifier(service, nameof(service));
        ValidateIdentifier(account, nameof(account));
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        _service = service;
        _account = account;
        _executable = executable;
        _lockPath = CredentialPayloadCodec.ResolveLockPath(lockPath);
        _runner = processRunner ?? SystemProcessRunner.Instance;
        _timeout = timeout ?? SystemProcessRunner.DefaultTimeout;
    }

    public string ServiceName => _service;
    public string AccountKey => _account;
    public string? LockPath => _lockPath;

    public bool HasSavedLogin() => Load() != null;

    public string? GetSavedAccountName() => Load()?.AccountName;

    public bool CheckAvailability(out string? reason)
    {
        if (!OperatingSystem.IsMacOS())
        {
            reason = "macOS Keychain credential storage is only used on macOS.";
            return false;
        }

        if (!File.Exists(_executable))
        {
            reason = $"The macOS Keychain utility '{_executable}' was not found.";
            return false;
        }

        reason = null;
        return true;
    }

    public CredentialRecord? Load() => LoadUnlocked();

    private CredentialRecord? LoadUnlocked()
    {
        ProcessCommandResult result;
        try
        {
            result = _runner.Run(_executable, BuildFindArguments(), standardInput: null, timeout: _timeout);
        }
        catch (Exception ex) when (ex is WorkshopException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (result.ExitCode != 0 || string.IsNullOrEmpty(result.StandardOutput))
            return null;

        return DecodeKeychainOutput(result.StandardOutput);
    }

    public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false)
    {
        CredentialPayloadCodec.Validate(credentials);

        byte[] utf8 = CredentialPayloadCodec.SerializeUtf8(credentials);
        string hexPayload;
        try
        {
            if (utf8.Length > CredentialPayloadCodec.MaxBlobBytes)
                throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Credential payload exceeds maximum supported size.");
            hexPayload = Convert.ToHexString(utf8);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
        }

        var interactiveCommand = BuildInteractiveAddCommand(hexPayload);

        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        if (checkExpectedPrevious && !CredentialPayloadCodec.Matches(LoadUnlocked(), expectedPrevious))
        {
            throw new WorkshopException(
                WorkshopErrorKind.IoError,
                "Saved Steam login changed concurrently before the new credential could be written.");
        }

        ProcessCommandResult result;
        try
        {
            // Invoke `security -i` with the entire add-generic-password command (and hex secret) on stdin only.
            result = _runner.Run(_executable, ["-i"], standardInput: interactiveCommand, timeout: _timeout);
        }
        catch (Exception ex) when (CredentialPayloadCodec.IsExecutableMissing(ex))
        {
            throw new WorkshopException(
                WorkshopErrorKind.PlatformNotSupported,
                $"Cannot save Steam login: macOS Keychain utility '{_executable}' was not found. Sign in without --remember.",
                ex);
        }
        catch (Win32Exception ex)
        {
            throw new WorkshopException(
                WorkshopErrorKind.PlatformNotSupported,
                $"Cannot save Steam login: failed to launch '{_executable}' ({ex.Message}). Sign in without --remember.",
                ex);
        }

        // Apple's `security -i` can exit 0 even when an interactive command fails and writes to stderr.
        if (result.ExitCode != 0 || HasSecurityError(result.StandardError))
        {
            var detail = CredentialPayloadCodec.SanitizeToolError(result.StandardError, credentials, hexPayload);
            throw BuildKeychainException("save", result.ExitCode, detail);
        }
    }

    public bool Forget()
    {
        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        if (LoadUnlocked() == null) return false;
        return DeleteLocked();
    }

    public bool ForgetMatching(CredentialRecord expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        if (!CredentialPayloadCodec.Matches(LoadUnlocked(), expected)) return false;
        return DeleteLocked();
    }

    private bool DeleteLocked()
    {
        ProcessCommandResult result;
        try
        {
            result = _runner.Run(_executable, BuildDeleteArguments(), standardInput: null, timeout: _timeout);
        }
        catch (Exception ex) when (CredentialPayloadCodec.IsExecutableMissing(ex))
        {
            return false;
        }
        catch (Win32Exception)
        {
            return false;
        }

        if (result.ExitCode != 0)
        {
            var detail = CredentialPayloadCodec.SanitizeToolError(result.StandardError);
            if (IsItemNotFound(result.ExitCode, detail))
                return false;
            throw BuildKeychainException("remove", result.ExitCode, detail);
        }

        return true;
    }

    internal IReadOnlyList<string> BuildFindArguments() =>
        ["find-generic-password", "-s", _service, "-a", _account, "-w"];

    internal IReadOnlyList<string> BuildDeleteArguments() =>
        ["delete-generic-password", "-s", _service, "-a", _account];

    internal string BuildInteractiveAddCommand(string hexPayload) =>
        $"add-generic-password -U -s {QuoteInteractiveArg(_service)} -a {QuoteInteractiveArg(_account)} -l {QuoteInteractiveArg(ItemLabel)} -X {hexPayload}\n";

    internal static string QuoteInteractiveArg(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    internal static CredentialRecord? DecodeKeychainOutput(string rawStdout)
    {
        var trimmed = rawStdout.TrimEnd('\r', '\n');
        if (trimmed.Length == 0) return null;

        if (trimmed[0] == '{')
            return CredentialPayloadCodec.DeserializeText(trimmed);

        if (trimmed.Length % 2 != 0 || trimmed.Length > CredentialPayloadCodec.MaxBlobBytes * 2 || !IsHexString(trimmed))
            return null;

        byte[] decoded;
        try
        {
            decoded = Convert.FromHexString(trimmed);
        }
        catch (FormatException)
        {
            return null;
        }

        try
        {
            return CredentialPayloadCodec.DeserializeUtf8(decoded);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
        }
    }

    private static bool IsHexString(string value)
    {
        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch)) return false;
        }
        return true;
    }

    private static bool HasSecurityError(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return false;
        foreach (var rawLine in stderr.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line == "security>") continue;
            return true;
        }
        return false;
    }

    private static bool IsItemNotFound(int exitCode, string detail) =>
        exitCode == 44 || detail.Contains("could not be found", StringComparison.OrdinalIgnoreCase) ||
        detail.Contains("errSecItemNotFound", StringComparison.OrdinalIgnoreCase);

    private static WorkshopException BuildKeychainException(string action, int exitCode, string detail)
    {
        var lower = detail.ToLowerInvariant();
        var hint = lower.Contains("locked") || lower.Contains("interaction") || lower.Contains("user canceled") || lower.Contains("denied")
            ? " Unlock your login keychain (or run 'security unlock-keychain') and try again, or sign in without --remember."
            : " Ensure macOS Keychain is accessible and try again, or sign in without --remember.";

        var message = string.IsNullOrEmpty(detail)
            ? $"Cannot {action} Steam login in macOS Keychain ('security' exited with code {exitCode}).{hint}"
            : $"Cannot {action} Steam login in macOS Keychain ('security' exited with code {exitCode}: {detail}).{hint}";

        return new WorkshopException(WorkshopErrorKind.PlatformNotSupported, message);
    }

    private static void ValidateIdentifier(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        if (value.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException("Keychain identifiers cannot contain control newline or NUL characters.", paramName);
    }
}

/// <summary>
/// Safe fallback for unsupported operating systems: reads report no saved login so anonymous
/// commands keep working, while saving throws an explicit <see cref="WorkshopErrorKind.PlatformNotSupported"/> error.
/// </summary>
public sealed class UnsupportedCredentialStore(string reason) : ICredentialStore
{
    public string Reason { get; } = reason;

    public CredentialRecord? Load() => null;
    public bool HasSavedLogin() => false;
    public string? GetSavedAccountName() => null;
    public bool Forget() => false;
    public bool ForgetMatching(CredentialRecord expected) => false;

    public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false) =>
        throw new WorkshopException(WorkshopErrorKind.PlatformNotSupported, Reason);
}

/// <summary>Selects the native OS credential store for the current platform.</summary>
public static class CredentialStoreFactory
{
    public static string DefaultBackendName =>
        OperatingSystem.IsWindows() ? "Windows DPAPI"
        : OperatingSystem.IsLinux() ? "Linux Secret Service (secret-tool)"
        : OperatingSystem.IsMacOS() ? "macOS Keychain"
        : "Unsupported";

    public static ICredentialStore CreateDefault(WorkshopOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return CreateDefault(options.DataDirectory, options.CredentialFilePath);
    }

    public static ICredentialStore CreateDefault(string dataDir, string? credentialFilePath = null) =>
        CreateForPlatform(
            OperatingSystem.IsWindows(),
            OperatingSystem.IsLinux(),
            OperatingSystem.IsMacOS(),
            dataDir,
            credentialFilePath,
            processRunner: null);

    public static bool CheckDefaultBackendAvailability(string dataDir, out string? reason)
    {
        var store = CreateDefault(dataDir);
        switch (store)
        {
            case DpapiCredentialStore:
                reason = null;
                return true;
            case SecretServiceCredentialStore ss:
                return ss.CheckAvailability(out reason);
            case MacKeychainCredentialStore mk:
                return mk.CheckAvailability(out reason);
            case UnsupportedCredentialStore u:
                reason = u.Reason;
                return false;
            default:
                reason = null;
                return true;
        }
    }

    public static string BuildScopedAccountKey(string scopePath, bool caseInsensitive = false)
    {
        var normalized = Path.GetFullPath(scopePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (caseInsensitive) normalized = normalized.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "steam-login-v1-" + Convert.ToHexStringLower(hash)[..16];
    }

    internal static ICredentialStore CreateForPlatform(
        bool isWindows,
        bool isLinux,
        bool isMacOs,
        string dataDir,
        string? credentialFilePath = null,
        ISecretProcessRunner? processRunner = null)
    {
        var resolvedPath = !string.IsNullOrWhiteSpace(credentialFilePath)
            ? credentialFilePath
            : Path.Combine(dataDir, "accounts", "steam-login-v1.dpapi");

        if (isWindows)
            return new DpapiCredentialStore(resolvedPath);

        var lockPath = CredentialPayloadCodec.SiblingLockPathFor(resolvedPath);
        var accountKey = BuildScopedAccountKey(resolvedPath, caseInsensitive: false);

        if (isLinux)
        {
            return new SecretServiceCredentialStore(
                service: SecretServiceCredentialStore.DefaultServiceName,
                account: accountKey,
                lockPath: lockPath,
                processRunner: processRunner);
        }

        if (isMacOs)
        {
            return new MacKeychainCredentialStore(
                service: MacKeychainCredentialStore.DefaultServiceName,
                account: accountKey,
                lockPath: lockPath,
                processRunner: processRunner);
        }

        return new UnsupportedCredentialStore(
            "Saved Steam login storage is only supported on Windows (DPAPI), Linux (Secret Service via secret-tool), and macOS (Keychain). Sign in without --remember.");
    }
}
