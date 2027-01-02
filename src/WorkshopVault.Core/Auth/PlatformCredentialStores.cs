using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WorkshopVault.Core.Auth;

public sealed record ProcessCommandResult(int ExitCode, string StandardOutput, string StandardError,
    bool StandardOutputTruncated = false, bool StandardErrorTruncated = false, bool StandardOutputInvalidUtf8 = false)
{
    internal bool HasCleanStandardError => !StandardErrorTruncated && string.IsNullOrEmpty(StandardError);
    internal bool IsTruncated => StandardOutputTruncated || StandardErrorTruncated;
}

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

// Tests can supply a complete helper environment on another OS. A custom
// process runner alone never disables the native availability checks.
internal interface ISecretHelperEnvironment
{
    bool CheckAvailability(out string? reason);
}

/// <summary>
/// Executes external keyring tools directly via <see cref="ProcessStartInfo.ArgumentList"/>
/// with UTF-8 (no BOM) streams and no shell interpolation.
/// </summary>
public sealed class SystemProcessRunner : ISecretProcessRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);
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
        var timeoutMs = effectiveTimeout == Timeout.InfiniteTimeSpan
            ? Timeout.Infinite
            : (int)Math.Clamp(effectiveTimeout.TotalMilliseconds, 100, int.MaxValue);
        var stdout = process.StandardOutput;
        var stderr = process.StandardError;
        var stdoutTask = ReadBoundedAsync(stdout.BaseStream);
        var stderrTask = ReadBoundedAsync(stderr.BaseStream);
        var stdinWriter = process.StandardInput;
        var stdinPipe = stdinWriter.BaseStream;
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
                try { stdinWriter.Dispose(); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        });

        var workTask = Task.WhenAll(stdinTask, stdoutTask, stderrTask);

        // Run is synchronous. A timed process wait releases its native wait handle
        // immediately, while the three pipe tasks keep running independently.
        void WaitForCompletion(int budgetMs)
        {
            var started = Stopwatch.GetTimestamp();
            if (!process.WaitForExit(budgetMs)) throw new TimeoutException();
            var remaining = budgetMs == Timeout.Infinite
                ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromMilliseconds(Math.Max(0, budgetMs - Stopwatch.GetElapsedTime(started).TotalMilliseconds));
            workTask.WaitAsync(remaining).GetAwaiter().GetResult();
        }

        try
        {
            WaitForCompletion(timeoutMs);
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            // Give the pipe readers and the blocked stdin writer time to observe EOF before disposal.
            try { WaitForCompletion(2000); }
            catch
            {
                _ = workTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            throw new WorkshopException(
                WorkshopErrorKind.Timeout,
                $"Credential helper '{Path.GetFileName(fileName)}' timed out after {effectiveTimeout.TotalSeconds:0.###}s.");
        }
        finally
        {
            // Process.Close leaves these synchronously acquired readers to the caller.
            if (workTask.IsCompleted)
            {
                stdout.Dispose();
                stderr.Dispose();
            }
            else
            {
                // A descendant can retain a pipe even after Kill. Close the raw input
                // without flushing a blocked writer, which owns its own final Dispose.
                static void ClosePipe(IDisposable pipe)
                {
                    try { pipe.Dispose(); } catch (IOException) { }
                }
                var closing = Task.WhenAll(Task.Run(() => ClosePipe(stdinPipe)),
                    Task.Run(() => ClosePipe(stdout)), Task.Run(() => ClosePipe(stderr)));
                try { closing.WaitAsync(TimeSpan.FromMilliseconds(250)).GetAwaiter().GetResult(); }
                catch (TimeoutException) { /* Cleanup continues off the caller thread. */ }
            }
        }

        var output = stdoutTask.GetAwaiter().GetResult();
        var error = stderrTask.GetAwaiter().GetResult();
        return new ProcessCommandResult(process.ExitCode, output.Text, error.Text,
            output.Truncated, error.Truncated, output.InvalidUtf8);
    }

    private static async Task<(string Text, bool Truncated, bool InvalidUtf8)> ReadBoundedAsync(Stream pipe)
    {
        // Allow a hex-encoded record plus framing. Keep draining on overflow to avoid blocking the child.
        const int limit = CredentialPayloadCodec.MaxBlobBytes * 2 + 1024;
        var buffer = new byte[limit + 4096];
        int retained = 0;
        var truncated = false;
        try
        {
            int read;
            while ((read = await pipe.ReadAsync(buffer.AsMemory(retained, 4096)).ConfigureAwait(false)) != 0)
            {
                truncated |= retained + read > limit;
                retained = Math.Min(limit, retained + read);
            }
            try { return (StrictUtf8.GetString(buffer, 0, retained), truncated, false); }
            catch (DecoderFallbackException)
            {
                // Binary search output may still establish presence, but cannot be a credential.
                return (Utf8NoBom.GetString(buffer, 0, retained), truncated, true);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}

internal static class CredentialPayloadCodec
{
    public const int MaxBlobBytes = 65536;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static byte[] SerializeUtf8(CredentialRecord credentials)
    {
        var dto = new StoredDto(credentials.AccountName, credentials.RefreshToken);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(dto);
        if (bytes.Length <= MaxBlobBytes) return bytes;
        CryptographicOperations.ZeroMemory(bytes);
        throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Credential payload exceeds 64 KiB.");
    }

    public static CredentialRecord? DeserializeUtf8(byte[] utf8Bytes)
    {
        if (utf8Bytes.Length is <= 0 or > MaxBlobBytes) return null;
        try
        {
            var dto = JsonSerializer.Deserialize<StoredDto>(utf8Bytes);
            return !string.IsNullOrWhiteSpace(dto?.AccountName) && !string.IsNullOrWhiteSpace(dto.RefreshToken)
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

    // Called only after the helper confirmed that an item exists. Absence is
    // classified separately from an unreadable item by Lookup / Find.
    public static CredentialRecord RequireDecoded(CredentialRecord? decoded) =>
        decoded ?? throw new WorkshopException(WorkshopErrorKind.IoError,
            "Cannot decode the saved Steam login. Explicitly forget it before retrying.");

    public static bool Matches(CredentialRecord? a, CredentialRecord? b) =>
        a?.AccountName == b?.AccountName && a?.RefreshToken == b?.RefreshToken;

    public static void Validate(CredentialRecord credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (string.IsNullOrWhiteSpace(credentials.AccountName) || string.IsNullOrWhiteSpace(credentials.RefreshToken))
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Account name and refresh token are required.");
    }

    // Both streams can contain arbitrary secret fragments, including numeric and multiline
    // continuations. Only the exit status and a fixed category may cross this boundary.
    public static WorkshopException HelperFailure(string operation, ProcessCommandResult result, bool keychain)
    {
        var text = result.StandardError;
        bool Mentions(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
        var backend = keychain ? "macOS Keychain (security)" : "Linux Secret Service (secret-tool)";
        var reason = !keychain && (Mentions("dbus") || Mentions("D-Bus") || Mentions("org.freedesktop.secrets") ||
                                   Mentions("autolaunch") || Mentions("service"))
            ? "Check the Secret Service daemon and DBUS_SESSION_BUS_ADDRESS."
            : Mentions("locked") || Mentions("unlock") || Mentions("interaction") ||
              Mentions("denied") || Mentions("cancel") || Mentions("dismissed")
                ? keychain ? "Unlock your login keychain with 'security unlock-keychain'." : "Unlock your desktop keyring."
                : !keychain && Mentions("password is too long")
                    ? "The password is too long for secret-tool."
                    : "Check the credential backend and access permissions.";
        return new WorkshopException(WorkshopErrorKind.PlatformNotSupported,
            $"Cannot {operation} Steam login in {backend} (exit code {result.ExitCode}). {reason} You can sign in without --remember.");
    }

    public static bool IsExecutableMissing(Exception ex) =>
        ex is FileNotFoundException ||
        ex is Win32Exception w32 && (w32.NativeErrorCode == 2 || w32.NativeErrorCode == 3);

    public static string? ResolveLockPath(string? lockPath) =>
        string.IsNullOrWhiteSpace(lockPath) ? null : Path.GetFullPath(lockPath);

    public static FileStream? AcquireLock(string? resolvedLockPath, Action? onContention = null)
    {
        if (resolvedLockPath == null) return null;
        var lockDir = Path.GetDirectoryName(resolvedLockPath);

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
                if (!string.IsNullOrEmpty(lockDir)) Directory.CreateDirectory(lockDir);
                return new FileStream(resolvedLockPath, options);
            }
            catch (IOException ex) when (retry < 5 && (ex.HResult & 0xffff) is 32 or 33 or 11 or 35)
            {
                // Windows sharing/lock violation or Unix EAGAIN/EWOULDBLOCK.
                onContention?.Invoke();
                Thread.Sleep(10 << retry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new WorkshopException(WorkshopErrorKind.IoError, "Cannot acquire the saved login lock. Please retry.", ex);
            }
        }
    }

    public static string SiblingLockPathFor(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(full) ?? Path.GetTempPath();
        var trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!OperatingSystem.IsWindows() || string.Equals(dir, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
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
public sealed partial class SecretServiceCredentialStore : ICredentialStore
{
    public const string DefaultExecutable = "secret-tool";
    public const string DefaultServiceName = "WorkshopVault";
    public const string DefaultAccountKey = "steam-login-v1";
    private const string ApplicationAttribute = "WorkshopVault";
    private const string ItemLabel = "WorkshopVault Steam Login";
    private const int MaxSecretToolBytes = 8191; // read_password_stdin reserves the last byte for NUL.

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
        if (_runner is ISecretHelperEnvironment environment) return environment.CheckAvailability(out reason);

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

    private ProcessCommandResult? Lookup()
    {
        ProcessCommandResult result;
        try
        {
            result = _runner.Run(_executable, BuildLookupArguments(), standardInput: null, timeout: _timeout);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.PlatformNotSupported,
                "Cannot read Linux Secret Service. Check secret-tool and your keyring or sign in without --remember.", ex);
        }
        if (result.HasCleanStandardError)
        {
            if (result.ExitCode == 0) return result;
            if (result.ExitCode == 1 && !result.StandardOutputTruncated && !result.StandardOutputInvalidUtf8 &&
                result.StandardOutput.Length == 0) return null;
        }
        throw CredentialPayloadCodec.HelperFailure("read", result, keychain: false);
    }

    internal CredentialRecord? LoadUnlocked(bool requireAvailable = false)
    {
        try
        {
            var result = Lookup();
            if (result == null) return null;
            // A piped lookup adds no framing. Count every byte, including trailing JSON whitespace.
            return CredentialPayloadCodec.RequireDecoded(result.StandardOutputTruncated || result.StandardOutputInvalidUtf8
                ? null : CredentialPayloadCodec.DeserializeText(result.StandardOutput));
        }
        catch (WorkshopException) when (!requireAvailable) { return null; }
    }

    public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false)
    {
        CredentialPayloadCodec.Validate(credentials);

        var utf8 = CredentialPayloadCodec.SerializeUtf8(credentials);
        string payload;
        try
        {
            if (utf8.Length > MaxSecretToolBytes)
                throw new WorkshopException(WorkshopErrorKind.InvalidArgument,
                    "Credential exceeds the 8191-byte secret-tool input limit. Sign in without --remember.");
            payload = Encoding.UTF8.GetString(utf8);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
        }

        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        if (checkExpectedPrevious && !CredentialPayloadCodec.Matches(LoadUnlocked(requireAvailable: true), expectedPrevious))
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
                "Cannot launch the saved login helper. Check your credential backend or sign in without --remember.",
                ex);
        }

        if (result.ExitCode != 0 || !result.HasCleanStandardError)
            throw CredentialPayloadCodec.HelperFailure("save", result, keychain: false);
    }

    public bool Forget()
    {
        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        // Inspect item metadata with `secret-tool search` so non-UTF-8/binary corrupt records
        // that `secret-tool lookup` refuses to print are still detected and cleared.
        return SearchHasMatch(requireUnique: false) && ClearLocked();
    }

    private bool SearchHasMatch(bool requireUnique)
    {
        ProcessCommandResult result;
        try
        {
            result = _runner.Run(_executable, BuildSearchArguments(requireUnique), standardInput: null, timeout: _timeout);
        }
        catch (Exception ex) when (ex is WorkshopException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            if (requireUnique) throw UnverifiedMatch();
            if (ex is WorkshopException) throw;
            if (CredentialPayloadCodec.IsExecutableMissing(ex))
            {
                throw new WorkshopException(
                    WorkshopErrorKind.PlatformNotSupported,
                    "Cannot read Linux Secret Service: 'secret-tool' was not found. Install libsecret-tools or sign in without --remember.",
                    ex);
            }
            throw new WorkshopException(WorkshopErrorKind.PlatformNotSupported,
                "Cannot read Linux Secret Service. Check secret-tool and your keyring or sign in without --remember.", ex);
        }

        var count = CountSearchItems(result, requireUnique);
        if (requireUnique && count != 1) throw UnverifiedMatch();
        if (count == null) throw CredentialPayloadCodec.HelperFailure("search for", result, keychain: false);
        return count > 0;
    }

    private static WorkshopException UnverifiedMatch() => new(WorkshopErrorKind.IoError,
        "Cannot verify a unique saved Steam login in Linux Secret Service. No credentials were removed.");

    [GeneratedRegex(@"\A\[(?:/[A-Za-z0-9_]+)+\]\z")]
    private static partial Regex SearchItemHeader();

    [GeneratedRegex(@"\Aattribute\.[A-Za-z0-9_:.-]+\z")]
    private static partial Regex SearchAttribute();

    // libsecret can emit only attributes on stderr, with headers and untrusted secret bytes
    // on stdout. Never count headers inside a secret when a separate metadata stream exists.
    private int? CountSearchItems(ProcessCommandResult result, bool requireUnique)
    {
        if (result.ExitCode != 0 || result.StandardErrorTruncated ||
            (requireUnique && (result.StandardOutputTruncated || result.StandardOutputInvalidUtf8))) return null;

        var stdout = result.StandardError.Length == 0;
        var metadata = stdout ? result.StandardOutput : result.StandardError;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        var headers = 0;
        var blockEnded = false;
        using var reader = new StringReader(metadata);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                blockEnded = fields.Count != 0 || headers != 0;
                continue;
            }
            if (requireUnique && blockEnded) return null;
            if (SearchItemHeader().IsMatch(line))
            {
                if (headers == 0 && fields.Count != 0) return null;
                headers++;
                fields.Clear();
                continue;
            }

            var separator = line.IndexOf(" = ", StringComparison.Ordinal);
            if (separator < 1) return null;
            var field = line[..separator];
            if (field is not ("label" or "created" or "modified" or "schema") &&
                !(stdout && field == "secret") && !SearchAttribute().IsMatch(field)) return null;

            // With no headers, a second item repeats the same attribute names, in any order.
            if (!fields.Add(field) && requireUnique) return null;
            if (requireUnique && field.StartsWith("attribute.", StringComparison.Ordinal))
            {
                var value = line.AsSpan(separator + 3);
                if ((field == "attribute.application" && !value.SequenceEqual(ApplicationAttribute)) ||
                    (field == "attribute.service" && !value.SequenceEqual(_service)) ||
                    (field == "attribute.account" && !value.SequenceEqual(_account))) return null;
            }
        }

        // Headers and labels establish presence only. A conditional clear needs
        // one unambiguous block explicitly identifying both the configured service and account.
        if (requireUnique)
            return headers <= 1 && fields.Contains("attribute.service") && fields.Contains("attribute.account") ? 1 : null;

        if (headers != 0) return headers;
        if (fields.Count == 0)
            return !result.StandardOutputTruncated && string.IsNullOrWhiteSpace(result.StandardOutput) ? 0 : null;

        // Explicit logout can still recover an oversized entry.
        if (fields.Contains("label") || fields.Contains("secret") ||
            fields.Any(f => f.StartsWith("attribute.", StringComparison.Ordinal)))
            return 1;
        return null;
    }

    public bool ForgetMatching(CredentialRecord expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        if (!CredentialPayloadCodec.Matches(LoadUnlocked(), expected)) return false;
        // lookup returns one unlocked item, but clear removes every unlocked match.
        return SearchHasMatch(requireUnique: true) && ClearLocked();
    }

    private bool ClearLocked()
    {
        ProcessCommandResult result;
        try
        {
            result = _runner.Run(_executable, BuildClearArguments(), standardInput: null, timeout: _timeout);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.PlatformNotSupported,
                "Cannot remove the saved Steam login. Check secret-tool and your Linux keyring.", ex);
        }

        if (result.ExitCode != 0 || !result.HasCleanStandardError)
            throw CredentialPayloadCodec.HelperFailure("remove", result, keychain: false);

        return true;
    }

    // All operations must address the same set of items, especially search --all and clear.
    private string[] MatchAttributes => ["application", ApplicationAttribute, "service", _service, "account", _account];

    internal IReadOnlyList<string> BuildStoreArguments() => ["store", $"--label={ItemLabel}", .. MatchAttributes];
    internal IReadOnlyList<string> BuildLookupArguments() => ["lookup", .. MatchAttributes];
    internal IReadOnlyList<string> BuildSearchArguments(bool all = false) =>
        all ? ["search", "--all", .. MatchAttributes] : ["search", .. MatchAttributes];
    internal IReadOnlyList<string> BuildClearArguments() => ["clear", .. MatchAttributes];

    [DllImport("libc", EntryPoint = "access")]
    private static extern int Access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    internal static bool ExecutableExistsOnPath(string executable)
    {
        static bool CanExecute(string path)
        {
            if (!File.Exists(path)) return false;
            if (OperatingSystem.IsWindows()) return true;
            const int execute = 1; // X_OK checks the caller's access, including ACLs.
            try { return Access(path, execute) == 0; }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
        }

        if (Path.IsPathRooted(executable))
            return CanExecute(executable);

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return false;

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (CanExecute(Path.Combine(dir, executable)))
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
    // Factory scopes always have a lexical v1 key, even when the two path hashes coincide.
    internal string? LegacyAccountKey
    {
        get;
        init => field = value == null || IsLegacyKey(value) ? value : throw MigrationFailure();
    }

    private bool IsLegacyKey(string key) => key != _account && CredentialStoreFactory.IsLegacyAccountKey(key);
    private const int MaxMarkerBytes = 65536;
    internal string MigrationMarkerPath => _lockPath != null
        ? $"{_lockPath}.{_account}.superseded"
        : throw new WorkshopException(WorkshopErrorKind.IoError, "Missing Keychain migration lock.");
    public string? LockPath => _lockPath;

    public bool HasSavedLogin() => Load() != null;

    public string? GetSavedAccountName() => Load()?.AccountName;

    public bool CheckAvailability(out string? reason)
    {
        if (_runner is ISecretHelperEnvironment environment) return environment.CheckAvailability(out reason);

        if (!OperatingSystem.IsMacOS())
        {
            reason = "macOS Keychain credential storage is only used on macOS.";
            return false;
        }

        if (!SecretServiceCredentialStore.ExecutableExistsOnPath(_executable))
        {
            reason = $"The macOS Keychain utility '{_executable}' was not found.";
            return false;
        }

        reason = null;
        return true;
    }

    public CredentialRecord? Load()
    {
        try { return LoadStrict(); }
        catch (WorkshopException) { return null; }
    }

    internal CredentialRecord? LoadStrict()
    {
        // Serialize the two-key read with migration and revocation.
        using var lockHandle = LegacyAccountKey != null ? CredentialPayloadCodec.AcquireLock(_lockPath) : null;
        return LoadUnlocked(requireAvailable: true);
    }

    internal CredentialRecord? LoadUnlocked(bool requireAvailable = false)
    {
        try
        {
            var raw = Find(_account);
            var retired = ReadMigrationMarkerLocked() != null;
            if (raw == null && !retired && LegacyAccountKey != null) raw = Find(LegacyAccountKey);
            return raw == null ? null : CredentialPayloadCodec.RequireDecoded(DecodeKeychainOutput(raw));
        }
        catch (WorkshopException) when (!requireAvailable) { return null; }
    }

    private string? Find(string account)
    {
        ProcessCommandResult result;
        try
        {
            result = _runner.Run(_executable, BuildFindArguments(account), standardInput: null, timeout: _timeout);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.PlatformNotSupported,
                "Cannot read the macOS Keychain. Unlock it or sign in without --remember.", ex);
        }

        if (!result.IsTruncated && !result.StandardOutputInvalidUtf8)
        {
            if (result.ExitCode == 0 && string.IsNullOrWhiteSpace(result.StandardError)) return result.StandardOutput;
            if (IsItemNotFound(result.ExitCode, result.StandardError)) return null;
        }
        throw CredentialPayloadCodec.HelperFailure("read", result, keychain: true);
    }

    public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false)
    {
        CredentialPayloadCodec.Validate(credentials);

        byte[] utf8 = CredentialPayloadCodec.SerializeUtf8(credentials);
        string hexPayload;
        try
        {
            hexPayload = Convert.ToHexString(utf8);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
        }

        var interactiveCommand = BuildInteractiveAddCommand(hexPayload);
        if (Encoding.UTF8.GetByteCount(interactiveCommand) >= 4095)
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument,
                "Credential exceeds the macOS Keychain interactive command limit. Sign in without --remember.");

        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        if (checkExpectedPrevious && !CredentialPayloadCodec.Matches(LoadUnlocked(requireAvailable: true), expectedPrevious))
        {
            throw new WorkshopException(
                WorkshopErrorKind.IoError,
                "Saved Steam login changed concurrently before the new credential could be written.");
        }

        // Publish retirement and the cleanup obligation together before changing Keychain.
        var previous = ReadMigrationMarkerLocked();
        var pending = RetireLegacyLocked(previous, LegacyAccountKey);
        try
        {
            SaveLocked(interactiveCommand);
        }
        catch (WorkshopException)
        {
            // Roll back only a provisional first save with confirmed absence. A committed
            // marker survives every subsequent failed save, revocation and explicit forget.
            if (previous == null && pending != null && Find(_account) == null)
            {
                try { File.Delete(MigrationMarkerPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw MigrationFailure(); }
            }
            throw;
        }

        if (pending != null && LegacyAccountKey != null)
        {
            try { DeleteLocked(LegacyAccountKey); }
            catch (WorkshopException) { return; } // Already recorded for explicit forget.
            pending.Remove(LegacyAccountKey);
            WriteMigrationMarkerLocked(pending);
        }
    }

    private void SaveLocked(string interactiveCommand)
    {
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
                "Cannot launch the saved login helper. Check your credential backend or sign in without --remember.",
                ex);
        }

        // Apple's `security -i` can exit 0 even when an interactive command fails and writes to stderr.
        if (result.ExitCode != 0 || result.StandardErrorTruncated || HasSecurityError(result.StandardError))
            throw CredentialPayloadCodec.HelperFailure("save", result, keychain: true);
    }

    private static WorkshopException MigrationFailure() => new(WorkshopErrorKind.IoError,
        "Cannot access the Keychain migration marker. Check the saved login directory.");

    // null means legacy fallback is still allowed. Even an empty set permanently retires it.
    private HashSet<string>? ReadMigrationMarkerLocked()
    {
        if (LegacyAccountKey == null) return null;
        try
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(MigrationMarkerPath); }
            catch (FileNotFoundException) { return null; }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw MigrationFailure();

            using var marker = File.OpenRead(MigrationMarkerPath);
            if (marker.Length == 0) return []; // Original marker format.
            if (marker.Length > MaxMarkerBytes) throw MigrationFailure();
            var keys = JsonSerializer.Deserialize<string[]>(marker) ?? throw MigrationFailure();
            var pending = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                // Never turn unvalidated marker contents into Keychain delete arguments.
                if (key == null || !IsLegacyKey(key) || !pending.Add(key))
                    throw MigrationFailure();
            }
            return pending;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { throw MigrationFailure(); }
    }

    private HashSet<string>? RetireLegacyLocked(HashSet<string>? previous, string? cleanupKey)
    {
        if (LegacyAccountKey == null) return null;
        var pending = previous ?? [];
        var added = cleanupKey != null && pending.Add(cleanupKey);
        if (previous == null || added) WriteMigrationMarkerLocked(pending);
        return pending;
    }

    private void WriteMigrationMarkerLocked(HashSet<string> pending)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(pending);
        if (bytes.Length > MaxMarkerBytes) throw MigrationFailure();
        var path = MigrationMarkerPath;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            var stream = new FileStream(temp, options);
            try
            {
                using (stream)
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw MigrationFailure(); }
    }

    public bool Forget()
    {
        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        // Delete directly: find -w could prompt to decrypt an item that we only want to remove.
        return DeleteAccountsLocked(expected: null);
    }

    public bool ForgetMatching(CredentialRecord expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var lockHandle = CredentialPayloadCodec.AcquireLock(_lockPath);
        return DeleteAccountsLocked(expected);
    }

    private bool DeleteAccountsLocked(CredentialRecord? expected)
    {
        var pending = ReadMigrationMarkerLocked();
        if (expected == null) pending = RetireLegacyLocked(pending, LegacyAccountKey);
        var accounts = new HashSet<string>(StringComparer.Ordinal) { _account };
        if (LegacyAccountKey != null) accounts.Add(LegacyAccountKey);
        if (pending != null) accounts.UnionWith(pending);

        var removed = false;
        var changed = false;
        WorkshopException? error = null;
        foreach (var account in accounts)
        {
            try
            {
                if (expected != null)
                {
                    var raw = Find(account);
                    if (raw == null || !CredentialPayloadCodec.Matches(DecodeKeychainOutput(raw), expected)) continue;
                    // Another spelling may be the only one that knows this matching v1 key.
                    // Record the obligation before deletion, even if retirement is already permanent.
                    pending = RetireLegacyLocked(pending, account == _account ? null : account);
                }
                removed |= DeleteLocked(account);
                // Both a successful delete and confirmed absence discharge this key only.
                changed |= pending?.Remove(account) == true;
            }
            catch (WorkshopException ex) { error ??= ex; }
        }
        if (changed && pending != null) WriteMigrationMarkerLocked(pending);
        if (error != null) throw error;
        return removed;
    }

    private bool DeleteLocked(string account)
    {
        ProcessCommandResult result;
        try
        {
            result = _runner.Run(_executable, BuildDeleteArguments(account), standardInput: null, timeout: _timeout);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.PlatformNotSupported,
                "Cannot remove the saved Steam login. Check the macOS Keychain utility and unlock your keychain.", ex);
        }

        if (!result.StandardErrorTruncated)
        {
            if (IsItemNotFound(result.ExitCode, result.StandardError)) return false;
            // security prints item attributes on stdout and this confirmation on stderr.
            // Do not interpret the attribute dump as diagnostics or accept extra stderr lines.
            if (result.ExitCode == 0 && result.StandardError.Trim() is "" or "password has been deleted.")
                return true;
        }
        throw CredentialPayloadCodec.HelperFailure("remove", result, keychain: true);
    }

    private string[] BuildFindArguments(string account) =>
        ["find-generic-password", "-s", _service, "-a", account, "-w"];

    private string[] BuildDeleteArguments(string account) =>
        ["delete-generic-password", "-s", _service, "-a", account];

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

    private static readonly HashSet<string> ConfirmedItemNotFoundMessages = new(StringComparer.OrdinalIgnoreCase)
    {
        "errSecItemNotFound",
        "The specified item could not be found in the keychain.",
        "The specified item could not be found in the keychain",
        // Verified exact Apple Security.framework errSecItemNotFound localizations (strict allowlist;
        // any unknown or operational localized message such as a locked keychain fails closed).
        "无法在钥匙串中找到指定的项目。",
        "指定的项目无法在钥匙串中找到。",
        "在鑰匙圈中找不到指定的項目。",
        "無法在鑰匙圈中找到指定的項目。",
        "指定された項目はキーチェーンに見つかりませんでした。",
        "키체인에서 지정된 항목을 찾을 수 없습니다.",
        "Das angegebene Objekt konnte nicht im Schlüsselbund gefunden werden.",
        "L’élément spécifié est introuvable dans le trousseau.",
        "L'élément spécifié est introuvable dans le trousseau.",
        "No se ha encontrado el ítem especificado en el llavero.",
        "No se pudo encontrar el elemento especificado en el llavero."
    };

    internal static bool IsItemNotFound(int exitCode, string? standardError)
    {
        var lines = (standardError ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // A second diagnostic can indicate a failed lookup even alongside an absence message.
        if (exitCode != 44 || lines.Length != 1) return false;

        var rest = lines[0];
        if (rest.StartsWith("security:", StringComparison.OrdinalIgnoreCase))
            rest = rest["security:".Length..].TrimStart();

        foreach (var funcPrefix in new[] { "SecKeychainSearchCopyNext:", "SecKeychainFindGenericPassword:" })
        {
            if (rest.StartsWith(funcPrefix, StringComparison.Ordinal))
            {
                rest = rest[funcPrefix.Length..].TrimStart();
                break;
            }
        }

        return ConfirmedItemNotFoundMessages.Contains(rest);
    }

    private static void ValidateIdentifier(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        if (value.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException("Keychain identifiers cannot contain control newline or NUL characters.", paramName);
    }
}

/// <summary>
/// Platform-registered credential store contract (e.g. Android Keystore) enabling pure
/// <c>net10.0</c> Core code to perform Fail-Closed availability checks and strict preflight reads
/// without referencing platform-specific assemblies.
/// </summary>
public interface IPlatformCredentialStore : ICredentialStore
{
    string BackendName { get; }
    bool CheckAvailability(out string? reason);
    CredentialRecord? LoadStrict();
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
    internal bool ScopeUnavailable { get; init; }
    public bool Forget() => ScopeUnavailable
        ? throw new WorkshopException(WorkshopErrorKind.PlatformNotSupported, Reason)
        : false;
    public bool ForgetMatching(CredentialRecord expected) => false;

    public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false) =>
        throw new WorkshopException(WorkshopErrorKind.PlatformNotSupported, Reason);
}

