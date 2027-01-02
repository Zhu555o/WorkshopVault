using System.Runtime.InteropServices;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using WorkshopVault.Core.Engine;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class AndroidCoreCompatibilityTests
{
    private sealed class FakePlatformCredentialStore : IPlatformCredentialStore
    {
        public string BackendName { get; init; } = "Android Keystore";
        public bool IsAvailable { get; init; } = true;
        public string? UnavailableReason { get; init; }
        public CredentialRecord? Stored { get; set; }
        public Exception? StrictLoadException { get; init; }
        public int LoadCalls { get; private set; }
        public int StrictLoadCalls { get; private set; }
        public int AvailabilityCalls { get; private set; }

        public bool CheckAvailability(out string? reason)
        {
            AvailabilityCalls++;
            reason = IsAvailable ? null : UnavailableReason;
            return IsAvailable;
        }

        public CredentialRecord? Load()
        {
            LoadCalls++;
            return Stored;
        }

        public CredentialRecord? LoadStrict()
        {
            StrictLoadCalls++;
            if (StrictLoadException != null) throw StrictLoadException;
            return Stored;
        }

        public bool HasSavedLogin() => Stored != null;
        public string? GetSavedAccountName() => Stored?.AccountName;

        public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false)
        {
            if (checkExpectedPrevious &&
                (Stored?.AccountName != expectedPrevious?.AccountName || Stored?.RefreshToken != expectedPrevious?.RefreshToken))
                throw new WorkshopException(WorkshopErrorKind.IoError, "Concurrent modification.");
            Stored = credentials;
        }

        public bool Forget()
        {
            var had = Stored != null;
            Stored = null;
            return had;
        }

        public bool ForgetMatching(CredentialRecord expected)
        {
            if (Stored?.AccountName != expected.AccountName || Stored?.RefreshToken != expected.RefreshToken)
                return false;
            Stored = null;
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 1. WorkshopOptions.ResolveDefaultDataDirectory (Android)
    // -------------------------------------------------------------------------

    [Fact]
    public void WorkshopOptions_AndroidDataDirectory_PrefersExplicitProviderThenFallbacks()
    {
        var tempRoot = Path.GetTempPath();
        var providerDir = Path.Combine(tempRoot, "android-files", "WorkshopVault");
        var local = Path.Combine(tempRoot, "android-local");
        var home = Path.Combine(tempRoot, "android-home");
        var temp = Path.Combine(tempRoot, "android-temp");

        // 1. Explicit provider wins (trimmed + normalized via Path.GetFullPath).
        Assert.Equal(
            Path.GetFullPath(providerDir),
            WorkshopOptions.ResolveDefaultDataDirectory(
                false, false, false, _ => null, local, home, temp,
                isAndroid: true,
                androidProvider: () => $"  {providerDir}  "));

        // 2. Provider returning null/whitespace falls back to localAppData/WorkshopVault.
        Assert.Equal(
            Path.Combine(local, "WorkshopVault"),
            WorkshopOptions.ResolveDefaultDataDirectory(
                false, false, false, _ => null, local, home, temp,
                isAndroid: true,
                androidProvider: () => "   "));

        // 3. Empty localAppData falls back to homeDir/WorkshopVault.
        Assert.Equal(
            Path.Combine(home, "WorkshopVault"),
            WorkshopOptions.ResolveDefaultDataDirectory(
                false, false, false, _ => null, "", home, temp,
                isAndroid: true,
                androidProvider: () => null));

        // 4. Empty localAppData & homeDir falls back to tempPath/WorkshopVault.
        Assert.Equal(
            Path.Combine(temp, "WorkshopVault"),
            WorkshopOptions.ResolveDefaultDataDirectory(
                false, false, false, _ => null, null, "  ", temp,
                isAndroid: true,
                androidProvider: () => null));

        // 5. All empty falls back to AppContext.BaseDirectory/data.
        Assert.Equal(
            Path.Combine(AppContext.BaseDirectory, "data"),
            WorkshopOptions.ResolveDefaultDataDirectory(
                false, false, false, _ => null, null, null, "",
                isAndroid: true,
                androidProvider: () => null));
    }

    [Fact]
    public void WorkshopOptions_RegisterAndroidDefaultDataDirectoryProvider_ThreadSafeHookAndReset()
    {
        var tempRoot = Path.GetTempPath();
        var registeredDir = Path.Combine(tempRoot, "android-registered", "data");
        var local = Path.Combine(tempRoot, "local");
        var home = Path.Combine(tempRoot, "home");
        var temp = Path.Combine(tempRoot, "temp");

        WorkshopOptions.RegisterAndroidDefaultDataDirectoryProvider(() => registeredDir);
        try
        {
            Assert.Equal(
                Path.GetFullPath(registeredDir),
                WorkshopOptions.ResolveDefaultDataDirectory(
                    false, false, false, _ => null, local, home, temp,
                    isAndroid: true));

            // Desktop platforms remain unaffected by Android provider registration.
            Assert.Equal(
                Path.Combine(local, "WorkshopVault"),
                WorkshopOptions.ResolveDefaultDataDirectory(
                    true, false, false, _ => null, local, home, temp));
            Assert.Equal(
                Path.Combine(home, ".local", "share", "WorkshopVault"),
                WorkshopOptions.ResolveDefaultDataDirectory(
                    false, true, false, _ => null, "", home, temp));
        }
        finally
        {
            WorkshopOptions.RegisterAndroidDefaultDataDirectoryProvider(null);
        }

        // Clearing provider restores localAppData fallback.
        Assert.Equal(
            Path.Combine(local, "WorkshopVault"),
            WorkshopOptions.ResolveDefaultDataDirectory(
                false, false, false, _ => null, local, home, temp,
                isAndroid: true));
    }

    // -------------------------------------------------------------------------
    // 2. CredentialStoreFactory Android Registration Seam
    // -------------------------------------------------------------------------

    [Fact]
    public void CredentialStoreFactory_Android_UnregisteredOrNullProvider_IsFailClosed()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "wv-android-cred-failclosed");

        // Ensure clean unregistered state.
        CredentialStoreFactory.RegisterPlatformStoreProvider(null);

        Assert.Equal(
            "Unsupported",
            CredentialStoreFactory.ResolveDefaultBackendName(false, false, false, isAndroid: true));

        var unregistered = CredentialStoreFactory.CreateForPlatform(
            isWindows: false, isLinux: false, isMacOs: false, dataDir, isAndroid: true);
        Assert.IsType<UnsupportedCredentialStore>(unregistered);
        Assert.Null(unregistered.Load());
        Assert.False(unregistered.HasSavedLogin());
        Assert.False(CredentialStoreFactory.CheckAvailability(unregistered, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.Null(CredentialStoreFactory.GetBackendName(unregistered));

        var saveEx = Assert.Throws<WorkshopException>(() => unregistered.Save(new CredentialRecord("alice", "tok")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, saveEx.Kind);

        var snapEx = Assert.Throws<WorkshopException>(() => CredentialStoreFactory.ReadRememberSnapshot(unregistered));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, snapEx.Kind);

        // Provider returning null must also stay strictly Fail-Closed.
        var nullReturned = CredentialStoreFactory.CreateForPlatform(
            isWindows: false, isLinux: false, isMacOs: false, dataDir,
            isAndroid: true,
            androidProvider: (_, _) => null);
        Assert.IsType<UnsupportedCredentialStore>(nullReturned);
        Assert.False(CredentialStoreFactory.CheckAvailability(nullReturned, out _));
    }

    [Fact]
    public void CredentialStoreFactory_Android_RegisteredStore_WiresBackendNameAvailabilityAndStrictSnapshot()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "wv-android-cred-registered");
        var explicitPath = Path.Combine(dataDir, "custom", "login.bin");
        string? capturedDataDir = null;
        string? capturedCredPath = "sentinel";
        var fake = new FakePlatformCredentialStore
        {
            BackendName = "Android Keystore (AES-256-GCM)",
            Stored = new CredentialRecord("bob", "refresh-secret-token")
        };

        CredentialStoreFactory.RegisterPlatformStoreProvider(
            (d, c) =>
            {
                capturedDataDir = d;
                capturedCredPath = c;
                return fake;
            },
            defaultBackendName: "Android Keystore (AES-256-GCM)");

        try
        {
            Assert.Equal(
                "Android Keystore (AES-256-GCM)",
                CredentialStoreFactory.ResolveDefaultBackendName(false, false, false, isAndroid: true));

            var store = CredentialStoreFactory.CreateForPlatform(
                false, false, false, dataDir, credentialFilePath: null, isAndroid: true);
            Assert.Same(fake, store);
            Assert.Equal(dataDir, capturedDataDir);
            Assert.Null(capturedCredPath);

            var storeWithExplicitPath = CredentialStoreFactory.CreateForPlatform(
                false, false, false, dataDir, credentialFilePath: explicitPath, isAndroid: true);
            Assert.Same(fake, storeWithExplicitPath);
            Assert.Equal(explicitPath, capturedCredPath);

            Assert.Equal("Android Keystore (AES-256-GCM)", CredentialStoreFactory.GetBackendName(store));
            Assert.True(CredentialStoreFactory.CheckAvailability(store, out var reason));
            Assert.Null(reason);

            var snapshot = CredentialStoreFactory.ReadRememberSnapshot(store);
            Assert.Equal("bob", snapshot?.AccountName);
            Assert.Equal("refresh-secret-token", snapshot?.RefreshToken);
            Assert.Equal(1, fake.StrictLoadCalls);
            Assert.Equal(0, fake.LoadCalls);

            // Desktop platforms remain unaffected.
            Assert.Equal("Windows DPAPI", CredentialStoreFactory.ResolveDefaultBackendName(true, false, false, isAndroid: false));
            Assert.IsType<DpapiCredentialStore>(CredentialStoreFactory.CreateForPlatform(true, false, false, dataDir));
        }
        finally
        {
            CredentialStoreFactory.RegisterPlatformStoreProvider(null);
        }

        // Default backend name falls back when unregistered, and uses default Android label when name is omitted.
        Assert.Equal("Unsupported", CredentialStoreFactory.ResolveDefaultBackendName(false, false, false, isAndroid: true));
        CredentialStoreFactory.RegisterPlatformStoreProvider((_, _) => fake, defaultBackendName: null);
        try
        {
            Assert.Equal("Android Keystore", CredentialStoreFactory.ResolveDefaultBackendName(false, false, false, isAndroid: true));
        }
        finally
        {
            CredentialStoreFactory.RegisterPlatformStoreProvider(null);
        }
    }

    [Fact]
    public void CredentialStoreFactory_PlatformStore_PropagatesStrictErrorsAndUnavailableStatus()
    {
        // Unavailable store fails closed before LoadStrict is ever invoked.
        var unavailable = new FakePlatformCredentialStore
        {
            BackendName = "   ",
            IsAvailable = false,
            UnavailableReason = "Android Keystore is locked."
        };
        Assert.Null(CredentialStoreFactory.GetBackendName(unavailable));
        Assert.False(CredentialStoreFactory.CheckAvailability(unavailable, out var reason));
        Assert.Equal("Android Keystore is locked.", reason);

        var unavailableEx = Assert.Throws<WorkshopException>(() => CredentialStoreFactory.ReadRememberSnapshot(unavailable));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, unavailableEx.Kind);
        Assert.Contains("Android Keystore is locked.", unavailableEx.Message);
        Assert.Equal(0, unavailable.StrictLoadCalls);

        // Corrupt store: LoadStrict throws IoError and ReadRememberSnapshot propagates it (never swallows).
        var corrupt = new FakePlatformCredentialStore
        {
            IsAvailable = true,
            StrictLoadException = new WorkshopException(WorkshopErrorKind.IoError, "Corrupt keystore blob.")
        };
        var corruptEx = Assert.Throws<WorkshopException>(() => CredentialStoreFactory.ReadRememberSnapshot(corrupt));
        Assert.Equal(WorkshopErrorKind.IoError, corruptEx.Kind);
        Assert.Equal(1, corrupt.StrictLoadCalls);
        Assert.Equal(0, corrupt.LoadCalls);
    }

    // -------------------------------------------------------------------------
    // 3. Android System Symlink Canonicalization
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("/data/data", "/data/user/0")]
    [InlineData("/data/data/com.workshopvault.mobile/files/dl", "/data/user/0/com.workshopvault.mobile/files/dl")]
    [InlineData("/sdcard", "/storage/emulated/0")]
    [InlineData("/sdcard/Download/WorkshopVault", "/storage/emulated/0/Download/WorkshopVault")]
    [InlineData("/data/user/0/com.workshopvault.mobile/files", "/data/user/0/com.workshopvault.mobile/files")]
    [InlineData("/data/database/app", "/data/database/app")]
    [InlineData("/sdcard2/Download", "/sdcard2/Download")]
    public void LegacyDownloader_CanonicalizePlatformPath_AndroidSystemSymlinks(string input, string expected)
    {
        Assert.Equal(expected, LegacyDownloader.CanonicalizePlatformPath(input, isMacOs: false, isAndroid: true));
    }

    [Fact]
    public void LegacyDownloader_CanonicalizePlatformPath_PreservesLinuxAndMacOsBehavior()
    {
        // Linux leaves Android paths untouched.
        Assert.Equal(
            "/data/data/com.example/files",
            LegacyDownloader.CanonicalizePlatformPath("/data/data/com.example/files", isMacOs: false, isAndroid: false));
        Assert.Equal(
            "/sdcard/Download",
            LegacyDownloader.CanonicalizePlatformPath("/sdcard/Download", isMacOs: false, isAndroid: false));

        // macOS canonicalizes /var, /tmp, /etc when symlinked to private/*.
        Assert.Equal(
            "/private/var/folders/tmp/dl",
            LegacyDownloader.CanonicalizePlatformPath("/var/folders/tmp/dl", isMacOs: true, isAndroid: false,
                alias => alias == "/var" ? "private/var" : null));
        Assert.Equal(
            "/private/tmp/dl",
            LegacyDownloader.CanonicalizePlatformPath("/tmp/dl", isMacOs: true, isAndroid: false,
                alias => alias == "/tmp" ? "/private/tmp" : null));
        Assert.Equal(
            "/var/folders/tmp/dl",
            LegacyDownloader.CanonicalizePlatformPath("/var/folders/tmp/dl", isMacOs: true, isAndroid: false,
                _ => null));
        Assert.Equal(
            "/data/data/app",
            LegacyDownloader.CanonicalizePlatformPath("/data/data/app", isMacOs: true, isAndroid: false,
                _ => null));
    }

    // -------------------------------------------------------------------------
    // 4. O_LARGEFILE & O_PATH Flag Selection Across Architectures
    // -------------------------------------------------------------------------

    [Theory]
    // Linux/Android x86 32-bit: O_CLOEXEC(0x80000) | O_NONBLOCK(0x800) | O_NOFOLLOW(0x20000) | O_LARGEFILE(0x8000)
    [InlineData(false, Architecture.X86, false, 0x80000 | 0x800 | 0x20000 | 0x8000, 0x10000, 0x200000)]
    // Linux/Android x64 64-bit: no O_LARGEFILE
    [InlineData(false, Architecture.X64, true, 0x80000 | 0x800 | 0x20000, 0x10000, 0x200000)]
    // Linux/Android ARM32: O_NOFOLLOW(0x8000) | O_LARGEFILE(0x20000)
    [InlineData(false, Architecture.Arm, false, 0x80000 | 0x800 | 0x8000 | 0x20000, 0x4000, 0x200000)]
    // Linux/Android ARM64: O_NOFOLLOW(0x8000), no O_LARGEFILE
    [InlineData(false, Architecture.Arm64, true, 0x80000 | 0x800 | 0x8000, 0x4000, 0x200000)]
    // macOS ARM64 & x64: O_CLOEXEC(0x1000000) | O_NONBLOCK(4) | O_NOFOLLOW(0x100), O_DIRECTORY(0x100000), NEVER Linux O_PATH (0x200000 = O_SYMLINK)
    [InlineData(true, Architecture.Arm64, true, 0x1000000 | 4 | 0x100, 0x100000, 0)]
    [InlineData(true, Architecture.X64, true, 0x1000000 | 4 | 0x100, 0x100000, 0)]
    public void LegacyDownloader_UnixOpenFlags_MatchKernelAbiAcrossArchitectures(
        bool isMacOs,
        Architecture architecture,
        bool is64BitProcess,
        int expectedBaseFlags,
        int expectedDirectoryFlag,
        int expectedOPathFlag)
    {
        var baseFlags = LegacyDownloader.GetUnixBaseOpenFlags(isMacOs, architecture, is64BitProcess);
        Assert.Equal(expectedBaseFlags, baseFlags);

        var finalDirFlags = LegacyDownloader.GetUnixDirectoryOpenFlags(isMacOs, architecture, is64BitProcess, useOPath: false);
        Assert.Equal(expectedBaseFlags | expectedDirectoryFlag, finalDirFlags);

        var intermediateDirFlags = LegacyDownloader.GetUnixDirectoryOpenFlags(isMacOs, architecture, is64BitProcess, useOPath: true);
        Assert.Equal(expectedBaseFlags | expectedDirectoryFlag | expectedOPathFlag, intermediateDirFlags);
    }

    // -------------------------------------------------------------------------
    // 5. OpenUnixDirectoryChain (O_PATH + Android SELinux Anchor Fallback)
    // -------------------------------------------------------------------------

    private sealed record FakeDirHandle(string Path);

    [Fact]
    public void LegacyDownloader_OpenUnixDirectoryChain_AndroidAnchorsPastSelinuxBlockedAncestorsAndWalksRelative()
    {
        var calls = new List<(string? Parent, string Name, bool UseOPath)>();
        var disposed = new List<string>();
        var blocked = new HashSet<string>(StringComparer.Ordinal) { "/", "/data", "/data/user", "/data/user/0" };

        var handles = LegacyDownloader.OpenUnixDirectoryChain<FakeDirHandle>(
            "/data/user/0/com.workshopvault.mobile/files/downloads",
            isAndroid: true,
            (parent, name, useOPath) =>
            {
                calls.Add((parent?.Path, name, useOPath));
                var full = parent == null ? name : $"{parent.Path.TrimEnd('/')}/{name}";
                if (blocked.Contains(full)) return (null, 13); // EACCES
                return (new FakeDirHandle(full), 0);
            },
            h => disposed.Add(h.Path));

        Assert.Empty(disposed);
        Assert.Equal(
            [
                "/data/user/0/com.workshopvault.mobile",
                "/data/user/0/com.workshopvault.mobile/files",
                "/data/user/0/com.workshopvault.mobile/files/downloads"
            ],
            handles.Select(h => h.Path).ToArray());

        // Intermediate ancestors used O_PATH=true; final destination used O_PATH=false.
        Assert.Equal((null, "/data/user/0/com.workshopvault.mobile", true), calls[^3]);
        Assert.Equal(("/data/user/0/com.workshopvault.mobile", "files", true), calls[^2]);
        Assert.Equal(("/data/user/0/com.workshopvault.mobile/files", "downloads", false), calls[^1]);
    }

    [Fact]
    public void LegacyDownloader_OpenUnixDirectoryChain_AndroidRecoversWhenRootSucceedsAndDataIsBlocked()
    {
        var disposed = new List<string>();
        var blocked = new HashSet<string>(StringComparer.Ordinal) { "/data", "/data/user", "/data/user/0" };

        var handles = LegacyDownloader.OpenUnixDirectoryChain<FakeDirHandle>(
            "/data/user/0/com.workshopvault.mobile/files",
            isAndroid: true,
            (parent, name, _) =>
            {
                var full = parent == null ? name : $"{parent.Path.TrimEnd('/')}/{name}";
                if (blocked.Contains(full)) return (null, 13); // EACCES
                return (new FakeDirHandle(full), 0);
            },
            h => disposed.Add(h.Path));

        // Root handle opened during the initial attempt must be disposed before re-anchoring.
        Assert.Equal(["/"], disposed);
        Assert.Equal(
            ["/data/user/0/com.workshopvault.mobile", "/data/user/0/com.workshopvault.mobile/files"],
            handles.Select(h => h.Path).ToArray());
    }

    [Fact]
    public void LegacyDownloader_OpenUnixDirectoryChain_RejectsSymlinkEloopAndNonAndroidEacces()
    {
        var disposed = new List<string>();

        // Android: ELOOP on an in-sandbox symlink fails closed and disposes all prior handles.
        Assert.Throws<IOException>(() =>
            LegacyDownloader.OpenUnixDirectoryChain<FakeDirHandle>(
                "/data/user/0/com.app/files/evil-link/sub",
                isAndroid: true,
                (parent, name, _) =>
                {
                    var full = parent == null ? name : $"{parent.Path.TrimEnd('/')}/{name}";
                    if (full is "/" or "/data" or "/data/user" or "/data/user/0") return (null, 13); // EACCES
                    if (full == "/data/user/0/com.app/files/evil-link") return (null, 40); // ELOOP
                    return (new FakeDirHandle(full), 0);
                },
                h => disposed.Add(h.Path)));

        Assert.Equal(["/data/user/0/com.app/files", "/data/user/0/com.app"], disposed);

        // Non-Android Linux: EACCES on ancestor fails closed immediately without anchor fallback.
        var linuxCalls = 0;
        Assert.Throws<IOException>(() =>
            LegacyDownloader.OpenUnixDirectoryChain<FakeDirHandle>(
                "/data/user/0/com.app/files",
                isAndroid: false,
                (_, _, _) =>
                {
                    linuxCalls++;
                    return (null, 13);
                },
                _ => { }));
        Assert.Equal(1, linuxCalls);
    }

    // -------------------------------------------------------------------------
    // 6. AreBoundFdPathsMatching (Linux/Android FUSE VerifyBinding)
    // -------------------------------------------------------------------------

    [Theory]
    // Standard ext4 paths
    [InlineData("/data/user/0/com.workshopvault.mobile/files/dl", "/data/user/0/com.workshopvault.mobile/files/dl/.wv-legacy-1.partial", ".wv-legacy-1.partial", true)]
    // Android 11+ FUSE passthrough mount paths
    [InlineData("/mnt/pass_through/0/emulated/0/Download/WorkshopVault", "/mnt/pass_through/0/emulated/0/Download/WorkshopVault/mod.zip", "mod.zip", true)]
    [InlineData("/data/media/0/Download", "/data/media/0/Download/item-42.bin", "item-42.bin", true)]
    // Root directory parent & trailing slash normalization
    [InlineData("/", "/item.bin", "item.bin", true)]
    [InlineData("/tmp/dl/", "/tmp/dl/item.bin", "item.bin", true)]
    // Unlinked (" (deleted)") file or parent directory must be rejected
    [InlineData("/mnt/pass_through/0/emulated/0/Download", "/mnt/pass_through/0/emulated/0/Download/mod.zip (deleted)", "mod.zip", false)]
    [InlineData("/data/user/0/com.app/files/dl (deleted)", "/data/user/0/com.app/files/dl (deleted)/mod.zip", "mod.zip", false)]
    [InlineData("/tmp/dl", "/tmp/dl/mod.zip (deleted)", "mod.zip (deleted)", false)]
    // Moved to another directory, sibling prefix, subdirectory, or renamed leaf
    [InlineData("/tmp/dl", "/tmp/other/mod.zip", "mod.zip", false)]
    [InlineData("/tmp/dl", "/tmp/dl2/mod.zip", "mod.zip", false)]
    [InlineData("/tmp/dl", "/tmp/dl/sub/mod.zip", "mod.zip", false)]
    [InlineData("/tmp/dl", "/tmp/dl/other.zip", "mod.zip", false)]
    // Pseudo-inodes, empty inputs, and invalid leaf segments
    [InlineData("anon_inode:[eventfd]", "anon_inode:[eventfd]/mod.zip", "mod.zip", false)]
    [InlineData("/tmp/dl", "pipe:[12345]", "mod.zip", false)]
    [InlineData("", "/mod.zip", "mod.zip", false)]
    [InlineData("/tmp/dl", "", "mod.zip", false)]
    [InlineData("/tmp/dl", "/tmp/dl/mod.zip", "", false)]
    [InlineData("/tmp/dl", "/tmp/dl/sub/mod.zip", "sub/mod.zip", false)]
    [InlineData("/tmp/dl", "/tmp/dl/..", "..", false)]
    [InlineData("/tmp/dl", "/tmp/dl/.", ".", false)]
    public void LegacyDownloader_AreBoundFdPathsMatching_HandlesExt4FuseDeletedAndMismatches(
        string parentFdTarget,
        string fileFdTarget,
        string leaf,
        bool expected)
    {
        Assert.Equal(expected, LegacyDownloader.AreBoundFdPathsMatching(parentFdTarget, fileFdTarget, leaf));
    }

    [Fact]
    public void LegacyDownloader_AreBoundFdPathsMatching_RejectsNullInputs()
    {
        Assert.False(LegacyDownloader.AreBoundFdPathsMatching(null, "/tmp/a", "a"));
        Assert.False(LegacyDownloader.AreBoundFdPathsMatching("/tmp", null, "a"));
    }
}
