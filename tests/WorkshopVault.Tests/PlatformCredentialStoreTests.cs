using System.ComponentModel;
using System.Text;
using System.Text.Json;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class PlatformCredentialStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wv-xplat-creds-");

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class RecordedCall(string fileName, IReadOnlyList<string> arguments, string? standardInput)
    {
        public string FileName { get; } = fileName;
        public IReadOnlyList<string> Arguments { get; } = arguments.ToArray();
        public string? StandardInput { get; } = standardInput;
    }

    private sealed class FakeProcessRunner(Func<string, IReadOnlyList<string>, string?, ProcessCommandResult> handler) : ISecretProcessRunner
    {
        public List<RecordedCall> Calls { get; } = [];

        public ProcessCommandResult Run(
            string fileName,
            IReadOnlyList<string> arguments,
            string? standardInput = null,
            TimeSpan? timeout = null)
        {
            Calls.Add(new RecordedCall(fileName, arguments, standardInput));
            return handler(fileName, arguments, standardInput);
        }
    }

    [Fact]
    public void Factory_SelectsExpectedStorePerPlatform()
    {
        var dataDir = Path.Combine(_root.FullName, "data");

        var win = CredentialStoreFactory.CreateForPlatform(isWindows: true, isLinux: false, isMacOs: false, dataDir);
        Assert.IsType<DpapiCredentialStore>(win);

        var linux = CredentialStoreFactory.CreateForPlatform(isWindows: false, isLinux: true, isMacOs: false, dataDir);
        var ss = Assert.IsType<SecretServiceCredentialStore>(linux);
        Assert.Equal(SecretServiceCredentialStore.DefaultServiceName, ss.ServiceName);
        Assert.StartsWith("steam-login-v1-", ss.AccountKey, StringComparison.Ordinal);
        Assert.NotNull(ss.LockPath);

        var mac = CredentialStoreFactory.CreateForPlatform(isWindows: false, isLinux: false, isMacOs: true, dataDir);
        var mk = Assert.IsType<MacKeychainCredentialStore>(mac);
        Assert.Equal(MacKeychainCredentialStore.DefaultServiceName, mk.ServiceName);
        Assert.Equal(ss.AccountKey, mk.AccountKey);
        Assert.NotNull(mk.LockPath);

        var other = CredentialStoreFactory.CreateForPlatform(isWindows: false, isLinux: false, isMacOs: false, dataDir);
        var unsupported = Assert.IsType<UnsupportedCredentialStore>(other);
        Assert.Null(unsupported.Load());
        Assert.False(unsupported.HasSavedLogin());
        Assert.False(unsupported.Forget());
        var ex = Assert.Throws<WorkshopException>(() => unsupported.Save(new CredentialRecord("alice", "tok")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, ex.Kind);
    }

    [Fact]
    public void Factory_BuildScopedAccountKey_IsDeterministicAndIsolatesDirectories()
    {
        var a1 = CredentialStoreFactory.BuildScopedAccountKey(Path.Combine(_root.FullName, "a"));
        var a2 = CredentialStoreFactory.BuildScopedAccountKey(Path.Combine(_root.FullName, "a") + Path.DirectorySeparatorChar);
        var b = CredentialStoreFactory.BuildScopedAccountKey(Path.Combine(_root.FullName, "b"));

        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);
    }

    [Fact]
    public void WorkshopOptions_ResolveDefaultDataDirectory_MatchesPlatformConventions()
    {
        var xdg = Path.Combine(_root.FullName, "xdg-data");
        var local = Path.Combine(_root.FullName, "local-app");
        var home = Path.Combine(_root.FullName, "home");
        var temp = Path.Combine(_root.FullName, "tmp");

        Assert.Equal(
            Path.Combine(local, "WorkshopVault"),
            WorkshopOptions.ResolveDefaultDataDirectory(true, false, false, _ => null, local, home, temp));

        Assert.Equal(
            Path.Combine(xdg, "WorkshopVault"),
            WorkshopOptions.ResolveDefaultDataDirectory(false, true, false, k => k == "XDG_DATA_HOME" ? xdg : null, local, home, temp));

        // Relative XDG_DATA_HOME must be ignored per XDG spec.
        Assert.Equal(
            Path.Combine(home, ".local", "share", "WorkshopVault"),
            WorkshopOptions.ResolveDefaultDataDirectory(false, true, false, k => k == "XDG_DATA_HOME" ? "relative/path" : null, "", home, temp));

        Assert.Equal(
            Path.Combine(home, "Library", "Application Support", "WorkshopVault"),
            WorkshopOptions.ResolveDefaultDataDirectory(false, false, true, _ => null, "", home, temp));

        Assert.Equal(
            Path.Combine(local, "WorkshopVault"),
            WorkshopOptions.ResolveDefaultDataDirectory(false, false, true, _ => null, local, home, temp));
    }

    [Fact]
    public void SecretService_SaveLoadForget_PassesSecretsOnlyViaStdin()
    {
        string? stored = null;
        var runner = new FakeProcessRunner((_, args, stdin) =>
        {
            return args[0] switch
            {
                "store" => Store(stdin),
                "lookup" => stored == null
                    ? new ProcessCommandResult(1, "", "")
                    : new ProcessCommandResult(0, stored + "\n", ""),
                "clear" => Clear(),
                _ => new ProcessCommandResult(1, "", "unexpected command")
            };

            ProcessCommandResult Store(string? s)
            {
                stored = s;
                return new ProcessCommandResult(0, "", "");
            }

            ProcessCommandResult Clear()
            {
                stored = null;
                return new ProcessCommandResult(0, "", "");
            }
        });

        var lockPath = Path.Combine(_root.FullName, "ss.lock");
        var store = new SecretServiceCredentialStore("WorkshopVault", "steam-login-v1-test", lockPath, processRunner: runner);
        var creds = new CredentialRecord("alice_steam", "super-secret-jwt-refresh-token-123");

        Assert.Null(store.Load());
        Assert.False(store.HasSavedLogin());

        store.Save(creds);
        var storeCall = runner.Calls.Last(c => c.Arguments[0] == "store");
        Assert.Equal("secret-tool", storeCall.FileName);
        Assert.DoesNotContain(storeCall.Arguments, a => a.Contains("super-secret-jwt-refresh-token-123", StringComparison.Ordinal));
        Assert.DoesNotContain(storeCall.Arguments, a => a.Contains("alice_steam", StringComparison.Ordinal));
        Assert.Contains("--label=WorkshopVault Steam Login", storeCall.Arguments);
        Assert.Contains("steam-login-v1-test", storeCall.Arguments);
        Assert.NotNull(storeCall.StandardInput);
        Assert.False(storeCall.StandardInput!.StartsWith('\uFEFF'));

        var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.Equal("alice_steam", loaded!.AccountName);
        Assert.Equal("super-secret-jwt-refresh-token-123", loaded.RefreshToken);
        Assert.True(store.HasSavedLogin());
        Assert.Equal("alice_steam", store.GetSavedAccountName());

        // Compare-and-set rejects stale previous value
        var conflict = Assert.Throws<WorkshopException>(() =>
            store.Save(new CredentialRecord("bob", "new-tok"), expectedPrevious: new CredentialRecord("alice_steam", "wrong"), checkExpectedPrevious: true));
        Assert.Equal(WorkshopErrorKind.IoError, conflict.Kind);

        // Compare-and-delete rejects mismatch, succeeds on match
        Assert.False(store.ForgetMatching(new CredentialRecord("alice_steam", "wrong")));
        Assert.True(store.HasSavedLogin());
        Assert.True(store.ForgetMatching(creds));
        Assert.Null(store.Load());
        Assert.False(store.Forget());

        // Verify sibling lock blocks concurrent Save/Forget
        using (File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => store.Save(creds));
            Assert.Throws<IOException>(() => store.Forget());
        }
    }

    [Fact]
    public void SecretService_UnavailableBackend_ReturnsNullOnLoadAndThrowsOnSaveWithoutPlaintextFile()
    {
        var missingRunner = new FakeProcessRunner((_, _, _) => throw new Win32Exception(2, "No such file or directory"));
        var storeDir = Path.Combine(_root.FullName, "no-plaintext");
        Directory.CreateDirectory(storeDir);
        var lockPath = Path.Combine(_root.FullName, "no-plaintext.wv-login.lock");
        var store = new SecretServiceCredentialStore("WorkshopVault", "acct", lockPath, processRunner: missingRunner);

        Assert.Null(store.Load());
        Assert.False(store.Forget());
        var ex = Assert.Throws<WorkshopException>(() => store.Save(new CredentialRecord("alice", "secret-token")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, ex.Kind);
        Assert.Contains("secret-tool", ex.Message);
        Assert.DoesNotContain("secret-token", ex.Message);
        Assert.Empty(Directory.GetFiles(storeDir));
        Assert.True(!File.Exists(lockPath) || new FileInfo(lockPath).Length == 0);

        var dbusRunner = new FakeProcessRunner((_, args, _) => args[0] == "store"
            ? new ProcessCommandResult(1, "", "Cannot autolaunch D-Bus without X11 $DISPLAY; secret-token")
            : new ProcessCommandResult(1, "", "org.freedesktop.secrets was not provided"));
        var dbusStore = new SecretServiceCredentialStore("WorkshopVault", "acct", processRunner: dbusRunner);
        Assert.Null(dbusStore.Load());
        var dbusEx = Assert.Throws<WorkshopException>(() => dbusStore.Save(new CredentialRecord("alice", "secret-token")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, dbusEx.Kind);
        Assert.Contains("DBUS_SESSION_BUS_ADDRESS", dbusEx.Message);
        Assert.DoesNotContain("secret-token", dbusEx.Message);
    }

    [Fact]
    public void SecretService_Load_RejectsEmptyCorruptOrOversizedOutput()
    {
        var emptyStore = new SecretServiceCredentialStore(processRunner: new FakeProcessRunner((_, _, _) => new ProcessCommandResult(0, "\n", "")));
        Assert.Null(emptyStore.Load());

        var corruptStore = new SecretServiceCredentialStore(processRunner: new FakeProcessRunner((_, _, _) => new ProcessCommandResult(0, "{not-json", "")));
        Assert.Null(corruptStore.Load());

        var huge = new string('a', 70000);
        var hugeStore = new SecretServiceCredentialStore(processRunner: new FakeProcessRunner((_, _, _) => new ProcessCommandResult(0, huge, "")));
        Assert.Null(hugeStore.Load());
    }

    [Fact]
    public void MacKeychain_SaveLoadForget_UsesInteractiveStdinHexAndHandlesUnicode()
    {
        string? storedHex = null;
        var runner = new FakeProcessRunner((file, args, stdin) =>
        {
            Assert.Equal(MacKeychainCredentialStore.DefaultExecutable, file);
            if (args.Count == 1 && args[0] == "-i")
            {
                Assert.NotNull(stdin);
                var marker = " -X ";
                var idx = stdin!.IndexOf(marker, StringComparison.Ordinal);
                Assert.True(idx > 0);
                storedHex = stdin[(idx + marker.Length)..].Trim();
                return new ProcessCommandResult(0, "", "");
            }
            if (args[0] == "find-generic-password")
            {
                return storedHex == null
                    ? new ProcessCommandResult(44, "", "security: SecKeychainSearchCopyNext: The specified item could not be found in the keychain.")
                    : new ProcessCommandResult(0, storedHex + "\n", "");
            }
            if (args[0] == "delete-generic-password")
            {
                if (storedHex == null)
                    return new ProcessCommandResult(44, "", "security: SecKeychainSearchCopyNext: The specified item could not be found in the keychain.");
                storedHex = null;
                return new ProcessCommandResult(0, "", "");
            }
            return new ProcessCommandResult(1, "", "unexpected");
        });

        var store = new MacKeychainCredentialStore("Workshop\\Svc\"1", "steam-login-\"acct\"", Path.Combine(_root.FullName, "mac.lock"), processRunner: runner);
        var creds = new CredentialRecord("用户_alice", "mac-super-secret-refresh-token-✓");

        Assert.Null(store.Load());
        store.Save(creds);

        var saveCall = runner.Calls.Last(c => c.Arguments[0] == "-i");
        Assert.Equal(["-i"], saveCall.Arguments);
        Assert.Contains("-s \"Workshop\\\\Svc\\\"1\"", saveCall.StandardInput);
        Assert.Contains("-a \"steam-login-\\\"acct\\\"\"", saveCall.StandardInput);
        Assert.Contains("-U", saveCall.StandardInput);
        Assert.DoesNotContain("mac-super-secret-refresh-token", saveCall.StandardInput);

        // Hex-encoded output round-trips non-ASCII UTF-8 cleanly
        var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.Equal("用户_alice", loaded!.AccountName);
        Assert.Equal("mac-super-secret-refresh-token-✓", loaded.RefreshToken);

        // Compare-and-set rejects stale previous value
        var conflict = Assert.Throws<WorkshopException>(() =>
            store.Save(new CredentialRecord("other", "tok"), expectedPrevious: new CredentialRecord("用户_alice", "stale"), checkExpectedPrevious: true));
        Assert.Equal(WorkshopErrorKind.IoError, conflict.Kind);

        Assert.False(store.ForgetMatching(new CredentialRecord("用户_alice", "wrong")));
        Assert.True(store.ForgetMatching(creds));
        Assert.Null(store.Load());
        Assert.False(store.Forget());
    }

    [Fact]
    public void MacKeychain_DecodeKeychainOutput_SupportsRawJsonAndHexAndRejectsGarbage()
    {
        var raw = JsonSerializer.Serialize(new { AccountName = "bob", RefreshToken = "tok-123" });
        var fromRaw = MacKeychainCredentialStore.DecodeKeychainOutput(raw + "\n");
        Assert.NotNull(fromRaw);
        Assert.Equal("bob", fromRaw!.AccountName);
        Assert.Equal("tok-123", fromRaw.RefreshToken);

        var hex = Convert.ToHexString(Encoding.UTF8.GetBytes(raw));
        var fromHex = MacKeychainCredentialStore.DecodeKeychainOutput(hex + "\n");
        Assert.NotNull(fromHex);
        Assert.Equal("bob", fromHex!.AccountName);
        Assert.Equal("tok-123", fromHex.RefreshToken);

        Assert.Null(MacKeychainCredentialStore.DecodeKeychainOutput(""));
        Assert.Null(MacKeychainCredentialStore.DecodeKeychainOutput("ZZZ"));
        Assert.Null(MacKeychainCredentialStore.DecodeKeychainOutput("ABC")); // odd length
    }

    [Fact]
    public void MacKeychain_DetectsSwallowedExitZeroErrorAndScrubsSecrets()
    {
        var runner = new FakeProcessRunner((_, args, stdin) =>
        {
            if (args[0] == "-i")
            {
                var idx = stdin!.IndexOf(" -X ", StringComparison.Ordinal);
                var hex = stdin[(idx + 4)..].Trim();
                // Simulate Apple's `security -i` exiting 0 while reporting a Keychain failure on stderr.
                return new ProcessCommandResult(0, "", $"security: SecKeychainAddGenericPassword: User interaction is not allowed. {hex} super-secret-tok");
            }
            return new ProcessCommandResult(44, "", "");
        });

        var store = new MacKeychainCredentialStore("WorkshopVault", "acct", processRunner: runner);
        var ex = Assert.Throws<WorkshopException>(() => store.Save(new CredentialRecord("alice", "super-secret-tok")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, ex.Kind);
        Assert.Contains("unlock-keychain", ex.Message);
        Assert.DoesNotContain("super-secret-tok", ex.Message);
    }

    [Fact]
    public void MacKeychain_RejectsControlCharsInIdentifiers()
    {
        Assert.Throws<ArgumentException>(() => new MacKeychainCredentialStore("bad\nservice", "acct"));
        Assert.Throws<ArgumentException>(() => new MacKeychainCredentialStore("svc", "bad\racct"));
        Assert.Throws<ArgumentException>(() => new MacKeychainCredentialStore("svc", "bad\0acct"));
    }

    [Fact]
    public void SanitizeToolError_ScrubsRawJsonEscapedAndHexEncodedRefreshToken()
    {
        var token = "tok+\"slash\\end";
        var creds = new CredentialRecord("alice", token);
        var jsonEscaped = JsonSerializer.Serialize(token)[1..^1];
        var upperHex = Convert.ToHexString(Encoding.UTF8.GetBytes(token));
        var lowerHex = upperHex.ToLowerInvariant();
        var fullHex = Convert.ToHexString(Encoding.UTF8.GetBytes("{\"AccountName\":\"alice\"}"));

        var stderr = $"err raw={token} json={jsonEscaped} hexU={upperHex} hexL={lowerHex} full={fullHex}";
        var sanitized = CredentialPayloadCodec.SanitizeToolError(stderr, creds, fullHex);

        Assert.DoesNotContain(token, sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(jsonEscaped, sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(upperHex, sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(fullHex, sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("err raw=<redacted> json=<redacted> hexU=<redacted> hexL=<redacted> full=<redacted>", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void SiblingLockPathFor_HandlesNormalAndRootPaths()
    {
        var normalFile = Path.Combine(_root.FullName, "accounts", "steam-login-v1.dpapi");
        Assert.Equal(
            Path.Combine(_root.FullName, "accounts") + ".wv-login.lock",
            CredentialPayloadCodec.SiblingLockPathFor(normalFile));

        var rootDir = Path.GetPathRoot(Path.GetFullPath(_root.FullName))!;
        var rootFile = Path.Combine(rootDir, "steam-login-v1.dpapi");
        var rootLock = CredentialPayloadCodec.SiblingLockPathFor(rootFile);
        Assert.NotNull(rootLock);
        Assert.Equal(Path.Combine(rootDir, ".wv-login.lock"), rootLock);
        Assert.True(Path.IsPathFullyQualified(rootLock!));
    }
}