/// <summary>Selects the native OS credential store for the current platform.</summary>
public static class CredentialStoreFactory
{
    private const string WindowsBackend = "Windows DPAPI";
    private const string LinuxBackend = "Linux Secret Service (secret-tool)";
    private const string MacBackend = "macOS Keychain";
    private const string DefaultAndroidBackend = "Android Keystore";

    private sealed record PlatformStoreRegistration(
        Func<string, string?, IPlatformCredentialStore?> Provider,
        string? DefaultBackendName);

    private static PlatformStoreRegistration? _platformStoreRegistration;

    /// <summary>
    /// Registers a platform-specific credential store provider (such as Android Keystore) for
    /// platforms without a built-in desktop backend. Pass <c>null</c> to clear.
    /// </summary>
    public static void RegisterPlatformStoreProvider(
        Func<string, string?, IPlatformCredentialStore?>? provider,
        string? defaultBackendName = null)
    {
        var normalizedName = string.IsNullOrWhiteSpace(defaultBackendName) ? null : defaultBackendName.Trim();
        Volatile.Write(
            ref _platformStoreRegistration,
            provider == null ? null : new PlatformStoreRegistration(provider, normalizedName));
    }

    public static string DefaultBackendName =>
        ResolveDefaultBackendName(
            OperatingSystem.IsWindows(),
            OperatingSystem.IsLinux(),
            OperatingSystem.IsMacOS(),
            OperatingSystem.IsAndroid());

