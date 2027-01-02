using System.Security.Cryptography;
using System.Text;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using WorkshopVault.Mobile.Core.Auth;
using Xunit;

namespace WorkshopVault.Mobile.Tests;

public sealed class AndroidKeystoreCredentialStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "wv-mobile-auth-tests-" + Guid.NewGuid().ToString("N"));

    public AndroidKeystoreCredentialStoreTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors on Windows junctions if already removed.
        }
    }

    [Fact]
    public void Save_Load_LoadStrict_RoundTripsWithRealAesGcm()
    {
        var path = Path.Combine(_tempDir, "accounts", "steam-login-v1.enc");
        var cipher = new AesGcmTestCipher();
        var store = new AndroidKeystoreCredentialStore(path, cipher);

        Assert.Equal(AndroidKeystoreCredentialStore.DefaultBackendName, store.BackendName);
        Assert.StartsWith("wv-login-v1-", store.KeyAlias, StringComparison.Ordinal);
        Assert.Equal("wv-login-v1-".Length + 16, store.KeyAlias.Length);
        Assert.True(store.CheckAvailability(out var reason));
        Assert.Null(reason);

        Assert.Null(store.LoadStrict());
        Assert.Null(store.Load());
        Assert.False(store.HasSavedLogin());
        Assert.Null(store.GetSavedAccountName());

        var expected = new CredentialRecord("steam_user_01", "refresh-token-value-abc123");
        store.Save(expected);

        Assert.True(File.Exists(path));
        var rawDiskText = Encoding.UTF8.GetString(File.ReadAllBytes(path));
        Assert.DoesNotContain("steam_user_01", rawDiskText, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh-token-value-abc123", rawDiskText, StringComparison.Ordinal);

        var loaded = store.LoadStrict();
        Assert.NotNull(loaded);
        Assert.Equal(expected.AccountName, loaded!.AccountName);
        Assert.Equal(expected.RefreshToken, loaded.RefreshToken);
        Assert.True(store.HasSavedLogin());
        Assert.Equal("steam_user_01", store.GetSavedAccountName());
    }

    [Fact]
    public void KeyAlias_IsDeterministicAndScopedByServiceAndPath()
    {
        var cipher = new AesGcmTestCipher();
        var pathA = Path.Combine(_tempDir, "a", "login.enc");
        var pathB = Path.Combine(_tempDir, "b", "login.enc");

        var s1 = new AndroidKeystoreCredentialStore(pathA, cipher, "WorkshopVault");
        var s2 = new AndroidKeystoreCredentialStore(pathA, cipher, "WorkshopVault");
        var s3 = new AndroidKeystoreCredentialStore(pathA, cipher, "OtherService");
        var s4 = new AndroidKeystoreCredentialStore(pathB, cipher, "WorkshopVault");

        Assert.Equal(s1.KeyAlias, s2.KeyAlias);
        Assert.NotEqual(s1.KeyAlias, s3.KeyAlias);
        Assert.NotEqual(s1.KeyAlias, s4.KeyAlias);
    }

    [Fact]
    public void LoadStrict_DetectsAadTampering_FailsClosed()
    {
        var path = Path.Combine(_tempDir, "aad-test.enc");
        var cipher = new AesGcmTestCipher();
        var writer = new AndroidKeystoreCredentialStore(path, cipher, serviceName: "ServiceA");
        writer.Save(new CredentialRecord("alice", "token-secret-1"));

        // Re-bind the exact same AES key under a different store with a different serviceName (different AAD).
        var reader = new AndroidKeystoreCredentialStore(path, cipher, serviceName: "ServiceB");
        cipher.CopyKey(writer.KeyAlias, reader.KeyAlias);

        var ex = Assert.Throws<WorkshopException>(() => reader.LoadStrict());
        Assert.Equal(WorkshopErrorKind.IoError, ex.Kind);
        Assert.Null(reader.Load());
    }

    [Fact]
    public void LoadStrict_WrongKeyOrCorruptBlob_FailsClosed()
    {
        var path = Path.Combine(_tempDir, "corrupt-test.enc");
        var cipher = new AesGcmTestCipher();
        var store = new AndroidKeystoreCredentialStore(path, cipher);
        store.Save(new CredentialRecord("bob", "secret-token-bob"));

        // Tamper one ciphertext byte.
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        var ex = Assert.Throws<WorkshopException>(() => store.LoadStrict());
        Assert.Equal(WorkshopErrorKind.IoError, ex.Kind);
        Assert.Null(store.Load());

        // Re-save valid, then rotate key in keystore so decryption fails.
        store.Save(new CredentialRecord("bob", "secret-token-bob"));
        cipher.RotateKey(store.KeyAlias);

        var ex2 = Assert.Throws<WorkshopException>(() => store.LoadStrict());
        Assert.Equal(WorkshopErrorKind.IoError, ex2.Kind);
        Assert.Null(store.Load());
    }

    [Fact]
    public void LoadStrict_EmptyTruncatedOrInvalidJson_FailsClosed()
    {
        var path = Path.Combine(_tempDir, "bad-payload.enc");
        var cipher = new AesGcmTestCipher();
        var store = new AndroidKeystoreCredentialStore(path, cipher);

        // Empty file.
        File.WriteAllBytes(path, []);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.LoadStrict()).Kind);

        // Truncated blob.
        File.WriteAllBytes(path, [0x01, 0x02, 0x03]);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.LoadStrict()).Kind);

        // Valid AES-GCM blob containing invalid JSON.
        var aad = Encoding.UTF8.GetBytes($"WorkshopVault|{store.KeyAlias}");
        var invalidJsonBlob = cipher.Encrypt(store.KeyAlias, Encoding.UTF8.GetBytes("{not-valid-json"), aad);
        File.WriteAllBytes(path, invalidJsonBlob);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.LoadStrict()).Kind);

        // Valid AES-GCM blob containing missing RefreshToken.
        var missingFieldsBlob = cipher.Encrypt(store.KeyAlias, Encoding.UTF8.GetBytes("{\"AccountName\":\"alice\",\"RefreshToken\":\"\"}"), aad);
        File.WriteAllBytes(path, missingFieldsBlob);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.LoadStrict()).Kind);
    }

    [Fact]
    public void SaveAndLoadStrict_RejectPayloadsExceeding64KiB()
    {
        var path = Path.Combine(_tempDir, "oversize.enc");
        var cipher = new AesGcmTestCipher();
        var store = new AndroidKeystoreCredentialStore(path, cipher);

        var hugeToken = new string('A', AndroidKeystoreCredentialStore.MaxBlobBytes + 100);
        var saveEx = Assert.Throws<WorkshopException>(() => store.Save(new CredentialRecord("user", hugeToken)));
        Assert.Equal(WorkshopErrorKind.InvalidArgument, saveEx.Kind);
        Assert.False(File.Exists(path));

        File.WriteAllBytes(path, new byte[AndroidKeystoreCredentialStore.MaxBlobBytes + 1]);
        var loadEx = Assert.Throws<WorkshopException>(() => store.LoadStrict());
        Assert.Equal(WorkshopErrorKind.IoError, loadEx.Kind);
    }

    [Fact]
    public void Save_WithCasCheck_EnforcesExpectedPreviousAndRefusesCorruptOverwrite()
    {
        var path = Path.Combine(_tempDir, "cas.enc");
        var cipher = new AesGcmTestCipher();
        var store = new AndroidKeystoreCredentialStore(path, cipher);

        var first = new CredentialRecord("user1", "token-1");
        var second = new CredentialRecord("user2", "token-2");
        var third = new CredentialRecord("user3", "token-3");

        // Creating when absent matches expectedPrevious = null.
        store.Save(first, expectedPrevious: null, checkExpectedPrevious: true);

        // Stale CAS expecting null now fails.
        var mismatch = Assert.Throws<WorkshopException>(() => store.Save(second, expectedPrevious: null, checkExpectedPrevious: true));
        Assert.Equal(WorkshopErrorKind.IoError, mismatch.Kind);
        Assert.Equal("user1", store.LoadStrict()!.AccountName);

        // Matching CAS succeeds.
        store.Save(second, expectedPrevious: first, checkExpectedPrevious: true);
        Assert.Equal("user2", store.LoadStrict()!.AccountName);

        // Corrupt existing file: CAS save refuses to overwrite.
        File.WriteAllBytes(path, [0x01, 0xFF, 0xEE, 0xDD]);
        var corruptEx = Assert.Throws<WorkshopException>(() => store.Save(third, expectedPrevious: second, checkExpectedPrevious: true));
        Assert.Equal(WorkshopErrorKind.IoError, corruptEx.Kind);
    }

    [Fact]
    public void Save_DoesNotInvokeEncrypt_WhenCasMismatchOrCorruptExistingBlob()
    {
        var path = Path.Combine(_tempDir, "cas-no-encrypt.enc");
        var cipher = new AesGcmTestCipher();
        var store = new AndroidKeystoreCredentialStore(path, cipher);

        var first = new CredentialRecord("user1", "token-1");
        var second = new CredentialRecord("user2", "token-2");
        var third = new CredentialRecord("user3", "token-3");

        store.Save(first, expectedPrevious: null, checkExpectedPrevious: true);
        Assert.Equal(1, cipher.EncryptCalls);

        // Stale CAS mismatch must fail BEFORE invoking _cipher.Encrypt.
        var mismatch = Assert.Throws<WorkshopException>(() => store.Save(second, expectedPrevious: null, checkExpectedPrevious: true));
        Assert.Equal(WorkshopErrorKind.IoError, mismatch.Kind);
        Assert.Equal(1, cipher.EncryptCalls);

        // Corrupt existing blob under CAS must fail BEFORE invoking _cipher.Encrypt.
        File.WriteAllBytes(path, [0x01, 0xAA, 0xBB, 0xCC]);
        var corrupt = Assert.Throws<WorkshopException>(() => store.Save(third, expectedPrevious: first, checkExpectedPrevious: true));
        Assert.Equal(WorkshopErrorKind.IoError, corrupt.Kind);
        Assert.Equal(1, cipher.EncryptCalls);
    }

    [Fact]
    public void Save_DoesNotInvokeEncryptOrMutateKeystore_WhenTargetOrAncestorIsUnsafe()
    {
        // Directory placeholder target.
        var dirCipher = new AesGcmTestCipher();
        var dirPlaceholder = Path.Combine(_tempDir, "unsafe-dir-target.enc");
        Directory.CreateDirectory(dirPlaceholder);
        var dirStore = new AndroidKeystoreCredentialStore(dirPlaceholder, dirCipher);

        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => dirStore.Save(new CredentialRecord("a", "b"))).Kind);
        Assert.Equal(0, dirCipher.EncryptCalls);
        Assert.False(dirCipher.HasKey(dirStore.KeyAlias));

        // Regular file occupying parent directory path.
        var ancestorCipher = new AesGcmTestCipher();
        var fileAncestor = Path.Combine(_tempDir, "unsafe-file-ancestor");
        File.WriteAllText(fileAncestor, "blocker");
        var ancestorStore = new AndroidKeystoreCredentialStore(Path.Combine(fileAncestor, "login.enc"), ancestorCipher);

        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => ancestorStore.Save(new CredentialRecord("a", "b"))).Kind);
        Assert.Equal(0, ancestorCipher.EncryptCalls);
        Assert.False(ancestorCipher.HasKey(ancestorStore.KeyAlias));

        // Reparse point occupying target path.
        var linkCipher = new AesGcmTestCipher();
        var realTargetDir = Path.Combine(_tempDir, "unsafe-link-target");
        Directory.CreateDirectory(realTargetDir);
        var linkPath = Path.Combine(_tempDir, "unsafe-reparse.enc");
        CreateDirectoryReparsePoint(linkPath, realTargetDir);
        try
        {
            var linkStore = new AndroidKeystoreCredentialStore(linkPath, linkCipher);
            Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => linkStore.Save(new CredentialRecord("a", "b"))).Kind);
            Assert.Equal(0, linkCipher.EncryptCalls);
            Assert.False(linkCipher.HasKey(linkStore.KeyAlias));
        }
        finally
        {
            TryDeleteDirectoryReparsePoint(linkPath);
        }

        // Oversize plaintext fails before touching lock or Keystore.
        var sizeCipher = new AesGcmTestCipher();
        var sizeStore = new AndroidKeystoreCredentialStore(Path.Combine(_tempDir, "oversize-no-encrypt.enc"), sizeCipher);
        var hugeToken = new string('Z', AndroidKeystoreCredentialStore.MaxBlobBytes + 10);
        Assert.Equal(WorkshopErrorKind.InvalidArgument, Assert.Throws<WorkshopException>(() => sizeStore.Save(new CredentialRecord("a", hugeToken))).Kind);
        Assert.Equal(0, sizeCipher.EncryptCalls);
        Assert.False(sizeCipher.HasKey(sizeStore.KeyAlias));
    }

    [Fact]
    public void Save_EncryptsWhileHoldingSiblingLock()
    {
        var path = Path.Combine(_tempDir, "lock-order", "steam-login-v1.enc");
        var lockHeldDuringEncrypt = false;
        var cipher = new AesGcmTestCipher();
        var store = new AndroidKeystoreCredentialStore(path, cipher);

        cipher.OnEncrypt = () =>
        {
            Assert.True(File.Exists(store.LockPath));
            try
            {
                using var probe = new FileStream(store.LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                lockHeldDuringEncrypt = false;
            }
            catch (IOException)
            {
                lockHeldDuringEncrypt = true;
            }
        };

        store.Save(new CredentialRecord("locked_user", "locked-token"));

        Assert.Equal(1, cipher.EncryptCalls);
        Assert.True(lockHeldDuringEncrypt);
    }

    [Fact]
    public void Forget_And_ForgetMatching_HandleValidMismatchAndCorruptRecords()
    {
        var path = Path.Combine(_tempDir, "forget.enc");
        var cipher = new AesGcmTestCipher();
        var store = new AndroidKeystoreCredentialStore(path, cipher);

        var record = new CredentialRecord("alice", "token-alice");
        store.Save(record);
        Assert.True(cipher.HasKey(store.KeyAlias));

        // Mismatching token does not delete.
        Assert.False(store.ForgetMatching(new CredentialRecord("alice", "wrong-token")));
        Assert.True(File.Exists(path));
        Assert.True(cipher.HasKey(store.KeyAlias));

        // Matching deletes both blob and keystore key.
        Assert.True(store.ForgetMatching(record));
        Assert.False(File.Exists(path));
        Assert.False(cipher.HasKey(store.KeyAlias));
        Assert.Null(store.LoadStrict());

        // Corrupt blob: ForgetMatching fails closed without deleting!
        store.Save(record);
        File.WriteAllBytes(path, [0x01, 0x00, 0x00, 0x00, 0x00]);
        var ex = Assert.Throws<WorkshopException>(() => store.ForgetMatching(record));
        Assert.Equal(WorkshopErrorKind.IoError, ex.Kind);
        Assert.True(File.Exists(path));
        Assert.True(cipher.HasKey(store.KeyAlias));

        // Explicit Forget removes corrupt blob and deletes key.
        Assert.True(store.Forget());
        Assert.False(File.Exists(path));
        Assert.False(cipher.HasKey(store.KeyAlias));
        Assert.False(store.Forget());
    }

    [Fact]
    public void UnavailableKeystore_FailsClosedOnAllOperations()
    {
        var path = Path.Combine(_tempDir, "unavailable.enc");
        var cipher = new AesGcmTestCipher
        {
            Available = false,
            UnavailableReason = "Android Keystore hardware module is locked."
        };
        var store = new AndroidKeystoreCredentialStore(path, cipher);

        Assert.False(store.CheckAvailability(out var reason));
        Assert.Contains("locked", reason!, StringComparison.OrdinalIgnoreCase);

        var loadEx = Assert.Throws<WorkshopException>(() => store.LoadStrict());
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, loadEx.Kind);
        Assert.Null(store.Load());

        var saveEx = Assert.Throws<WorkshopException>(() => store.Save(new CredentialRecord("alice", "secret")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, saveEx.Kind);
        Assert.False(File.Exists(path));

        var fmEx = Assert.Throws<WorkshopException>(() => store.ForgetMatching(new CredentialRecord("alice", "secret")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, fmEx.Kind);
    }

    [Fact]
    public void DirectoryPlaceholderAndFileAncestor_AreRejectedNotTreatedAsAbsent()
    {
        var cipher = new AesGcmTestCipher();

        // Directory occupying credential file path.
        var dirPlaceholder = Path.Combine(_tempDir, "dir-placeholder.enc");
        Directory.CreateDirectory(dirPlaceholder);
        var storeDir = new AndroidKeystoreCredentialStore(dirPlaceholder, cipher);

        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => storeDir.LoadStrict()).Kind);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => storeDir.Save(new CredentialRecord("a", "b"))).Kind);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => storeDir.Forget()).Kind);

        // Regular file occupying parent directory path.
        var fileAncestor = Path.Combine(_tempDir, "not-a-dir");
        File.WriteAllText(fileAncestor, "blocker");
        var nestedPath = Path.Combine(fileAncestor, "login.enc");
        var storeNested = new AndroidKeystoreCredentialStore(nestedPath, cipher);

        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => storeNested.LoadStrict()).Kind);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => storeNested.Save(new CredentialRecord("a", "b"))).Kind);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => storeNested.Forget()).Kind);
    }

    [Fact]
    public void ReparsePointTarget_IsRejectedFailClosed()
    {
        var cipher = new AesGcmTestCipher();
        var realTargetDir = Path.Combine(_tempDir, "real-target");
        Directory.CreateDirectory(realTargetDir);
        var linkPath = Path.Combine(_tempDir, "reparse-login.enc");

        CreateDirectoryReparsePoint(linkPath, realTargetDir);
        try
        {
            var store = new AndroidKeystoreCredentialStore(linkPath, cipher);
            Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.LoadStrict()).Kind);
            Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.Save(new CredentialRecord("a", "b"))).Kind);
            Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.Forget()).Kind);
        }
        finally
        {
            TryDeleteDirectoryReparsePoint(linkPath);
        }
    }

    [Fact]
    public void CryptoExceptions_NeverLeakRawSecretsIntoMessagesOrToString()
    {
        const string leakedSecret = "SUPER_SECRET_REFRESH_TOKEN_99999";
        var path = Path.Combine(_tempDir, "leak-check.enc");
        var cipher = new AesGcmTestCipher
        {
            EncryptException = new CryptographicException($"Encrypt failed with {leakedSecret}"),
            DecryptException = new CryptographicException($"Decrypt failed with {leakedSecret}")
        };

        var store = new AndroidKeystoreCredentialStore(path, cipher);
        var saveEx = Assert.Throws<WorkshopException>(() => store.Save(new CredentialRecord("alice", leakedSecret)));
        Assert.Equal(WorkshopErrorKind.IoError, saveEx.Kind);
        Assert.DoesNotContain(leakedSecret, saveEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(leakedSecret, saveEx.ToString(), StringComparison.Ordinal);

        // Write a dummy blob and trigger decrypt failure.
        File.WriteAllBytes(path, [0x01, 0x02, 0x03, 0x04, 0x05]);
        var loadEx = Assert.Throws<WorkshopException>(() => store.LoadStrict());
        Assert.Equal(WorkshopErrorKind.IoError, loadEx.Kind);
        Assert.DoesNotContain(leakedSecret, loadEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(leakedSecret, loadEx.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Save_RejectsBlankAccountOrToken()
    {
        var path = Path.Combine(_tempDir, "invalid-arg.enc");
        var store = new AndroidKeystoreCredentialStore(path, new AesGcmTestCipher());

        Assert.Equal(WorkshopErrorKind.InvalidArgument, Assert.Throws<WorkshopException>(() => store.Save(new CredentialRecord("", "tok"))).Kind);
        Assert.Equal(WorkshopErrorKind.InvalidArgument, Assert.Throws<WorkshopException>(() => store.Save(new CredentialRecord("acc", "  "))).Kind);
    }

    [Fact]
    public void CredentialStoreFactory_EndToEndAndroidPlatformStoreContract_WorksFailClosed()
    {
        var dataDir = Path.Combine(_tempDir, "android-data");
        var cipher = new AesGcmTestCipher();
        var store = CredentialStoreFactory.CreateForPlatform(
            isWindows: false,
            isLinux: false,
            isMacOs: false,
            dataDir: dataDir,
            credentialFilePath: null,
            isAndroid: true,
            androidProvider: (dir, credPath) =>
            {
                var resolved = !string.IsNullOrWhiteSpace(credPath)
                    ? credPath.Trim()
                    : Path.Combine(dir, "accounts", "steam-login-v1.enc");
                return new AndroidKeystoreCredentialStore(resolved, cipher);
            });

        var androidStore = Assert.IsType<AndroidKeystoreCredentialStore>(store);
        Assert.IsAssignableFrom<IPlatformCredentialStore>(androidStore);
        Assert.Equal(Path.GetFullPath(Path.Combine(dataDir, "accounts", "steam-login-v1.enc")), androidStore.FilePath);
        Assert.Equal(AndroidKeystoreCredentialStore.DefaultBackendName, CredentialStoreFactory.GetBackendName(store));

        // Available + empty store -> snapshot returns null.
        Assert.True(CredentialStoreFactory.CheckAvailability(store, out var availableReason));
        Assert.Null(availableReason);
        Assert.Null(CredentialStoreFactory.ReadRememberSnapshot(store));

        // Save via store -> factory snapshot returns matching record.
        var record = new CredentialRecord("android_user", "android-refresh-token-123");
        store.Save(record, expectedPrevious: null, checkExpectedPrevious: true);
        var snapshot = CredentialStoreFactory.ReadRememberSnapshot(store);
        Assert.NotNull(snapshot);
        Assert.Equal(record.AccountName, snapshot!.AccountName);
        Assert.Equal(record.RefreshToken, snapshot.RefreshToken);

        // Corrupt blob -> factory preflight fails closed with IoError.
        File.WriteAllBytes(androidStore.FilePath, [0x01, 0x00, 0x00]);
        var corruptEx = Assert.Throws<WorkshopException>(() => CredentialStoreFactory.ReadRememberSnapshot(store));
        Assert.Equal(WorkshopErrorKind.IoError, corruptEx.Kind);

        // Unavailable keystore -> CheckAvailability returns false and preflight throws PlatformNotSupported.
        cipher.Available = false;
        cipher.UnavailableReason = "Keystore locked.";
        Assert.False(CredentialStoreFactory.CheckAvailability(store, out var unavailableReason));
        Assert.Equal("Keystore locked.", unavailableReason);
        var unavailableEx = Assert.Throws<WorkshopException>(() => CredentialStoreFactory.ReadRememberSnapshot(store));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, unavailableEx.Kind);

        // Explicit credentialFilePath override is respected by provider.
        cipher.Available = true;
        var explicitPath = Path.Combine(_tempDir, "custom", "explicit-login.enc");
        var explicitStore = CredentialStoreFactory.CreateForPlatform(
            isWindows: false,
            isLinux: false,
            isMacOs: false,
            dataDir: dataDir,
            credentialFilePath: explicitPath,
            isAndroid: true,
            androidProvider: (dir, credPath) =>
            {
                var resolved = !string.IsNullOrWhiteSpace(credPath)
                    ? credPath.Trim()
                    : Path.Combine(dir, "accounts", "steam-login-v1.enc");
                return new AndroidKeystoreCredentialStore(resolved, cipher);
            });
        var typedExplicit = Assert.IsType<AndroidKeystoreCredentialStore>(explicitStore);
        Assert.Equal(Path.GetFullPath(explicitPath), typedExplicit.FilePath);
    }

    internal static void CreateDirectoryReparsePoint(string linkPath, string targetDir)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetDir);
            return;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
        {
            var result = SystemProcessRunner.Instance.Run("cmd.exe", ["/d", "/c", "mklink", "/J", linkPath, targetDir]);
            if (result.ExitCode != 0)
                throw new IOException($"mklink /J failed with exit code {result.ExitCode}: {result.StandardError}");
        }
    }

    internal static void TryDeleteDirectoryReparsePoint(string linkPath)
    {
        try
        {
            if (Directory.Exists(linkPath))
                Directory.Delete(linkPath, recursive: false);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Real AES-256-GCM test implementation of <see cref="IAndroidKeystoreCipher"/>
    /// matching the wire format <c>[0x01 | 12-byte IV | ciphertext | 16-byte tag]</c>.
    /// </summary>
    internal sealed class AesGcmTestCipher : IAndroidKeystoreCipher
    {
        private const byte FormatVersion = 0x01;
        private const int NonceSize = 12;
        private const int TagSize = 16;

        private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

        public bool Available { get; set; } = true;
        public string? UnavailableReason { get; set; }
        public Exception? EncryptException { get; set; }
        public Exception? DecryptException { get; set; }
        public int EncryptCalls { get; private set; }
        public Action? OnEncrypt { get; set; }

        public bool HasKey(string alias) => _keys.ContainsKey(alias);

        public void CopyKey(string fromAlias, string toAlias) =>
            _keys[toAlias] = (byte[])_keys[fromAlias].Clone();

        public void RotateKey(string alias) =>
            _keys[alias] = RandomNumberGenerator.GetBytes(32);

        public bool IsAvailable(out string? reason)
        {
            reason = Available ? null : (UnavailableReason ?? "Keystore unavailable.");
            return Available;
        }

        public byte[] Encrypt(string keyAlias, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
        {
            EncryptCalls++;
            OnEncrypt?.Invoke();

            if (EncryptException != null)
                throw EncryptException;

            if (!_keys.TryGetValue(keyAlias, out var key))
            {
                key = RandomNumberGenerator.GetBytes(32);
                _keys[keyAlias] = key;
            }

            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagSize];

            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);

            var blob = new byte[1 + NonceSize + ciphertext.Length + TagSize];
            blob[0] = FormatVersion;
            Buffer.BlockCopy(nonce, 0, blob, 1, NonceSize);
            Buffer.BlockCopy(ciphertext, 0, blob, 1 + NonceSize, ciphertext.Length);
            Buffer.BlockCopy(tag, 0, blob, 1 + NonceSize + ciphertext.Length, TagSize);
            return blob;
        }

        public byte[] Decrypt(string keyAlias, ReadOnlySpan<byte> blob, ReadOnlySpan<byte> associatedData)
        {
            if (DecryptException != null)
                throw DecryptException;

            if (!_keys.TryGetValue(keyAlias, out var key))
                throw new CryptographicException("Key alias not found.");

            if (blob.Length < 1 + NonceSize + TagSize || blob[0] != FormatVersion)
                throw new CryptographicException("Invalid blob header.");

            var nonce = blob.Slice(1, NonceSize);
            var ctLength = blob.Length - 1 - NonceSize - TagSize;
            var ciphertext = blob.Slice(1 + NonceSize, ctLength);
            var tag = blob.Slice(1 + NonceSize + ctLength, TagSize);
            var plaintext = new byte[ctLength];

            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return plaintext;
        }

        public bool DeleteKey(string keyAlias) => _keys.Remove(keyAlias);
    }
}