    internal static string ResolveDefaultBackendName(bool isWindows, bool isLinux, bool isMacOs, bool isAndroid)
    {
        if (isWindows) return WindowsBackend;
        if (isAndroid)
        {
            var registration = Volatile.Read(ref _platformStoreRegistration);
            return registration == null
                ? "Unsupported"
                : registration.DefaultBackendName ?? DefaultAndroidBackend;
        }
        if (isLinux) return LinuxBackend;
        if (isMacOs) return MacBackend;
        return Volatile.Read(ref _platformStoreRegistration)?.DefaultBackendName ?? "Unsupported";
    }

    public static string? GetBackendName(ICredentialStore store) => store switch
    {
        DpapiCredentialStore => WindowsBackend,
        SecretServiceCredentialStore => LinuxBackend,
        MacKeychainCredentialStore => MacBackend,
        IPlatformCredentialStore platform => string.IsNullOrWhiteSpace(platform.BackendName) ? null : platform.BackendName,
        _ => null
    };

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
            processRunner: null,
            isAndroid: OperatingSystem.IsAndroid());

    public static bool CheckDefaultBackendAvailability(string dataDir, out string? reason) =>
        CheckAvailability(CreateDefault(dataDir), out reason);

    public static void VerifyDefaultRememberAvailable(string dataDir) =>
        VerifyRememberAvailable(CreateDefault(dataDir));

    /// <summary>
    /// Validates both platform/tool availability and live backend readability before prompting
    /// the user for interactive credentials with <c>--remember</c>.
    /// </summary>
    public static void VerifyRememberAvailable(ICredentialStore store) => ReadRememberSnapshot(store);

    internal static CredentialRecord? ReadRememberSnapshot(ICredentialStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (!CheckAvailability(store, out var reason))
        {
            throw new WorkshopException(
                WorkshopErrorKind.PlatformNotSupported,
                reason ?? "Saved login storage is unavailable. Sign in without --remember.");
        }

        return store switch
        {
            DpapiCredentialStore windows => windows.LoadStrict(),
            SecretServiceCredentialStore linux => linux.LoadUnlocked(requireAvailable: true),
            MacKeychainCredentialStore mac => mac.LoadStrict(),
            IPlatformCredentialStore platform => platform.LoadStrict(),
            _ => store.Load()
        };
    }

    public static bool CheckAvailability(ICredentialStore store, out string? reason)
    {
        switch (store)
        {
            case DpapiCredentialStore when !OperatingSystem.IsWindows():
                reason = "Windows DPAPI is unavailable on this platform. Sign in without --remember.";
                return false;
            case SecretServiceCredentialStore ss:
                return ss.CheckAvailability(out reason);
            case MacKeychainCredentialStore mk:
                return mk.CheckAvailability(out reason);
            case IPlatformCredentialStore platform:
                return platform.CheckAvailability(out reason);
            case UnsupportedCredentialStore u:
                reason = u.Reason;
                return false;
            default:
                reason = null;
                return true;
        }
    }

    private const string LexicalKeyPrefix = "steam-login-v1-";
    private const string MacPhysicalKeyPrefix = "steam-login-v2-";

    internal static bool IsLegacyAccountKey(string key) =>
        key.Length == LexicalKeyPrefix.Length + 16 && key.StartsWith(LexicalKeyPrefix, StringComparison.Ordinal) &&
        !key.AsSpan(LexicalKeyPrefix.Length).ContainsAnyExcept("0123456789abcdef");

    public static string BuildScopedAccountKey(string scopePath, bool caseInsensitive = false) =>
        LexicalKeyPrefix + ScopeHash(scopePath, caseInsensitive);

    private static string ScopeHash(string scopePath, bool caseInsensitive)
    {
        var normalized = Path.GetFullPath(scopePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (caseInsensitive) normalized = normalized.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexStringLower(hash)[..16];
    }

    private enum MacVolumeMode
    {
        CaseSensitive,
        ApfsCaseInsensitive
    }

    [DllImport("libc", EntryPoint = "pathconf", SetLastError = true)]
    private static extern nint PathConf([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int name);

    // Darwin 64-bit inode ABI (__DARWIN_STRUCT_STATFS64, 2168 bytes on both arm64 and x64):
    // arm64 exports only `statfs` with 64-bit inodes; x64 uses `statfs$INODE64` for the same layout.
    [DllImport("libc", EntryPoint = "statfs", SetLastError = true)]
    private static extern int StatFsArm64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "statfs$INODE64", SetLastError = true)]
    private static extern int StatFsX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buffer);

    private static (long Value, int Error) MacCaseSensitivity(string directory)
    {
        if (!OperatingSystem.IsMacOS()) return (-1, 0);
        const int pcCaseSensitive = 11; // Darwin _PC_CASE_SENSITIVE
        var value = PathConf(directory, pcCaseSensitive);
        return (value, Marshal.GetLastPInvokeError());
    }

    internal static string? MacFileSystemType(string directory)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        const int darwinStatFs64Size = 2168;
        const int fsTypeNameOffset = 72; // offsetof(struct statfs, f_fstypename) in __DARWIN_STRUCT_STATFS64
        const int fsTypeNameLength = 16; // MFSTYPENAMELEN
        const int darwinEintr = 4;

        var buffer = new byte[darwinStatFs64Size];
        try
        {
            var rc = -1;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                rc = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.Arm64 => StatFsArm64(directory, buffer),
                    Architecture.X64 => StatFsX64(directory, buffer),
                    _ => -1
                };
                if (rc == 0 || Marshal.GetLastPInvokeError() != darwinEintr) break;
            }

            if (rc != 0) return null;
            return ExtractNullTerminatedAscii(buffer.AsSpan(fsTypeNameOffset, fsTypeNameLength));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    internal static string? ExtractNullTerminatedAscii(ReadOnlySpan<byte> bytes)
    {
        var terminator = bytes.IndexOf((byte)0);
        if (terminator <= 0) return null;
        var slice = bytes[..terminator];
        foreach (var b in slice)
        {
            if (b is < 0x20 or > 0x7E) return null;
        }
        return Encoding.ASCII.GetString(slice);
    }

    private static (string AccountKey, string LockPath) ResolveMacScope(
        string path,
        Func<string, (long Value, int Error)> probe,
        Func<string, string?> fileSystemProbe,
        Func<string, string?>? linkTarget)
    {
        MacVolumeMode ProbeVolume(string directory)
        {
            var sensitivity = probe(directory).Value;
            if (sensitivity is not (0 or 1))
                throw new IOException("Unknown volume case sensitivity.");

            var fsType = fileSystemProbe(directory);
            if (string.Equals(fsType, "apfs", StringComparison.OrdinalIgnoreCase))
                return sensitivity == 1 ? MacVolumeMode.CaseSensitive : MacVolumeMode.ApfsCaseInsensitive;

            // Case-sensitive HFS+ (HFSX) compares canonical decompositions case-sensitively without
            // skipping ignorable characters. Case-insensitive HFS+ uses legacy FastUnicodeCompare
            // (distinct from APFS on sharp-s and ignorable code points like U+200C) and fails closed.
            if (string.Equals(fsType, "hfs", StringComparison.OrdinalIgnoreCase))
            {
                if (sensitivity == 1)
                    return MacVolumeMode.CaseSensitive;
                throw new IOException("Case-insensitive HFS+ volumes are not supported for saved login scoping.");
            }

            throw new IOException("Unsupported or unknown macOS volume filesystem.");
        }

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var physical = root;
        var normalized = root;
        var lockScope = root;
        var volumeMode = ProbeVolume(root);
        var missing = false;
        var links = 0;
        var parts = full[root.Length..].Split(Path.DirectorySeparatorChar);

        for (var i = 0; i < parts.Length; i++)
        {
            // A mount point's own name belongs to its parent volume. Only the
            // names below it inherit the mounted volume's case and filesystem rules.
            // APFS and case-sensitive HFS+ treat canonical Unicode equivalents as the same name.
            var sensitive = volumeMode == MacVolumeMode.CaseSensitive;
            var segment = parts[i].Normalize(NormalizationForm.FormC);
            physical = Path.Combine(physical, segment);
            // Probe the original physical spelling. Equal scopes must also use the
            // same lock and retirement marker, including on a missing suffix.
            var folded = sensitive ? segment : UnicodeCaseFolding.Fold(segment);
            lockScope = Path.Combine(lockScope, folded);
            // Retain the v2 uppercase hash encoding for already canonical scopes.
            normalized = Path.Combine(normalized, sensitive ? segment : folded.ToUpperInvariant());
            if (missing || i == parts.Length - 1) continue;

            FileAttributes attributes;
            try { attributes = File.GetAttributes(physical); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                missing = true;
                continue;
            }

            var target = linkTarget?.Invoke(physical);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                target = Directory.ResolveLinkTarget(physical, returnFinalTarget: true)?.FullName
                    ?? throw new IOException("Unresolved directory link.");
            if (target != null)
            {
                if (++links > 40 || !Directory.Exists(target)) throw new IOException("Invalid directory link.");
                // Re-walk the target's ancestors: the link may cross volumes.
                var resolved = Path.GetFullPath(target);
                root = Path.GetPathRoot(resolved)!;
                parts = [.. resolved[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries),
                         .. parts[(i + 1)..]];
                physical = normalized = lockScope = root;
                volumeMode = ProbeVolume(root);
                i = -1;
                continue;
            }

            if ((attributes & FileAttributes.Directory) == 0) throw new IOException("Expected a directory.");
            volumeMode = ProbeVolume(physical);
        }

        // Alias paths can later become independent directories. No v1 cleanup may address a live key.
        return (MacPhysicalKeyPrefix + ScopeHash(normalized, caseInsensitive: false),
            CredentialPayloadCodec.SiblingLockPathFor(lockScope));
    }

    internal static ICredentialStore CreateForPlatform(
        bool isWindows,
        bool isLinux,
        bool isMacOs,
        string dataDir,
        string? credentialFilePath = null,
        ISecretProcessRunner? processRunner = null,
        Func<string, (long Value, int Error)>? macCaseSensitivity = null,
        Func<string, string?>? macLinkTarget = null,
        Func<string, string?>? macFileSystemType = null,
        bool isAndroid = false,
        Func<string, string?, IPlatformCredentialStore?>? androidProvider = null)
    {
        if (isAndroid)
        {
            var provider = androidProvider ?? Volatile.Read(ref _platformStoreRegistration)?.Provider;
            if (provider != null)
            {
                var store = provider(dataDir, credentialFilePath);
                if (store != null) return store;
            }

            return new UnsupportedCredentialStore(
                "Saved Steam login storage on Android requires an Android Keystore credential provider to be registered. Sign in without --remember.");
        }

        var resolvedPath = !string.IsNullOrWhiteSpace(credentialFilePath)
            ? credentialFilePath
            : Path.Combine(dataDir, "accounts", "steam-login-v1.dpapi");

        if (isWindows)
            return new DpapiCredentialStore(resolvedPath);

        var exactKey = BuildScopedAccountKey(resolvedPath);

        if (isLinux)
        {
            return new SecretServiceCredentialStore(
                service: SecretServiceCredentialStore.DefaultServiceName,
                account: exactKey,
                lockPath: CredentialPayloadCodec.SiblingLockPathFor(resolvedPath),
                processRunner: processRunner);
        }

        if (isMacOs)
        {
            string accountKey, lockPath;
            try
            {
                (accountKey, lockPath) = ResolveMacScope(
                    resolvedPath,
                    macCaseSensitivity ?? MacCaseSensitivity,
                    macFileSystemType ?? MacFileSystemType,
                    macLinkTarget);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new UnsupportedCredentialStore(
                    "Cannot verify a supported macOS saved login directory and volume filesystem (APFS or case-sensitive HFS+). Check the data directory or omit --remember.")
                { ScopeUnavailable = true };
            }

            return new MacKeychainCredentialStore(
                service: MacKeychainCredentialStore.DefaultServiceName,
                account: accountKey,
                lockPath: lockPath,
                processRunner: processRunner)
            {
                LegacyAccountKey = exactKey
            };
        }

        return new UnsupportedCredentialStore(
            "Saved Steam login storage is only supported on Windows (DPAPI), Linux (Secret Service via secret-tool), and macOS (Keychain). Sign in without --remember.");
    }
}
