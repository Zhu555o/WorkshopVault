using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class PlatformCredentialStoreTests : IDisposable
{
    private const string LegacyTestKey = "steam-login-v1-0123456789abcdef";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wv-xplat-creds-");

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class RecordedCall(string fileName, IReadOnlyList<string> arguments, string? standardInput)
    {
        public string FileName { get; } = fileName;
        public IReadOnlyList<string> Arguments { get; } = arguments.ToArray();
        public string? StandardInput { get; } = standardInput;
    }

    private sealed class FakeProcessRunner(Func<string, IReadOnlyList<string>, string?, ProcessCommandResult> handler)
        : ISecretProcessRunner, ISecretHelperEnvironment
    {
        public List<RecordedCall> Calls { get; } = [];
        public int AvailabilityChecks { get; private set; }

        public bool CheckAvailability(out string? reason)
        {
            AvailabilityChecks++;
            reason = null;
            return true;
        }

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

    private static string ExpectedMacKey(string canonicalPath, bool fold = false) =>
        "steam-login-v2-" + Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(fold ? canonicalPath.ToUpperInvariant() : canonicalPath)))[..16];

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

        var mac = CredentialStoreFactory.CreateForPlatform(isWindows: false, isLinux: false, isMacOs: true, dataDir,
            macCaseSensitivity: _ => (0, 0), macFileSystemType: _ => "apfs");
        var mk = Assert.IsType<MacKeychainCredentialStore>(mac);
        Assert.Equal(MacKeychainCredentialStore.DefaultServiceName, mk.ServiceName);
        var linuxOtherCase = Assert.IsType<SecretServiceCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, true, false, dataDir.ToUpperInvariant()));
        Assert.NotEqual(ss.AccountKey, linuxOtherCase.AccountKey);
        Assert.NotNull(mk.LockPath);

        var other = CredentialStoreFactory.CreateForPlatform(isWindows: false, isLinux: false, isMacOs: false, dataDir);
        var unsupported = Assert.IsType<UnsupportedCredentialStore>(other);
        Assert.Null(unsupported.Load());
        Assert.False(unsupported.HasSavedLogin());
        Assert.False(unsupported.Forget());
        var ex = Assert.Throws<WorkshopException>(() => unsupported.Save(new CredentialRecord("alice", "tok")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, ex.Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MacScope_KeysAndLocksFollowNearestExistingVolume(bool sensitive)
    {
        var profiles = Directory.CreateDirectory(Path.Combine(_root.FullName, "Profiles")).FullName;
        MacKeychainCredentialStore Create(string profile)
        {
            var path = Path.Combine(profiles, profile);
            var probes = new List<string>();
            var store = Assert.IsType<MacKeychainCredentialStore>(CredentialStoreFactory.CreateForPlatform(
                false, false, true, path, macCaseSensitivity: dir =>
                {
                    probes.Add(dir);
                    Assert.True(Directory.Exists(dir));
                    return (sensitive ? 1 : 0, 0);
                }, macFileSystemType: _ => "apfs"));
            Assert.Equal("Profiles", Path.GetFileName(probes[^1]));
            var scope = Path.Combine(probes[^1], profile, "accounts", "steam-login-v1.dpapi");
            Assert.Equal(ExpectedMacKey(scope, !sensitive), store.AccountKey);
            var original = CredentialStoreFactory.BuildScopedAccountKey(Path.Combine(path, "accounts", "steam-login-v1.dpapi"));
            Assert.Equal(original, store.LegacyAccountKey);
            var root = Path.GetPathRoot(scope)!;
            var lockScope = sensitive ? scope : root + scope[root.Length..].ToLowerInvariant();
            Assert.Equal(CredentialPayloadCodec.SiblingLockPathFor(lockScope), store.LockPath);
            return store;
        }

        var work = Create("Work");
        var other = Create("work");
        var volumeComparer = sensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        Assert.Equal(!sensitive, work.AccountKey == other.AccountKey);
        Assert.Equal(!sensitive, volumeComparer.Equals(work.LockPath, other.LockPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MacScope_UnicodeEquivalentsShareKeyAndLockButKeepLexicalLegacy(bool sensitive)
    {
        var nfc = Path.Combine(_root.FullName, "caf\u00e9", "accounts", "steam-login-v1.dpapi");
        var nfd = Path.Combine(_root.FullName, "cafe\u0301", "accounts", "steam-login-v1.dpapi");
        var original = CredentialStoreFactory.BuildScopedAccountKey(nfd);
        var runner = new FakeProcessRunner((_, args, _) => args[4] == original
            ? new(0, JsonSerializer.Serialize(new CredentialRecord("prior", "token")), "")
            : new(44, "", "errSecItemNotFound"));
        MacKeychainCredentialStore Mac(string path) => Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, _root.FullName, path, runner,
                macCaseSensitivity: _ => (sensitive ? 1 : 0, 0), macFileSystemType: _ => "apfs"));
        SecretServiceCredentialStore Linux(string path) => Assert.IsType<SecretServiceCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, true, false, _root.FullName, path));

        var composed = Mac(nfc);
        var decomposed = Mac(nfd);
        Assert.Equal(composed.AccountKey, decomposed.AccountKey);
        Assert.Equal(composed.LockPath, decomposed.LockPath);
        Assert.Equal(original, decomposed.LegacyAccountKey);
        Assert.Equal("prior", decomposed.Load()?.AccountName);
        Assert.Equal(original, Linux(nfd).AccountKey);
        Assert.NotEqual(Linux(nfc).AccountKey, Linux(nfd).AccountKey);
    }

    [Theory]
    [InlineData("Stra\u00DFe", "STRA\u1E9EE", "STRASSE")]
    [InlineData("ma\u017Fe", "MASE", "mase")]
    [InlineData("\uFB03", "FFI", "ffi")]
    [InlineData("\u03C2", "\u03A3", "\u03C3")]
    [InlineData("\u1FC3", "\u0397\u0399", "\u03B7\u03B9")]
    [InlineData("\U00010400", "\U00010428", "\U00010428")]
    public void MacScope_FullFoldSharesKeyAndMarkerOnlyOnInsensitiveVolumes(string first, string second, string third)
    {
        MacKeychainCredentialStore Open(string name, bool sensitive) => Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, Path.Combine(_root.FullName, name),
                macCaseSensitivity: _ => (sensitive ? 1 : 0, 0), macFileSystemType: _ => "apfs"));

        var scope = Open(first, false);
        foreach (var alternate in new[] { second, third })
        {
            var other = Open(alternate, false);
            Assert.Equal(scope.AccountKey, other.AccountKey);
            Assert.Equal(scope.MigrationMarkerPath, other.MigrationMarkerPath);
            Assert.NotEqual(scope.LegacyAccountKey, other.LegacyAccountKey);
            Assert.NotEqual(Open(first, true).AccountKey, Open(alternate, true).AccountKey);
            var linux = Assert.IsType<SecretServiceCredentialStore>(CredentialStoreFactory.CreateForPlatform(
                false, true, false, Path.Combine(_root.FullName, alternate)));
            Assert.Equal(other.LegacyAccountKey, linux.AccountKey);
        }
    }

    [Fact]
    public void MacScope_CanonicalFoldKeepsCompatibilityAndTurkicDistinctions()
    {
        string Key(string name) => Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, Path.Combine(_root.FullName, name),
                macCaseSensitivity: _ => (0, 0), macFileSystemType: _ => "apfs")).AccountKey;

        Assert.Equal(Key("\u212A"), Key("k"));
        Assert.Equal(Key("\u0130"), Key("i\u0307"));
        Assert.Equal(Key("\u13A0"), Key("\uAB70"));
        Assert.NotEqual(Key("i"), Key("\u0131"));
        Assert.NotEqual(Key("i"), Key("\u0130"));
        Assert.NotEqual(Key("k"), Key("\uFF2B"));
    }

    [Fact]
    public void MacKeychain_FullFoldRetirementSurvivesDeniedCleanupAndReopen()
    {
        var entries = new Dictionary<string, string>();
        var denied = new HashSet<string>();
        var runner = KeychainWithEntries(entries, denied);
        MacKeychainCredentialStore Open(string name) => Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, Path.Combine(_root.FullName, name),
                processRunner: runner, macCaseSensitivity: _ => (0, 0), macFileSystemType: _ => "apfs"));

        var old = new CredentialRecord("prior", "old-token");
        var next = new CredentialRecord("current", "new-token");
        var original = Open("Stra\u00DFe");
        var legacy = original.LegacyAccountKey!;
        entries[legacy] = JsonSerializer.Serialize(old);
        denied.Add(legacy);
        original.Save(next, old, checkExpectedPrevious: true);
        var other = Open("STRA\u1E9EE");
        Assert.True(CredentialPayloadCodec.Matches(next, other.Load()));
        Assert.Contains(legacy, File.ReadAllText(other.MigrationMarkerPath));
        Assert.True(other.ForgetMatching(next));
        Assert.Throws<WorkshopException>(() => Open("STRASSE").Forget());
        denied.Clear();
        Assert.True(Open("STRASSE").Forget());
        Assert.Empty(entries);

        foreach (var spelling in new[] { "Stra\u00DFe", "STRA\u1E9EE", "STRASSE" })
        {
            var reopened = Open(spelling);
            entries[reopened.LegacyAccountKey!] = JsonSerializer.Serialize(old);
            runner.Calls.Clear();
            Assert.Null(reopened.Load());
            Assert.Equal(original.AccountKey, Assert.Single(runner.Calls).Arguments[4]);
        }
    }

    [Theory]
    [InlineData(-1, 13)]
    [InlineData(-1, 0)]
    [InlineData(2, 0)]
    public void MacScope_UnknownOrDeniedVolumeNeverGuessesAKey(int value, int error)
    {
        var runner = new FakeProcessRunner((_, _, _) => throw new InvalidOperationException());
        var store = CredentialStoreFactory.CreateForPlatform(false, false, true, _root.FullName,
            processRunner: runner,
            macCaseSensitivity: dir => Path.GetFileName(dir) == _root.Name ? (value, error) : (1, 0),
            macFileSystemType: _ => "apfs");
        Assert.Null(store.Load());
        Assert.Throws<WorkshopException>(() => CredentialStoreFactory.VerifyRememberAvailable(store));
        Assert.Throws<WorkshopException>(() => store.Save(new("alice", "token")));
        Assert.Throws<WorkshopException>(() => store.Forget());
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void MacScope_CaseDistinctLinksUseTheirPhysicalTargetsForKeysAndLocks()
    {
        var upper = _root.CreateSubdirectory("Work").FullName;
        var lower = _root.CreateSubdirectory("work").FullName;
        var first = _root.CreateSubdirectory("DiskA").FullName;
        var second = _root.CreateSubdirectory("DiskB").FullName;
        MacKeychainCredentialStore Open(string path) => Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, path,
                macCaseSensitivity: dir => Path.GetFileName(dir) is "DiskA" or "DiskB" ? (0, 0) : (1, 0),
                macLinkTarget: dir => Path.GetFileName(dir) switch { "Work" => first, "work" => second, _ => null },
                macFileSystemType: _ => "apfs"));

        var work = Open(upper);
        var other = Open(lower);
        Assert.NotEqual(work.AccountKey, other.AccountKey);
        Assert.NotEqual(work.LockPath, other.LockPath);
        Assert.Equal((Open(first).AccountKey, Open(first).LockPath), (work.AccountKey, work.LockPath));
        Assert.Equal((Open(second).AccountKey, Open(second).LockPath), (other.AccountKey, other.LockPath));
        using var held = CredentialPayloadCodec.AcquireLock(work.LockPath);
        using var independent = CredentialPayloadCodec.AcquireLock(other.LockPath);
        Assert.Throws<WorkshopException>(() => CredentialPayloadCodec.AcquireLock(Open(first).LockPath));
    }

    [Fact]
    public void MacScope_MountNameKeepsParentCaseAndOnlyDescendantsFold()
    {
        string? physicalParent = null;
        MacKeychainCredentialStore Open(string mount, string profile)
        {
            var path = Path.Combine(_root.CreateSubdirectory(mount).FullName, profile);
            return Assert.IsType<MacKeychainCredentialStore>(CredentialStoreFactory.CreateForPlatform(
                false, false, true, path, macCaseSensitivity: dir =>
                {
                    if (Path.GetFileName(dir) == _root.Name) physicalParent = dir;
                    return Path.GetFileName(dir) is "Volume" or "volume" ? (0, 0) : (1, 0);
                }, macFileSystemType: _ => "apfs"));
        }

        var first = Open("Volume", "Work");
        var alias = Open("Volume", "work");
        var other = Open("volume", "Work");
        Assert.Equal(ExpectedMacKey(
            Path.Combine(physicalParent!, "Volume", "WORK", "ACCOUNTS", "STEAM-LOGIN-V1.DPAPI")), first.AccountKey);
        Assert.Equal(first.AccountKey, alias.AccountKey);
        Assert.Equal(first.LockPath, alias.LockPath, ignoreCase: true);
        Assert.NotEqual(first.AccountKey, other.AccountKey);
        Assert.NotEqual(first.LockPath, other.LockPath);
    }

    [Theory]
    [InlineData("dangling")]
    [InlineData("loop")]
    [InlineData("file")]
    public void MacScope_InvalidAncestorsDisableStorage(string fault)
    {
        var path = Path.Combine(_root.FullName, "Source");
        if (fault == "file") File.WriteAllText(path, "ordinary file");
        else Directory.CreateDirectory(path);
        var store = CredentialStoreFactory.CreateForPlatform(false, false, true, path,
            macCaseSensitivity: _ => (0, 0),
            macLinkTarget: dir => Path.GetFileName(dir) != "Source" ? null : fault switch
            {
                "dangling" => Path.Combine(_root.FullName, "missing"),
                "loop" => path,
                _ => null
            },
            macFileSystemType: _ => "apfs");
        Assert.IsType<UnsupportedCredentialStore>(store);
        Assert.Throws<WorkshopException>(() => CredentialStoreFactory.VerifyRememberAvailable(store));
        Assert.Throws<WorkshopException>(() => store.Forget());
    }

    [Fact]
    public void MacScope_UnixDirectoryLinksResolveAndDanglingLinksFailClosed()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = _root.CreateSubdirectory("target").FullName;
        var link = Path.Combine(_root.FullName, "link");
        Directory.CreateSymbolicLink(link, "target");
        ICredentialStore Open(string path) =>
            CredentialStoreFactory.CreateForPlatform(false, false, true, path,
                macCaseSensitivity: _ => (1, 0), macFileSystemType: _ => "apfs");
        var direct = Assert.IsType<MacKeychainCredentialStore>(Open(target));
        var alias = Assert.IsType<MacKeychainCredentialStore>(Open(link));
        Assert.Equal((direct.AccountKey, direct.LockPath), (alias.AccountKey, alias.LockPath));
        Directory.Delete(target);
        Assert.IsType<UnsupportedCredentialStore>(Open(link));
    }

    [Theory]
    [InlineData("apfs")]
    [InlineData("hfs")]
    public void MacScope_CaseSensitiveApfsAndHfs_UseNfcOnlyAndPreserveCaseAndIgnorables(string fsType)
    {
        MacKeychainCredentialStore Open(string name) => Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, Path.Combine(_root.FullName, name),
                macCaseSensitivity: _ => (1, 0), macFileSystemType: _ => fsType));

        // Canonical NFC/NFD equivalents share a key and lock on both case-sensitive APFS and HFS+.
        var composed = Open("caf\u00e9");
        var decomposed = Open("cafe\u0301");
        Assert.Equal(composed.AccountKey, decomposed.AccountKey);
        Assert.Equal(composed.LockPath, decomposed.LockPath);

        // Case differences, sharp-s, and HFS+ ignorable characters remain distinct on case-sensitive volumes.
        Assert.NotEqual(Open("Work").AccountKey, Open("work").AccountKey);
        Assert.NotEqual(Open("Stra\u00DFe").AccountKey, Open("STRASSE").AccountKey);
        Assert.NotEqual(Open("Ab").AccountKey, Open("A\u200Cb").AccountKey);
    }

    [Theory]
    [InlineData(0, "hfs")]
    [InlineData(0, "HFS")]
    [InlineData(0, "exfat")]
    [InlineData(1, "exfat")]
    [InlineData(0, "msdos")]
    [InlineData(0, "smbfs")]
    [InlineData(1, "smbfs")]
    [InlineData(1, "nfs")]
    [InlineData(0, "fusefs")]
    [InlineData(0, "")]
    [InlineData(1, "")]
    [InlineData(0, null)]
    [InlineData(1, null)]
    public void MacScope_UnsupportedOrFailedFileSystemProbe_FailsClosedWithoutTouchingKeychain(int sensitivity, string? fsType)
    {
        var mountDir = _root.CreateSubdirectory("MountedVolume").FullName;
        var runner = new FakeProcessRunner((_, _, _) => throw new InvalidOperationException());
        var store = CredentialStoreFactory.CreateForPlatform(false, false, true, mountDir,
            processRunner: runner,
            macCaseSensitivity: dir => Path.GetFileName(dir) == "MountedVolume" ? (sensitivity, 0) : (0, 0),
            macFileSystemType: dir => Path.GetFileName(dir) == "MountedVolume" ? fsType : "apfs");

        var unsupported = Assert.IsType<UnsupportedCredentialStore>(store);
        Assert.Null(unsupported.Load());
        Assert.False(unsupported.HasSavedLogin());
        Assert.False(unsupported.ForgetMatching(new("alice", "token")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported,
            Assert.Throws<WorkshopException>(() => CredentialStoreFactory.VerifyRememberAvailable(unsupported)).Kind);
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported,
            Assert.Throws<WorkshopException>(() => unsupported.Save(new("alice", "token"))).Kind);
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported,
            Assert.Throws<WorkshopException>(() => unsupported.Forget()).Kind);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void MacScope_CrossVolumeSymlinks_BetweenApfsAndHfs_FollowTargetVolumeSemantics()
    {
        var apfsVol = _root.CreateSubdirectory("ApfsVol").FullName;
        var hfsSensitiveVol = _root.CreateSubdirectory("HfsSensitive").FullName;
        var hfsInsensitiveVol = _root.CreateSubdirectory("HfsInsensitive").FullName;

        var apfsTarget = Directory.CreateDirectory(Path.Combine(apfsVol, "Target")).FullName;
        var hfsSensitiveTarget = Directory.CreateDirectory(Path.Combine(hfsSensitiveVol, "Target")).FullName;
        var hfsInsensitiveTarget = Directory.CreateDirectory(Path.Combine(hfsInsensitiveVol, "Target")).FullName;

        var linkOnApfsToHfsSensitive = Directory.CreateDirectory(Path.Combine(apfsVol, "LinkToHfsSens")).FullName;
        var linkOnHfsSensitiveToApfs = Directory.CreateDirectory(Path.Combine(hfsSensitiveVol, "LinkToApfs")).FullName;
        var linkOnApfsToHfsInsensitive = Directory.CreateDirectory(Path.Combine(apfsVol, "LinkToHfsInsens")).FullName;
        var linkOnHfsInsensitiveToApfs = Directory.CreateDirectory(Path.Combine(hfsInsensitiveVol, "LinkToApfsFromInsens")).FullName;

        static string NormalizeMacAlias(string path)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            foreach (var alias in new[] { "/var", "/tmp", "/etc" })
            {
                var priv = "/private" + alias;
                if (full.Equals(priv, StringComparison.Ordinal)
                    || full.StartsWith(priv + "/", StringComparison.Ordinal))
                {
                    return full["/private".Length..];
                }
            }
            return full;
        }

        static bool IsUnder(string candidate, string volumeRoot)
        {
            var full = NormalizeMacAlias(candidate);
            var root = NormalizeMacAlias(volumeRoot);
            return full.Equals(root, StringComparison.Ordinal)
                || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        (long Value, int Error) CaseProbe(string dir)
        {
            if (IsUnder(dir, hfsSensitiveVol)) return (1, 0);
            if (IsUnder(dir, hfsInsensitiveVol)) return (0, 0);
            return (0, 0);
        }

        string? FsProbe(string dir)
        {
            if (IsUnder(dir, hfsSensitiveVol)) return "hfs";
            if (IsUnder(dir, hfsInsensitiveVol)) return "hfs";
            return "apfs";
        }

        string? LinkProbe(string dir) => Path.GetFileName(dir) switch
        {
            "LinkToHfsSens" => hfsSensitiveTarget,
            "LinkToApfs" => apfsTarget,
            "LinkToHfsInsens" => hfsInsensitiveTarget,
            "LinkToApfsFromInsens" => apfsTarget,
            _ => null
        };

        ICredentialStore Open(string path) => CredentialStoreFactory.CreateForPlatform(
            false, false, true, path,
            macCaseSensitivity: CaseProbe,
            macLinkTarget: LinkProbe,
            macFileSystemType: FsProbe);

        // APFS (case-insensitive) -> HFS+ (case-sensitive): adopts target case-sensitive NFC-only rules.
        var viaApfsWork = Assert.IsType<MacKeychainCredentialStore>(Open(Path.Combine(linkOnApfsToHfsSensitive, "Work")));
        var viaApfsLower = Assert.IsType<MacKeychainCredentialStore>(Open(Path.Combine(linkOnApfsToHfsSensitive, "work")));
        var directHfsWork = Assert.IsType<MacKeychainCredentialStore>(Open(Path.Combine(hfsSensitiveTarget, "Work")));
        Assert.Equal((directHfsWork.AccountKey, directHfsWork.LockPath), (viaApfsWork.AccountKey, viaApfsWork.LockPath));
        Assert.NotEqual(viaApfsWork.AccountKey, viaApfsLower.AccountKey);
        Assert.NotEqual(
            Assert.IsType<MacKeychainCredentialStore>(Open(Path.Combine(linkOnApfsToHfsSensitive, "Stra\u00DFe"))).AccountKey,
            Assert.IsType<MacKeychainCredentialStore>(Open(Path.Combine(linkOnApfsToHfsSensitive, "STRASSE"))).AccountKey);
        Assert.Equal(
            Assert.IsType<MacKeychainCredentialStore>(Open(Path.Combine(linkOnApfsToHfsSensitive, "caf\u00e9"))).AccountKey,
            Assert.IsType<MacKeychainCredentialStore>(Open(Path.Combine(linkOnApfsToHfsSensitive, "cafe\u0301"))).AccountKey);

        // HFS+ (case-sensitive) -> APFS (case-insensitive): adopts target APFS full case-folding rules.
        var viaHfsSharpS = Assert.IsType<MacKeychainCredentialStore>(Open(Path.Combine(linkOnHfsSensitiveToApfs, "Stra\u00DFe")));
        var viaHfsStrasse = Assert.IsType<MacKeychainCredentialStore>(Open(Path.Combine(linkOnHfsSensitiveToApfs, "STRASSE")));
        var directApfsSharpS = Assert.IsType<MacKeychainCredentialStore>(Open(Path.Combine(apfsTarget, "Stra\u00DFe")));
        Assert.Equal((directApfsSharpS.AccountKey, directApfsSharpS.LockPath), (viaHfsSharpS.AccountKey, viaHfsSharpS.LockPath));
        Assert.Equal((viaHfsSharpS.AccountKey, viaHfsSharpS.LockPath), (viaHfsStrasse.AccountKey, viaHfsStrasse.LockPath));

        // APFS -> HFS+ (case-insensitive) fails closed.
        var toLegacyHfs = Assert.IsType<UnsupportedCredentialStore>(Open(Path.Combine(linkOnApfsToHfsInsensitive, "Work")));
        Assert.Throws<WorkshopException>(() => toLegacyHfs.Forget());

        // HFS+ (case-insensitive) -> APFS fails closed while traversing the unsupported volume.
        var fromLegacyHfs = Assert.IsType<UnsupportedCredentialStore>(Open(Path.Combine(linkOnHfsInsensitiveToApfs, "Work")));
        Assert.Throws<WorkshopException>(() => fromLegacyHfs.Forget());
    }

    [Fact]
    public void MacScope_ExtractNullTerminatedAscii_ValidatesStatFsTypeNameBuffer()
    {
        var apfs = new byte[16];
        Encoding.ASCII.GetBytes("apfs", apfs);
        Assert.Equal("apfs", CredentialStoreFactory.ExtractNullTerminatedAscii(apfs));

        var hfs = new byte[16];
        Encoding.ASCII.GetBytes("hfs", hfs);
        Assert.Equal("hfs", CredentialStoreFactory.ExtractNullTerminatedAscii(hfs));

        var maxLen = new byte[16];
        Encoding.ASCII.GetBytes("abcdefghijklmno", maxLen);
        Assert.Equal("abcdefghijklmno", CredentialStoreFactory.ExtractNullTerminatedAscii(maxLen));

        // Missing NUL terminator, empty buffer, or non-printable bytes fail closed.
        Assert.Null(CredentialStoreFactory.ExtractNullTerminatedAscii(Encoding.ASCII.GetBytes("0123456789abcdef")));
        Assert.Null(CredentialStoreFactory.ExtractNullTerminatedAscii(new byte[16]));
        Assert.Null(CredentialStoreFactory.ExtractNullTerminatedAscii([(byte)'a', 0x7F, 0]));
        Assert.Null(CredentialStoreFactory.ExtractNullTerminatedAscii([(byte)'a', 0x01, 0]));
    }

    [Fact]
    public void MacScope_NativeProbeAgreesWithTemporaryVolume()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var fsType = CredentialStoreFactory.MacFileSystemType(_root.FullName);
        Assert.False(string.IsNullOrWhiteSpace(fsType));
        Assert.Equal("apfs", fsType, StringComparer.OrdinalIgnoreCase);

        var path = Directory.CreateDirectory(Path.Combine(_root.FullName, "Work")).FullName;
        var other = Path.Combine(_root.FullName, "work");
        var first = Assert.IsType<MacKeychainCredentialStore>(CredentialStoreFactory.CreateDefault(path));
        var second = Assert.IsType<MacKeychainCredentialStore>(CredentialStoreFactory.CreateDefault(other));
        Assert.Equal(Directory.Exists(other), first.AccountKey == second.AccountKey);
        using var held = CredentialPayloadCodec.AcquireLock(first.LockPath);
        if (Directory.Exists(other))
            Assert.Throws<WorkshopException>(() => CredentialPayloadCodec.AcquireLock(second.LockPath));
        else
            CredentialPayloadCodec.AcquireLock(second.LockPath)!.Dispose();

        var sharpS = Directory.CreateDirectory(Path.Combine(_root.FullName, "Stra\u00DFe")).FullName;
        var strasse = Path.Combine(_root.FullName, "STRASSE");
        var firstSharp = Assert.IsType<MacKeychainCredentialStore>(CredentialStoreFactory.CreateDefault(sharpS));
        var secondSharp = Assert.IsType<MacKeychainCredentialStore>(CredentialStoreFactory.CreateDefault(strasse));
        Assert.Equal(Directory.Exists(strasse), firstSharp.AccountKey == secondSharp.AccountKey);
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
                "search" => stored == null
                    ? new ProcessCommandResult(0, "", "")
                    : new ProcessCommandResult(0, "", "[/org/freedesktop/secrets/collection/login/1]\nlabel = WorkshopVault Steam Login\nattribute.application = WorkshopVault\nattribute.service = WorkshopVault\nattribute.account = steam-login-v1-test\n"),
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
            Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.Save(creds)).Kind);
            Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.Forget()).Kind);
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
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, Assert.Throws<WorkshopException>(() => store.Forget()).Kind);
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
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, Assert.Throws<WorkshopException>(() => dbusStore.Forget()).Kind);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SecretService_InvalidLookupBytesBlockPreflightAndMatchingWrites(bool invalidUtf8)
    {
        var expected = new CredentialRecord("alice", invalidUtf8 ? "\uFFFD" : "token");
        var json = JsonSerializer.Serialize(expected).Replace("\\uFFFD", "\uFFFD", StringComparison.Ordinal);
        var padded = json + new string(' ', 65536 - Encoding.UTF8.GetByteCount(json));
        var result = invalidUtf8
            ? RunHelper("""
                $bytes = [Text.Encoding]::ASCII.GetBytes('{"AccountName":"alice","RefreshToken":"?"}')
                $bytes[$bytes.Length - 3] = 255
                [Console]::OpenStandardOutput().Write($bytes, 0, $bytes.Length)
                """, """printf '{"AccountName":"alice","RefreshToken":"\377"}'""", TimeSpan.FromSeconds(15))
            : RunHelper("[Console]::Write([Console]::In.ReadToEnd())", "cat", TimeSpan.FromSeconds(15), padded + "\n");
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.StandardError);
        Assert.False(result.StandardOutputTruncated);
        Assert.Equal(invalidUtf8, result.StandardOutputInvalidUtf8);
        if (!invalidUtf8) Assert.Equal(65537, Encoding.UTF8.GetByteCount(result.StandardOutput));

        var runner = new FakeProcessRunner((_, _, _) => result);
        var store = new SecretServiceCredentialStore(lockPath: Path.Combine(_root.FullName, "login.lock"), processRunner: runner);
        Assert.Null(store.Load());
        Assert.Equal(WorkshopErrorKind.IoError,
            Assert.Throws<WorkshopException>(() => CredentialStoreFactory.ReadRememberSnapshot(store)).Kind);
        Assert.Equal(WorkshopErrorKind.IoError,
            Assert.Throws<WorkshopException>(() => CredentialStoreFactory.VerifyRememberAvailable(store)).Kind);
        Assert.Equal(WorkshopErrorKind.IoError,
            Assert.Throws<WorkshopException>(() => store.Save(new("alice", "new"), expected, checkExpectedPrevious: true)).Kind);
        Assert.False(store.ForgetMatching(expected));
        Assert.Equal(5, runner.Calls.Count);
        Assert.All(runner.Calls, call => Assert.Equal("lookup", call.Arguments[0]));

        // A real U+FFFD and JSON whitespace within the raw byte limit remain valid.
        result = new(0, padded[..^1] + "\n", "");
        Assert.Equal(expected.RefreshToken, CredentialStoreFactory.ReadRememberSnapshot(store)?.RefreshToken);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "{bad")]
    [InlineData(false, "{}")]
    [InlineData(false, "oversized")]
    [InlineData(true, "")]
    [InlineData(true, "{bad")]
    [InlineData(true, "{}")]
    [InlineData(true, "oversized")]
    [InlineData(true, "not-hex")]
    [InlineData(true, "7B7D")]
    [InlineData(false, "{\"AccountName\":\" \",\"RefreshToken\":\"PRIVATE\"}")]
    public void Remember_CorruptLookupRejectsPreflightAndLockedSave(bool mac, string output)
    {
        if (output == "oversized")
        {
            var overhead = JsonSerializer.Serialize(new CredentialRecord("alice", "")).Length;
            output = JsonSerializer.Serialize(new CredentialRecord("alice", new string('x', 70_000 - overhead)));
            Assert.Equal(70_000, Encoding.UTF8.GetByteCount(output));
        }
        var runner = new FakeProcessRunner((_, args, _) => args[0] switch
        {
            "lookup" or "find-generic-password" => new(0, output, ""),
            "search" => new(0, "[/1]", ""),
            _ => new(0, "", "")
        });
        var lockPath = Path.Combine(_root.FullName, "login.lock");
        ICredentialStore store = mac
            ? new MacKeychainCredentialStore(lockPath: lockPath, processRunner: runner)
            : new SecretServiceCredentialStore(lockPath: lockPath, processRunner: runner);
        Assert.Null(store.Load());
        var preflight = Assert.Throws<WorkshopException>(() => CredentialStoreFactory.ReadRememberSnapshot(store));
        var verify = Assert.Throws<WorkshopException>(() => CredentialStoreFactory.VerifyRememberAvailable(store));
        var save = Assert.Throws<WorkshopException>(() =>
            store.Save(new("alice", "test"), expectedPrevious: null, checkExpectedPrevious: true));
        foreach (var error in new[] { preflight, verify, save })
        {
            Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
            Assert.Null(error.InnerException);
            if (output.Length > 0) Assert.DoesNotContain(output, error.ToString());
            Assert.DoesNotContain("PRIVATE", error.ToString());
        }
        Assert.Equal(2, runner.AvailabilityChecks);
        Assert.Equal(4, runner.Calls.Count);
        Assert.All(runner.Calls, call => Assert.Equal(mac ? "find-generic-password" : "lookup", call.Arguments[0]));
        Assert.True(store.Forget());
        Assert.DoesNotContain(runner.Calls, call => call.Arguments[0] is "store" or "-i");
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
    public void HelperFailure_NeverInterpolatesRawJsonEscapedOrHexEncodedRefreshToken()
    {
        var token = "tok+\"slash\\end";
        var jsonEscaped = JsonSerializer.Serialize(token)[1..^1];
        var upperHex = Convert.ToHexString(Encoding.UTF8.GetBytes(token));
        var lowerHex = upperHex.ToLowerInvariant();
        var fullHex = Convert.ToHexString(Encoding.UTF8.GetBytes("{\"AccountName\":\"alice\"}"));

        var stderr = $"err raw={token} json={jsonEscaped} hexU={upperHex} hexL={lowerHex} full={fullHex}";
        foreach (var keychain in new[] { false, true })
        {
            var result = new ProcessCommandResult(1, "", stderr);
            var generic = CredentialPayloadCodec.HelperFailure("save", result with { StandardError = "" }, keychain);
            Assert.Equal(generic.Message, CredentialPayloadCodec.HelperFailure("save", result, keychain).Message);
        }
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("store")]
    [InlineData("search")]
    [InlineData("clear")]
    [InlineData("find-generic-password")]
    [InlineData("delete-generic-password")]
    [InlineData("-i")]
    public void Helpers_RejectMultilineDiagnosticsWithoutLeakingContinuations(string operation)
    {
        AssertHelperRejected(operation, new(1, "SYNTHETIC_STDOUT", "denied\nSYNTHETIC_CONTINUATION\n1234567890123456"));
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("store")]
    [InlineData("search")]
    [InlineData("clear")]
    [InlineData("find-generic-password")]
    [InlineData("delete-generic-password")]
    [InlineData("-i")]
    public void Helpers_RejectTruncatedSuccessDiagnostics(string operation)
    {
        AssertHelperRejected(operation, new(0, "match", " ", StandardErrorTruncated: true));
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("find-generic-password")]
    public void Helpers_RejectTruncatedReadOutput(string operation)
    {
        var valid = JsonSerializer.Serialize(new CredentialRecord("alice", "SYNTHETIC_STDOUT"));
        AssertHelperRejected(operation, new(0, valid, "", StandardOutputTruncated: true));
    }

    [Fact]
    public void MacKeychain_TruncatedExit44CannotConfirmAbsenceOrTriggerFallback()
    {
        var result = new ProcessCommandResult(44, "", "errSecItemNotFound", StandardErrorTruncated: true);
        AssertHelperRejected("delete-generic-password", result);
        var runner = new FakeProcessRunner((_, _, _) => result);
        var store = new MacKeychainCredentialStore(processRunner: runner) { LegacyAccountKey = LegacyTestKey };
        Assert.Null(store.Load());
        Assert.Single(runner.Calls);
        Assert.Throws<WorkshopException>(() => store.Save(new("alice", "token"), null, checkExpectedPrevious: true));
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, call => Assert.Equal(store.AccountKey, call.Arguments[4]));
    }

    private static void AssertHelperRejected(string operation, ProcessCommandResult result)
    {
        var runner = new FakeProcessRunner((_, args, _) => args[0] == operation ? result : new(0, "[/1]", ""));
        var linux = new SecretServiceCredentialStore(processRunner: runner);
        var mac = new MacKeychainCredentialStore(processRunner: runner);
        var ex = Assert.Throws<WorkshopException>(() =>
        {
            switch (operation)
            {
                case "lookup": linux.LoadUnlocked(requireAvailable: true); break;
                case "store": linux.Save(new("alice", "test")); break;
                case "search" or "clear": linux.Forget(); break;
                case "find-generic-password": mac.LoadUnlocked(requireAvailable: true); break;
                case "delete-generic-password": mac.Forget(); break;
                case "-i": mac.Save(new("alice", "test")); break;
            }
        });
        Assert.Equal(operation, runner.Calls.Last().Arguments[0]);
        var expectedKind = operation == "lookup" && result.StandardOutputTruncated
            ? WorkshopErrorKind.IoError : WorkshopErrorKind.PlatformNotSupported;
        Assert.Equal(expectedKind, ex.Kind);
        Assert.DoesNotContain("SYNTHETIC", ex.ToString());
        Assert.DoesNotContain("1234567890123456", ex.ToString());
    }

    [Fact]
    public void MacKeychain_ExitZeroRequiresCleanLookupAndOnlyKnownDeleteConfirmation()
    {
        var result = new ProcessCommandResult(0, "", "security: Operation was denied.");
        var mac = new MacKeychainCredentialStore(processRunner: new FakeProcessRunner((_, _, _) => result));
        Assert.Throws<WorkshopException>(() => mac.LoadUnlocked(requireAvailable: true));
        Assert.Null(mac.Load());
        Assert.Throws<WorkshopException>(() => mac.Forget());
        result = new(0, "keychain: \"login.keychain-db\"\nclass: \"genp\"\nattributes:\n", "password has been deleted.\n");
        Assert.True(mac.Forget());
        result = result with { StandardError = result.StandardError + "security: Operation was denied." };
        Assert.Throws<WorkshopException>(() => mac.Forget());
    }

    [Fact]
    public void SiblingLockPathFor_HandlesNormalAndRootPaths()
    {
        var normalFile = Path.Combine(_root.FullName, "accounts", "steam-login-v1.dpapi");
        Assert.Equal(
            OperatingSystem.IsWindows()
                ? Path.Combine(_root.FullName, "accounts.wv-login.lock")
                : Path.Combine(_root.FullName, "accounts", ".wv-login.lock"),
            CredentialPayloadCodec.SiblingLockPathFor(normalFile));

        var rootDir = Path.GetPathRoot(Path.GetFullPath(_root.FullName))!;
        var rootFile = Path.Combine(rootDir, "steam-login-v1.dpapi");
        var rootLock = CredentialPayloadCodec.SiblingLockPathFor(rootFile);
        Assert.NotNull(rootLock);
        Assert.Equal(Path.Combine(rootDir, ".wv-login.lock"), rootLock);
        Assert.True(Path.IsPathFullyQualified(rootLock!));
        Assert.Equal(Path.Combine(rootDir, ".wv-login.lock"), new DpapiCredentialStore(rootFile).LockPath);
    }

    [Fact]
    public void Save_RejectsOversizedSerializedPayloadBeforeInvokingSecretTool()
    {
        var runner = new FakeProcessRunner((_, _, _) => new(0, "", ""));
        var store = new SecretServiceCredentialStore(processRunner: runner);
        var ex = Assert.Throws<WorkshopException>(() => store.Save(new("a", new string('x', 65536))));
        Assert.Equal(WorkshopErrorKind.InvalidArgument, ex.Kind);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void SecretService_EnforcesExactSerializedByteBoundaryBeforeOverwritingLogin()
    {
        string? stored = null;
        var runner = new FakeProcessRunner((_, args, input) =>
        {
            if (args[0] == "store") stored = input;
            return new(0, stored ?? "", "");
        });
        var store = new SecretServiceCredentialStore(processRunner: runner);
        const string name = "测试";
        var overhead = JsonSerializer.SerializeToUtf8Bytes(new { AccountName = name, RefreshToken = "" }).Length;
        var fits = new CredentialRecord(name, new string('a', 8191 - overhead));
        store.Save(fits);
        Assert.Equal(8191, Encoding.UTF8.GetByteCount(Assert.Single(runner.Calls).StandardInput!));
        foreach (var extra in new[] { "a", new string('b', 900) })
        {
            var ex = Assert.Throws<WorkshopException>(() =>
                store.Save(new(name, fits.RefreshToken + extra), fits, checkExpectedPrevious: true));
            Assert.Equal(WorkshopErrorKind.InvalidArgument, ex.Kind);
            Assert.Single(runner.Calls);
        }
        Assert.Equal(fits.RefreshToken, store.Load()?.RefreshToken);
    }

    [Fact]
    public void SecretService_ExitZeroWithTruncationDiagnosticFailsSave()
    {
        var runner = new FakeProcessRunner((_, _, _) => new(0, "", "secret-tool: password is too long"));
        var store = new SecretServiceCredentialStore(processRunner: runner);
        var error = Assert.Throws<WorkshopException>(() => store.Save(new("alice", "abc")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, error.Kind);
        Assert.Contains("password is too long", error.Message);
    }

    [Fact]
    public void MacKeychain_LimitsEntireEscapedCommandInUtf8IncludingNewline()
    {
        var runner = new FakeProcessRunner((_, _, _) => new(0, "", ""));
        var credentials = new CredentialRecord("a", "b");
        const string service = "服务\\\"";
        new MacKeychainCredentialStore(service, processRunner: runner).Save(credentials);
        int padding = 4094 - Encoding.UTF8.GetByteCount(Assert.Single(runner.Calls).StandardInput!);
        string fits = service + new string('x', padding);
        new MacKeychainCredentialStore(fits, processRunner: runner).Save(credentials);
        Assert.Equal(4094, Encoding.UTF8.GetByteCount(runner.Calls[1].StandardInput!));
        var tooLong = new MacKeychainCredentialStore(fits + "x", processRunner: runner);
        Assert.Equal(WorkshopErrorKind.InvalidArgument,
            Assert.Throws<WorkshopException>(() => tooLong.Save(credentials)).Kind);
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public void MacKeychain_RedactsPartialHexEchoesEvenOnExitZero()
    {
        var runner = new FakeProcessRunner((_, _, _) => new(0, "", "security: 6162636465666768\n696a6B6C6D6e6f70"));
        var store = new MacKeychainCredentialStore(processRunner: runner);
        var ex = Assert.Throws<WorkshopException>(() => store.Save(new("alice", "abcdefghijklmnop")));
        Assert.DoesNotContain("6162636465666768", ex.Message);
        Assert.DoesNotContain("696a6B6C6D6e6f70", ex.Message);
    }

    [Fact]
    public void MacKeychain_SplitTokenEchoAndNumericContinuationsAreDropped()
    {
        const string token = "abcdefghijklmnop";
        var hex = Convert.ToHexString(Encoding.UTF8.GetBytes(token));
        string[] fragments = [hex[..12], hex[12..24].ToLowerInvariant(), hex[24..], "abcd", "efgh", "ijklmnop"];
        var runner = new FakeProcessRunner((_, _, _) => new(0, "",
            $"security: operation denied, request 1234567890123456\n{string.Join("\n", fragments)}"));
        var store = new MacKeychainCredentialStore(processRunner: runner);
        var error = Assert.Throws<WorkshopException>(() => store.Save(new("alice", token)));
        Assert.All(fragments, part => Assert.DoesNotContain(part, error.Message, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("1234567890123456", error.Message);
        Assert.Contains("unlock-keychain", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Forget_DistinguishesConfirmedAbsenceFromLaunchTimeoutAndBackendErrors(bool mac)
    {
        ICredentialStore Store(Func<ProcessCommandResult> result)
        {
            var runner = new FakeProcessRunner((_, _, _) => result());
            return mac ? new MacKeychainCredentialStore(processRunner: runner)
                : new SecretServiceCredentialStore(processRunner: runner);
        }
        Assert.False(Store(() => new(mac ? 44 : 0, "", mac ? "errSecItemNotFound" : "")).Forget());
        if (mac)
        {
            Assert.Throws<WorkshopException>(() => Store(() => new(1, "", "errSecItemNotFound")).Forget());
            Assert.Throws<WorkshopException>(() => Store(() => new(44, "", "")).Forget());
        }
        else Assert.Equal(WorkshopErrorKind.PlatformNotSupported,
            Assert.Throws<WorkshopException>(() => Store(() => new(1, "", "")).Forget()).Kind);
        var failure = mac ? "security: The specified keychain could not be found." : "D-Bus service unavailable";
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported,
            Assert.Throws<WorkshopException>(() => Store(() => new(1, "", failure)).Forget()).Kind);
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported,
            Assert.Throws<WorkshopException>(() => Store(() => throw new Win32Exception(2)).Forget()).Kind);
        Assert.Equal(WorkshopErrorKind.Timeout, Assert.Throws<WorkshopException>(() =>
            Store(() => throw new WorkshopException(WorkshopErrorKind.Timeout, "timeout")).Forget()).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SecretService_TruncatedSearchAllowsOnlyExplicitForget(bool realPipe)
    {
        const string header = "[/org/freedesktop/secrets/collection/login/42]\nsecret = ";
        var output = header.PadRight(140000, 'x');
        var result = realPipe
            ? RunHelper("[Console]::Write([Console]::In.ReadToEnd())", "cat", TimeSpan.FromSeconds(15), output)
            : new ProcessCommandResult(0, output, "", StandardOutputTruncated: true);
        Assert.True(result.StandardOutputTruncated);
        Assert.Equal(realPipe ? 132096 : 140000, result.StandardOutput.Length);
        Assert.StartsWith(header, result.StandardOutput);
        var runner = new FakeProcessRunner((_, args, _) => args[0] == "clear" ? new(0, "", "") : result);
        var store = new SecretServiceCredentialStore(processRunner: runner);
        Assert.False(store.ForgetMatching(new("alice", "token")));
        Assert.True(store.Forget());
        Assert.Equal(["lookup", "search", "clear"], runner.Calls.Select(c => c.Arguments[0]));
    }

    [Fact]
    public void SecretService_TruncatedSearchRequiresMatchAndCleanSearchAndClear()
    {
        var match = new ProcessCommandResult(0, "secret = " + new string('x', 140000), "", StandardOutputTruncated: true);
        foreach (var rejected in new[]
        {
            match with { ExitCode = 1 },
            match with { StandardOutput = " " },
            match with { StandardError = "attribute. = WorkshopVault" },
            match with { StandardError = "denied" },
            match with { StandardError = "secret = SYNTHETIC" },
            match with { StandardError = "[/broken path]" },
            match with { StandardError = "   " },
            match with { StandardErrorTruncated = true }
        })
            AssertHelperRejected("search", rejected);

        foreach (var failure in new ProcessCommandResult[]
        {
            new(1, "", ""), new(0, "", "denied"), new(0, "", " "), new(0, "", "", StandardErrorTruncated: true)
        })
        {
            var runner = new FakeProcessRunner((_, args, _) => args[0] == "search" ? match : failure);
            var store = new SecretServiceCredentialStore(processRunner: runner);
            Assert.Equal(WorkshopErrorKind.PlatformNotSupported, Assert.Throws<WorkshopException>(() => store.Forget()).Kind);
            Assert.Equal(["search", "clear"], runner.Calls.Select(c => c.Arguments[0]));
        }
    }

    private const string SearchAttributes =
        "attribute.application = WorkshopVault\nattribute.service = TestService\nattribute.account = test-account\n";
    private const string SearchItem =
        "[/org/freedesktop/secrets/collection/login/42]\nlabel = WorkshopVault Steam Login\n" +
        "created = 2026-01-01 00:00:00\nmodified = 2026-01-01 00:00:01\n" +
        "schema = org.freedesktop.Secret.Generic\n" + SearchAttributes;

    [Theory]
    [InlineData("headers")]
    [InlineData("attributes")]
    [InlineData("stdout")]
    public void SecretService_MatchingClearRequiresOneItemAcrossCollections(string layout)
    {
        var expected = new CredentialRecord("alice", "revoked");
        var entries = new Dictionary<string, string>
        {
            ["login"] = JsonSerializer.Serialize(expected),
            ["other"] = "SYNTHETIC_CORRUPT"
        };
        var runner = new FakeProcessRunner((_, args, _) =>
        {
            switch (args[0])
            {
                case "lookup": return new(0, entries["login"], "");
                case "search":
                    Assert.Equal(["search", "--all", "application", "WorkshopVault", "service", "TestService",
                        "account", "test-account"], args);
                    var items = string.Concat(entries.Keys.Select(k => SearchItem.Replace("/login/", $"/{k}/")));
                    var secrets = string.Concat(entries.Values.Select(value => $"secret = {value}\n"));
                    return layout switch
                    {
                        "headers" => new(0, secrets, items),
                        "attributes" => new(0, items + secrets, string.Concat(Enumerable.Repeat(SearchAttributes, entries.Count))),
                        _ => new(0, items, "")
                    };
                case "clear":
                    Assert.Equal(["clear", "application", "WorkshopVault", "service", "TestService", "account", "test-account"], args);
                    entries.Clear(); // libsecret clears every unlocked match.
                    return new(0, "", "");
                default: throw new InvalidOperationException();
            }
        });
        var store = new SecretServiceCredentialStore("TestService", "test-account", processRunner: runner);

        var error = Assert.Throws<WorkshopException>(() => store.ForgetMatching(expected));
        Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
        Assert.DoesNotContain("SYNTHETIC_CORRUPT", error.ToString());
        Assert.DoesNotContain("revoked", error.ToString());
        Assert.Equal(["lookup", "search"], runner.Calls.Select(c => c.Arguments[0]));
        Assert.Equal(2, entries.Count);
        Assert.Equal("SYNTHETIC_CORRUPT", entries["other"]);

        entries.Remove("other");
        runner.Calls.Clear();
        Assert.True(store.ForgetMatching(expected));
        Assert.Equal(["lookup", "search", "clear"], runner.Calls.Select(c => c.Arguments[0]));
        Assert.Empty(entries);
    }

    [Theory]
    [InlineData("[/42]\n")]
    [InlineData("label = only\n")]
    [InlineData("[/42]\nattribute.account = test-account\n")]
    [InlineData("[/42]\nattribute.service = TestService\n")]
    [InlineData("[/42]\nattribute.application = WorkshopVault\nattribute.account = test-account\n")]
    [InlineData("[/42]\n" + SearchAttributes + "[/43]\n")]
    [InlineData(SearchAttributes + "attribute.service = different\n")]
    [InlineData("attribute.service = TestService\n\nattribute.account = test-account\n")]
    [InlineData(SearchAttributes + "\nlabel = incomplete\n")]
    public void SecretService_IncompleteOrConflictingBlocksNeverAuthorizeMatchingClear(string metadata)
    {
        var expected = new CredentialRecord("alice", "revoked");
        foreach (var stderr in new[] { true, false })
        {
            var runner = new FakeProcessRunner((_, args, _) => args[0] switch
            {
                "lookup" => new(0, JsonSerializer.Serialize(expected), ""),
                "search" => stderr ? new(0, "", metadata) : new(0, metadata, ""),
                _ => new(0, "", "")
            });
            var store = new SecretServiceCredentialStore("TestService", "test-account", processRunner: runner);
            Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.ForgetMatching(expected)).Kind);
            Assert.Equal(["lookup", "search"], runner.Calls.Select(call => call.Arguments[0]));
        }
    }

    [Theory]
    [InlineData("WorkshopVault")]
    [InlineData("TestService")]
    public void SecretService_MatchingServiceAndAccountIdentifyOneEntry(string service)
    {
        var expected = new CredentialRecord("alice", "revoked");
        var metadata = $"[/42]\nattribute.service = {service}\nattribute.account = test-account\n";
        foreach (var stderr in new[] { true, false })
        {
            var runner = new FakeProcessRunner((_, args, _) => args[0] switch
            {
                "lookup" => new(0, JsonSerializer.Serialize(expected), ""),
                "search" => stderr ? new(0, "", metadata) : new(0, metadata, ""),
                "clear" => new(0, "", ""),
                _ => throw new InvalidOperationException()
            });
            var store = new SecretServiceCredentialStore(service, "test-account", processRunner: runner);
            Assert.True(store.ForgetMatching(expected));
            Assert.Equal(["lookup", "search", "clear"], runner.Calls.Select(call => call.Arguments[0]));
        }
    }

    [Theory]
    [InlineData("[/42]\nattribute.application = WorkshopVault\nattribute.account = test-account\n")]
    [InlineData("attribute.application = WorkshopVault\nattribute.account = test-account\n")]
    public void SecretService_MissingServiceAttributeNeverAuthorizesMatchingClearEvenForDefaultService(string metadata)
    {
        var expected = new CredentialRecord("alice", "revoked");
        foreach (var stderr in new[] { true, false })
        {
            var runner = new FakeProcessRunner((_, args, _) => args[0] switch
            {
                "lookup" => new(0, JsonSerializer.Serialize(expected), ""),
                "search" => stderr ? new(0, "", metadata) : new(0, metadata, ""),
                "clear" => throw new InvalidOperationException("clear must not be called without explicit attribute.service"),
                _ => throw new InvalidOperationException()
            });
            var store = new SecretServiceCredentialStore("WorkshopVault", "test-account", processRunner: runner);
            Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.ForgetMatching(expected)).Kind);
            Assert.Equal(["lookup", "search"], runner.Calls.Select(call => call.Arguments[0]));
        }
    }

    [Fact]
    public void SecretService_MatchingClearRejectsInconclusiveSearchWithoutLeakingDiagnostics()
    {
        var expected = new CredentialRecord("alice", "revoked");
        foreach (var result in new ProcessCommandResult[]
        {
            new(0, "", ""),
            new(0, "secret = SYNTHETIC", ""),
            new(0, "", SearchItem, StandardErrorTruncated: true),
            new(0, SearchItem, "", StandardOutputTruncated: true),
            new(1, "", SearchItem),
            new(0, "", SearchItem + "secret-tool: denied SYNTHETIC\n"),
            new(0, "", SearchItem + "secret = SYNTHETIC\n"),
            new(0, "", "[SYNTHETIC]\n"),
            new(0, "", "[/broken//path]\n"),
            new(0, "", "attribute.account = test-account\n"),
            new(0, "", SearchAttributes.Replace("test-account", "SYNTHETIC")),
            new(0, "[/42]\nsecret = first\nsecret = second\n", ""),
            new(0, "", "label = first\nlabel = second\n")
        })
        {
            var runner = new FakeProcessRunner((_, args, _) => args[0] == "lookup"
                ? new(0, JsonSerializer.Serialize(expected), "") : result);
            var store = new SecretServiceCredentialStore("TestService", "test-account", processRunner: runner);
            var error = Assert.Throws<WorkshopException>(() => store.ForgetMatching(expected));
            Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
            Assert.DoesNotContain("SYNTHETIC", error.ToString());
            Assert.Equal(["lookup", "search"], runner.Calls.Select(c => c.Arguments[0]));
        }
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("attributes")]
    [InlineData("diagnostic")]
    [InlineData("truncated")]
    public void SecretService_OversizedLogoutRequiresCompleteCleanMetadata(string layout)
    {
        var metadata = layout == "attributes" ? SearchAttributes : SearchItem;
        if (layout == "diagnostic") metadata += "secret-tool: cannot unlock SYNTHETIC\n";
        var output = "secret = " + new string('x', 140 * 1024);
        var runner = new FakeProcessRunner((_, args, _) => args[0] == "search"
            ? new(0, output, metadata, StandardOutputTruncated: true, StandardErrorTruncated: layout == "truncated")
            : new(0, "", ""));
        var store = new SecretServiceCredentialStore("TestService", "test-account", processRunner: runner);

        if (layout is "metadata" or "attributes")
        {
            Assert.True(store.Forget());
            Assert.Equal(["search", "clear"], runner.Calls.Select(c => c.Arguments[0]));
        }
        else
        {
            var error = Assert.Throws<WorkshopException>(() => store.Forget());
            Assert.Equal(WorkshopErrorKind.PlatformNotSupported, error.Kind);
            Assert.DoesNotContain("SYNTHETIC", error.ToString());
            Assert.Equal("search", Assert.Single(runner.Calls).Arguments[0]);
        }
    }

    [Fact]
    public void SecretService_FailedClearAfterSuccessfulLookupIsAnError()
    {
        var runner = new FakeProcessRunner((_, args, _) => args[0] == "search"
            ? new(0, "", "[/org/freedesktop/secrets/collection/login/1]\nattribute.application = WorkshopVault\n")
            : new(1, "", ""));
        var store = new SecretServiceCredentialStore(processRunner: runner);
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, Assert.Throws<WorkshopException>(() => store.Forget()).Kind);
    }

    [Fact]
    public void MacKeychain_UpgradesOriginalCaseSensitiveKeyAndCleansBothAccountsSafely()
    {
        var scope = Path.Combine(_root.FullName, "MixedCase", "accounts", "steam-login-v1.dpapi");
        // Recreate the 49acec8 identity independently of the current factory.
        var oldKey = "steam-login-v1-" + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(scope))))[..16];
        var old = new CredentialRecord("alice", "old");
        var next = new CredentialRecord("alice", "new");
        var entries = new Dictionary<string, string> { [oldKey] = JsonSerializer.Serialize(old) };
        var failCleanup = false;
        var failLookup = false;
        var runner = new FakeProcessRunner((_, args, input) =>
        {
            if (args[0] == "-i")
            {
                var key = input!.Split(" -a \"")[1].Split('"')[0];
                entries[key] = input.Split(" -X ")[1].Trim();
                return new(0, "", "");
            }
            var account = args[4];
            if (args[0] == "find-generic-password" && failLookup && account != oldKey)
                return new(1, "", "Keychain database could not be found");
            if (!entries.TryGetValue(account, out var stored)) return new(44, "", "errSecItemNotFound");
            if (args[0] == "find-generic-password") return new(0, stored, "");
            Assert.Equal("delete-generic-password", args[0]);
            if (account == oldKey && failCleanup) return new(1, "", "denied");
            entries.Remove(account);
            return new(0, "", "");
        });
        var store = Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, _root.FullName, scope, runner,
                macCaseSensitivity: _ => (0, 0), macFileSystemType: _ => "apfs"));
        Assert.NotEqual(oldKey, store.AccountKey);
        Assert.Equal("old", store.Load()?.RefreshToken);
        failLookup = true;
        Assert.Null(store.Load());
        Assert.Throws<WorkshopException>(() => store.Save(next, old, checkExpectedPrevious: true));
        failLookup = false;
        store.Save(next, old, checkExpectedPrevious: true);
        Assert.Equal(store.AccountKey, Assert.Single(entries).Key);
        Assert.Equal("new", store.Load()?.RefreshToken);

        entries[oldKey] = JsonSerializer.Serialize(old);
        failCleanup = true;
        store.Save(next);
        Assert.Equal("new", store.Load()?.RefreshToken);
        failCleanup = false;
        Assert.True(store.ForgetMatching(old));
        Assert.Equal(store.AccountKey, Assert.Single(entries).Key);
        entries[oldKey] = JsonSerializer.Serialize(next);
        Assert.True(store.ForgetMatching(next));
        Assert.Empty(entries);
        entries[oldKey] = entries[store.AccountKey] = "corrupt";
        Assert.True(store.Forget());
        Assert.Empty(entries);
        Assert.False(store.Forget());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void MacKeychain_AlternateSpellingCannotReviveRetiredLogin(bool aliases, bool denyRetry)
    {
        var target = _root.CreateSubdirectory("Work").FullName;
        var first = aliases ? Path.Combine(_root.FullName, "AliasA") : target;
        var second = Path.Combine(_root.FullName, aliases ? "AliasB" : "work");
        // Exercise real links on Unix. On case-sensitive hosts make work address the same directory.
        foreach (var path in new[] { first, second })
        {
            if (Directory.Exists(path)) continue;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
            else Directory.CreateSymbolicLink(path, target);
        }

        var prior = new CredentialRecord("prior", "old-token");
        var next = new CredentialRecord("test", "new-token");
        var entries = new Dictionary<string, string>();
        var denied = new HashSet<string>();
        var runner = KeychainWithEntries(entries, denied);
        MacKeychainCredentialStore Open(string path) => Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, path, processRunner: runner,
                macCaseSensitivity: _ => (0, 0),
                macLinkTarget: dir => Path.GetFileName(dir) is "AliasA" or "AliasB" ? target : null,
                macFileSystemType: _ => "apfs"));

        var work = Open(first);
        var other = Open(second);
        Assert.Equal(work.AccountKey, other.AccountKey);
        Assert.NotEqual(work.LegacyAccountKey, other.LegacyAccountKey);
        var oldKey = work.LegacyAccountKey!;
        entries[oldKey] = JsonSerializer.Serialize(prior);
        denied.Add(oldKey);
        work.Save(next, prior, checkExpectedPrevious: true);
        Assert.True(work.ForgetMatching(next));
        Assert.Null(work.Load());
        Assert.Equal(oldKey, Assert.Single(entries).Key);

        if (denyRetry)
        {
            Assert.Throws<WorkshopException>(() => other.Forget());
            Assert.Null(Open(first).Load());
            Assert.Contains(oldKey, File.ReadAllText(work.MigrationMarkerPath));
        }
        denied.Clear();
        if (denyRetry) entries.Remove(oldKey); // A separate Keychain action already removed the pending item.
        var removed = Open(second).Forget();
        Assert.Null(Open(first).Load());
        Assert.Equal(!denyRetry, removed);
        Assert.Empty(entries);
        Assert.DoesNotContain(oldKey, File.ReadAllText(work.MigrationMarkerPath));
        entries[oldKey] = JsonSerializer.Serialize(prior);
        Assert.Null(Open(first).Load());
    }

    private static FakeProcessRunner KeychainWithEntries(Dictionary<string, string> entries, HashSet<string> denied) =>
        new((_, args, input) =>
        {
            if (args[0] == "-i")
            {
                entries[input!.Split(" -a \"")[1].Split('"')[0]] = input.Split(" -X ")[1].Trim();
                return new(0, "", "");
            }
            var key = args[4];
            if (!entries.TryGetValue(key, out var value)) return new(44, "", "errSecItemNotFound");
            if (args[0] == "find-generic-password") return new(0, value, "");
            Assert.Equal("delete-generic-password", args[0]);
            if (denied.Contains(key)) return new(1, "", "denied");
            entries.Remove(key);
            return new(0, "", "");
        });

    [Fact]
    public void MacKeychain_PendingAliasCleanupCannotDeleteReplacementDirectoryLogin()
    {
        var target = _root.CreateSubdirectory("T").FullName;
        var link = Path.Combine(_root.FullName, "L");
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
        {
            Assert.Equal(0, SystemProcessRunner.Instance.Run("cmd.exe", ["/d", "/c", "mklink", "/J", link, target]).ExitCode);
        }

        var entries = new Dictionary<string, string>();
        var denied = new HashSet<string>();
        var runner = KeychainWithEntries(entries, denied);
        MacKeychainCredentialStore Open(string path) => Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, path, processRunner: runner,
                macCaseSensitivity: _ => (1, 0), macFileSystemType: _ => "apfs"));

        var alias = Open(link);
        var legacy = alias.LegacyAccountKey!;
        Assert.Equal(Open(target).AccountKey, alias.AccountKey);
        entries[legacy] = JsonSerializer.Serialize(new CredentialRecord("prior", "old"));
        denied.Add(legacy);
        alias.Save(new("target", "first"));
        Assert.Contains(legacy, File.ReadAllText(alias.MigrationMarkerPath));

        Directory.Delete(link);
        Directory.CreateDirectory(link);
        var independent = Open(link);
        independent.Save(new("independent", "second"));
        Assert.Equal("second", independent.LoadStrict()?.RefreshToken);
        denied.Clear();
        runner.Calls.Clear();

        Assert.True(Open(target).Forget());
        Assert.Contains(runner.Calls, c => c.Arguments[0] == "delete-generic-password" && c.Arguments[4] == legacy);
        Assert.DoesNotContain(legacy, entries.Keys);
        Assert.Equal(independent.AccountKey, Assert.Single(entries).Key);
        Assert.Equal("second", Open(link).LoadStrict()?.RefreshToken);
        Assert.Equal(legacy, independent.LegacyAccountKey);
        Assert.StartsWith("steam-login-v2-", independent.AccountKey);
    }

    [Fact]
    public void MacKeychain_MatchingDeletePersistsDeniedLegacyKeyBeforeAttemptAndRetriesFromExactScope()
    {
        var target = _root.CreateSubdirectory("target").FullName;
        var alias = _root.CreateSubdirectory("alias").FullName;
        var entries = new Dictionary<string, string>();
        var denied = new HashSet<string>();
        var keychain = KeychainWithEntries(entries, denied);
        string? marker = null;
        var runner = new FakeProcessRunner((file, args, input) =>
        {
            if (args[0] == "delete-generic-password" && denied.Contains(args[4]))
                Assert.Contains(args[4], File.ReadAllText(marker!));
            return keychain.Run(file, args, input);
        });
        MacKeychainCredentialStore Open(string path) => Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, path, processRunner: runner,
                macCaseSensitivity: _ => (1, 0), macLinkTarget: dir => Path.GetFileName(dir) == "alias" ? target : null,
                macFileSystemType: _ => "apfs"));

        var revoked = new CredentialRecord("alice", "revoked");
        var exact = Open(target);
        exact.Save(revoked);
        marker = exact.MigrationMarkerPath;
        Assert.Equal("[]", File.ReadAllText(marker));

        var alternate = Open(alias);
        Assert.Equal(exact.AccountKey, alternate.AccountKey);
        var legacy = alternate.LegacyAccountKey!;
        entries[legacy] = JsonSerializer.Serialize(revoked);
        denied.Add(legacy);

        Assert.Equal(WorkshopErrorKind.PlatformNotSupported,
            Assert.Throws<WorkshopException>(() => alternate.ForgetMatching(revoked)).Kind);
        Assert.Equal(legacy, Assert.Single(entries).Key);
        Assert.Contains(legacy, File.ReadAllText(marker));

        denied.Clear();
        Assert.True(Open(target).Forget());
        Assert.Empty(entries);
        Assert.Equal("[]", File.ReadAllText(marker));
    }

    [Fact]
    public void MacKeychain_ExactScopeRetiresFallbackAndRetriesAllPendingKeys()
    {
        var target = _root.CreateSubdirectory("target").FullName;
        var entries = new Dictionary<string, string>();
        var denied = new HashSet<string>();
        var runner = KeychainWithEntries(entries, denied);
        string? physicalTarget = null;
        MacKeychainCredentialStore Open(string path) => Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, path, processRunner: runner,
                macCaseSensitivity: dir =>
                {
                    if (Path.GetFileName(dir) == "target") physicalTarget = dir;
                    return (1, 0);
                },
                macLinkTarget: dir => Path.GetFileName(dir) is "AliasA" or "AliasB" ? target : null,
                macFileSystemType: _ => "apfs"));
        var first = Open(_root.CreateSubdirectory("AliasA").FullName);
        var second = Open(_root.CreateSubdirectory("AliasB").FullName);
        var exact = Open(physicalTarget!);
        var next = new CredentialRecord("test", "new-token");
        Assert.Equal(first.AccountKey, exact.AccountKey);
        Assert.StartsWith("steam-login-v1-", exact.LegacyAccountKey);
        Assert.StartsWith("steam-login-v2-", exact.AccountKey);
        exact.Save(next);
        Assert.True(exact.ForgetMatching(next));
        foreach (var alias in new[] { first, second })
        {
            var key = alias.LegacyAccountKey!;
            entries[key] = JsonSerializer.Serialize(new CredentialRecord("prior", "old-token"));
            Assert.Null(alias.Load());
            denied.Add(key);
        }
        first.Save(next);
        Assert.Equal("test", second.Load()?.AccountName);
        second.Save(next);
        Assert.True(exact.ForgetMatching(next));
        Assert.Equal(2, entries.Count);
        denied.Remove(first.LegacyAccountKey!);
        Assert.Throws<WorkshopException>(() => exact.Forget());
        Assert.Equal(second.LegacyAccountKey, Assert.Single(entries).Key);
        denied.Clear();
        runner.Calls.Clear();
        Assert.True(exact.Forget());
        Assert.Empty(entries);
        Assert.DoesNotContain(runner.Calls, c => c.Arguments[4] == first.LegacyAccountKey);
    }

    [Theory]
    [InlineData("[\"steam-login-v2-0123456789abcdef\"]")]
    [InlineData("[\"steam-login-v1-0123456789abcdeg\"]")]
    [InlineData("[\"steam-login-v1-0123456789abcdef\",\"steam-login-v1-0123456789abcdef\"]")]
    [InlineData("[\"current\"]")]
    [InlineData("not-json")]
    [InlineData("[\"unrelated\"]")]
    [InlineData("null")]
    public void MacKeychain_CorruptMarkerBlocksReadsAndMutation(string contents)
    {
        var runner = new FakeProcessRunner((_, args, _) => args[4] == LegacyTestKey
            ? new(0, JsonSerializer.Serialize(new CredentialRecord("prior", "token")), "")
            : new(44, "", "errSecItemNotFound"));
        var store = new MacKeychainCredentialStore(account: "current", lockPath: Path.Combine(_root.FullName, "login.lock"),
            processRunner: runner) { LegacyAccountKey = LegacyTestKey };
        File.WriteAllText(store.MigrationMarkerPath, ""); // The original empty marker still retires fallback.
        Assert.Null(store.LoadStrict());
        File.WriteAllText(store.MigrationMarkerPath, contents);
        Assert.Null(store.Load());
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.LoadStrict()).Kind);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.Forget()).Kind);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() =>
            store.Save(new("alice", "token"), expectedPrevious: null, checkExpectedPrevious: true)).Kind);
        Assert.All(runner.Calls, c => Assert.Equal(("find-generic-password", "current"), (c.Arguments[0], c.Arguments[4])));
    }

    [Fact]
    public void MacKeychain_RevocationCannotRestoreSupersededLegacyLogin()
    {
        var prior = new CredentialRecord("prior", "old-token");
        var next = new CredentialRecord("test", "new-token");
        var entries = new Dictionary<string, string> { [LegacyTestKey] = JsonSerializer.Serialize(prior) };
        var denied = new HashSet<string> { LegacyTestKey };
        var runner = KeychainWithEntries(entries, denied);
        var path = Path.Combine(_root.FullName, "login.lock");
        MacKeychainCredentialStore Open() =>
            new(account: "current", lockPath: path, processRunner: runner) { LegacyAccountKey = LegacyTestKey };

        var store = Open();
        Assert.Equal("prior", store.Load()?.AccountName);
        store.Save(next, prior, checkExpectedPrevious: true);
        Assert.Equal(2, entries.Count);
        Assert.Equal("test", store.Load()?.AccountName);
        var marker = File.ReadAllText(store.MigrationMarkerPath);
        Assert.Contains(LegacyTestKey, marker);
        Assert.DoesNotContain("prior", marker);
        Assert.DoesNotContain("token", marker);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.MigrationMarkerPath));
        Assert.True(Open().ForgetMatching(next));
        Assert.Equal(LegacyTestKey, Assert.Single(entries).Key);
        Assert.Null(Open().Load());
        Assert.Null(Open().LoadUnlocked(requireAvailable: true));
        Assert.Null(CredentialStoreFactory.ReadRememberSnapshot(Open()));
        Assert.Throws<WorkshopException>(() => Open().Forget());
        Assert.Null(Open().Load());
        denied.Clear();
        Assert.True(Open().Forget());
        Assert.True(File.Exists(store.MigrationMarkerPath));
        Assert.Empty(entries);
        entries[LegacyTestKey] = JsonSerializer.Serialize(prior);
        Assert.Null(Open().Load());
    }

    [Fact]
    public void MacKeychain_MarkerFailurePreventsMigrationAndUnprotectedRevocation()
    {
        var current = new CredentialRecord("test", "new-token");
        var runner = new FakeProcessRunner((_, args, _) => args[0] == "find-generic-password"
            ? new(0, JsonSerializer.Serialize(args[4] == "current" ? current : new("prior", "old-token")), "")
            : new(1, "", "denied"));
        var store = new MacKeychainCredentialStore(account: "current", lockPath: Path.Combine(_root.FullName, "login.lock"),
            processRunner: runner) { LegacyAccountKey = LegacyTestKey };
        Directory.CreateDirectory(store.MigrationMarkerPath);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.Save(current)).Kind);
        Assert.Throws<WorkshopException>(() => store.ForgetMatching(current));
        Assert.DoesNotContain(runner.Calls, call => call.Arguments[0] is "-i" or "delete-generic-password");
    }

    [Fact]
    public void MacKeychain_FailedAddPreservesUnsupersededLegacyLogin()
    {
        var prior = new CredentialRecord("prior", "old-token");
        var runner = new FakeProcessRunner((_, args, _) => args[0] == "-i" ? new(1, "", "denied")
            : args[4] == LegacyTestKey ? new(0, JsonSerializer.Serialize(prior), "") : new(44, "", "errSecItemNotFound"));
        var store = new MacKeychainCredentialStore(account: "current", lockPath: Path.Combine(_root.FullName, "login.lock"),
            processRunner: runner) { LegacyAccountKey = LegacyTestKey };
        Assert.Throws<WorkshopException>(() => store.Save(new("test", "new-token"), prior, checkExpectedPrevious: true));
        Assert.Equal("prior", store.Load()?.AccountName);
        Assert.False(File.Exists(store.MigrationMarkerPath));

        File.WriteAllText(store.MigrationMarkerPath, "[]");
        Assert.Throws<WorkshopException>(() => store.Save(new("test", "new-token"), null, checkExpectedPrevious: true));
        Assert.True(File.Exists(store.MigrationMarkerPath));
        Assert.Null(store.LoadStrict());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(70000)]
    public void Forget_DeletesUnreadableRecordsButCompareAndDeleteDoesNot(int length)
    {
        string? stored = new string('{', length);
        var runner = new FakeProcessRunner((_, args, _) =>
        {
            if (stored == null)
                return args[0] switch
                {
                    "search" => new(0, "", ""),
                    "lookup" => new(1, "", ""),
                    _ => new(44, "", "errSecItemNotFound")
                };
            if (args[0] == "search")
                return new(0, "", "[/org/freedesktop/secrets/collection/login/7]\nattribute.application = WorkshopVault\n");
            if (args[0] is "lookup" or "find-generic-password") return new(0, stored, "");
            Assert.Contains(args[0], new[] { "clear", "delete-generic-password" });
            stored = null;
            return new(0, "", "");
        });
        var linux = new SecretServiceCredentialStore(processRunner: runner);
        Assert.False(linux.ForgetMatching(new("a", "b")));
        Assert.True(linux.Forget());
        Assert.False(linux.Forget());

        stored = new string('{', length);
        var mac = new MacKeychainCredentialStore(processRunner: runner);
        Assert.False(mac.ForgetMatching(new("a", "b")));
        runner.Calls.Clear();
        Assert.True(mac.Forget());
        Assert.False(mac.Forget());
        Assert.All(runner.Calls, c => Assert.Equal("delete-generic-password", c.Arguments[0]));
    }

    [Fact]
    public async Task Lock_RetriesTransientSharingViolationAndKeepsUnixModePrivate()
    {
        var path = Path.Combine(_root.FullName, ".wv-login.lock");
        using var first = CredentialPayloadCodec.AcquireLock(path);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        var contended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var released = new ManualResetEventSlim();
        var contender = Task.Run(() =>
        {
            using var second = CredentialPayloadCodec.AcquireLock(path, onContention: () =>
            {
                contended.TrySetResult();
                Assert.True(released.Wait(TimeSpan.FromSeconds(10)));
            });
            Assert.NotNull(second);
        });
        try
        {
            await contended.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(contender.IsCompleted);
        }
        finally
        {
            first!.Dispose();
            released.Set();
        }
        await contender.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Unix_CustomCredentialLockStaysInParentAndHelperMustBeExecutable()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal("/tmp/.wv-login.lock", CredentialPayloadCodec.SiblingLockPathFor("/tmp/cred"));
        if (!OperatingSystem.IsLinux()) return;
        var path = Path.Combine(_root.FullName, "secret-tool");
        File.WriteAllText(path, "");
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        var store = new SecretServiceCredentialStore(executable: path);
        Assert.False(store.CheckAvailability(out var reason));
        Assert.Contains("secret-tool", reason);
        if (Environment.UserName != "root")
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.OtherExecute);
            Assert.False(SecretServiceCredentialStore.ExecutableExistsOnPath(path));
        }
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        store.CheckAvailability(out reason);
        Assert.DoesNotContain("secret-tool", reason ?? "");
    }

    private static ProcessCommandResult RunHelper(string windows, string unix, TimeSpan timeout, string? input = null) =>
        OperatingSystem.IsWindows()
            ? SystemProcessRunner.Instance.Run("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", windows], input, timeout)
            : SystemProcessRunner.Instance.Run("/bin/sh", ["-c", unix], input, timeout);

    [Fact]
    public void ProcessRunner_InfiniteTimeoutAllowsSlowStdinRoundTrip()
    {
        var result = RunHelper("Start-Sleep -Milliseconds 250; [Console]::Write([Console]::In.ReadToEnd())",
            "sleep 1; cat", Timeout.InfiniteTimeSpan, "from stdin");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("from stdin", result.StandardOutput);
    }

    [Fact]
    public void ProcessRunner_DrainsBothPipesButBoundsRetainedOutput()
    {
        var result = RunHelper("[Console]::Write('x' * 300000); [Console]::Error.Write('y' * 300000); exit 7",
            "head -c 300000 /dev/zero; head -c 300000 /dev/zero >&2; exit 7", TimeSpan.FromSeconds(15));
        Assert.Equal(7, result.ExitCode);
        Assert.Equal(132096, result.StandardOutput.Length);
        Assert.Equal(132096, result.StandardError.Length);
        Assert.True(result.StandardOutputTruncated);
        Assert.True(result.StandardErrorTruncated);
    }

    [Fact]
    public void ProcessRunner_WhitespaceAtLimitCannotHideARejection()
    {
        var result = RunHelper(
            "[Console]::Write('x' * 132096); [Console]::Error.Write((' ' * 132096) + 'denied')",
            "printf '%132096s' x; printf '%132096sdenied' '' >&2", TimeSpan.FromSeconds(15));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(132096, result.StandardOutput.Length);
        Assert.False(result.StandardOutputTruncated);
        Assert.Equal(new string(' ', 132096), result.StandardError);
        Assert.True(result.StandardErrorTruncated);
        AssertHelperRejected("store", result);
        AssertHelperRejected("-i", result);
    }

    [Fact]
    public void ProcessRunner_TimesOutAndTearsDownBlockedPipes()
    {
        var pidFile = Path.Combine(_root.FullName, "helper.pid");
        var windows = $"[IO.File]::WriteAllText('{pidFile.Replace("'", "''")}', [string]$PID); Start-Sleep -Seconds 30";
        var unix = $"echo $$ > '{pidFile.Replace("'", "'\\''")}'; exec sleep 30";
        var watch = Stopwatch.StartNew();
        var ex = Assert.Throws<WorkshopException>(() =>
            RunHelper(windows, unix, TimeSpan.FromSeconds(3), new string('x', 500000)));
        Assert.Equal(WorkshopErrorKind.Timeout, ex.Kind);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        var pid = int.Parse(File.ReadAllText(pidFile));
        try
        {
            using var child = Process.GetProcessById(pid);
            Assert.True(child.HasExited, $"Timed-out helper {pid} is still running.");
        }
        catch (ArgumentException) { /* The OS has already reaped this process. */ }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Remember_TransientLookupFailureCannotBeTreatedAsMissingLogin(bool mac)
    {
        var runner = new FakeProcessRunner((_, args, _) => args[0] is "lookup" or "find-generic-password"
            ? new(1, "", mac ? "User interaction is not allowed" : "D-Bus service unavailable")
            : new(0, "", ""));
        ICredentialStore store = mac
            ? new MacKeychainCredentialStore(processRunner: runner)
            : new SecretServiceCredentialStore(processRunner: runner);
        Assert.Null(store.Load());
        var ex = Assert.Throws<WorkshopException>(() => store.Save(new("a", "b"), null, checkExpectedPrevious: true));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, ex.Kind);
        Assert.DoesNotContain(runner.Calls, call => call.Arguments[0] is "-i" or "store");
    }

    [Theory]
    [InlineData("security: SecKeychainSearchCreateFromAttributes: The specified keychain could not be found.\nsecurity: SecKeychainSearchCopyNext: The specified item could not be found in the keychain.")]
    [InlineData("security: SecKeychainSearchCreateFromAttributes: The specified keychain could not be found.")]
    [InlineData("security: SecKeychainSearchCopyNext: User interaction is not allowed.")]
    [InlineData("security: SecKeychainSearchCopyNext: The keychain is locked.")]
    [InlineData("security: SecKeychainSearchCopyNext: 钥匙串已锁定。")]
    [InlineData("security: SecKeychainSearchCopyNext: 某个未知的本地化错误。")]
    [InlineData("security: Keychain database could not be found; errSecItemNotFound")]
    public void MacKeychain_MixedExit44OperationalDiagnostic_ThrowsOnForgetAndPreventsLegacyFallback(string mixedStderr)
    {
        var scope = Path.Combine(_root.FullName, "MixedCaseR2M03", "accounts", "steam-login-v1.dpapi");
        var legacyKey = CredentialStoreFactory.BuildScopedAccountKey(scope, caseInsensitive: false);
        var entries = new Dictionary<string, string>
        {
            [legacyKey] = JsonSerializer.Serialize(new CredentialRecord("other", "legacy-token"))
        };

        var runner = new FakeProcessRunner((_, args, _) =>
        {
            var account = args[4];
            if (account != legacyKey)
                return new(44, "", mixedStderr);
            if (!entries.TryGetValue(account, out var stored))
                return new(44, "", "security: SecKeychainSearchCopyNext: The specified item could not be found in the keychain.");
            if (args[0] == "find-generic-password")
                return new(0, stored, "");
            entries.Remove(account);
            return new(0, "", "");
        });

        var store = Assert.IsType<MacKeychainCredentialStore>(
            CredentialStoreFactory.CreateForPlatform(false, false, true, _root.FullName, scope, runner,
                macCaseSensitivity: _ => (0, 0), macFileSystemType: _ => "apfs"));
        Assert.Equal(legacyKey, store.LegacyAccountKey);

        // Load() must NOT treat a mixed exit-44 operational failure as absence and resurrect the legacy key.
        Assert.Null(store.Load());
        Assert.DoesNotContain(runner.Calls, c => c.Arguments.Count > 4 && c.Arguments[4] == legacyKey);

        // Compare-and-save must propagate the operational error instead of treating the normalized key as missing.
        var saveEx = Assert.Throws<WorkshopException>(() =>
            store.Save(new CredentialRecord("alice", "new-tok"), expectedPrevious: null, checkExpectedPrevious: true));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, saveEx.Kind);

        // Forget() must throw a typed WorkshopException instead of silently returning false.
        var forgetEx = Assert.Throws<WorkshopException>(() => store.Forget());
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, forgetEx.Kind);
    }

    [Fact]
    public void MacKeychain_IsItemNotFound_AcceptsPureAbsenceAndRejectsOperationalDiagnostics()
    {
        Assert.False(MacKeychainCredentialStore.IsItemNotFound(44, ""));
        Assert.True(MacKeychainCredentialStore.IsItemNotFound(44, "security: SecKeychainSearchCopyNext: The specified item could not be found in the keychain.\n"));
        Assert.False(MacKeychainCredentialStore.IsItemNotFound(1, "errSecItemNotFound"));
        Assert.True(MacKeychainCredentialStore.IsItemNotFound(44, "errSecItemNotFound"));
        Assert.True(MacKeychainCredentialStore.IsItemNotFound(44, "security: SecKeychainSearchCopyNext: 无法在钥匙串中找到指定的项目。"));
        Assert.True(MacKeychainCredentialStore.IsItemNotFound(44, "security: SecKeychainSearchCopyNext: 指定的项目无法在钥匙串中找到。"));

        // Localized operational errors and unknown non-ASCII strings must fail closed.
        Assert.False(MacKeychainCredentialStore.IsItemNotFound(44, "security: SecKeychainSearchCopyNext: 钥匙串已锁定。"));
        Assert.False(MacKeychainCredentialStore.IsItemNotFound(44, "security: SecKeychainSearchCopyNext: 某个未知的本地化错误。"));
        Assert.False(MacKeychainCredentialStore.IsItemNotFound(44, "security: SecKeychainSearchCreateFromAttributes: 无法找到指定的钥匙串。"));
        Assert.False(MacKeychainCredentialStore.IsItemNotFound(44, "security: SecKeychainSearchCreateFromAttributes: The specified item could not be found in the keychain."));
        Assert.False(MacKeychainCredentialStore.IsItemNotFound(44, "security: SecKeychainSearchCopyNext: Access denied."));
        Assert.False(MacKeychainCredentialStore.IsItemNotFound(1, "security: SecKeychainSearchCopyNext: The specified item could not be found in the keychain."));
    }

    [Fact]
    public void SecretService_Forget_UsesSearchMetadataToDeleteNonTextualRecordAndPropagatesErrors()
    {
        var hasBinaryRecord = true;
        var runner = new FakeProcessRunner((_, args, _) =>
        {
            return args[0] switch
            {
                // Non-UTF-8/binary corrupt record: libsecret `lookup` refuses to print it and exits 1 with empty output.
                "lookup" => new ProcessCommandResult(1, "", ""),
                // `secret-tool search` still reports item metadata on stderr even when the secret is non-textual.
                "search" => hasBinaryRecord
                    ? new ProcessCommandResult(
                        0,
                        "",
                        "[/org/freedesktop/secrets/collection/login/9]\n" +
                        "label = WorkshopVault Steam Login\n" +
                        "created = 2026-01-01 00:00:00\n" +
                        "modified = 2026-01-01 00:00:00\n" +
                        "schema = org.freedesktop.Secret.Generic\n" +
                        "attribute.application = WorkshopVault\n" +
                        "attribute.service = WorkshopVault\n" +
                        "attribute.account = binary-acct\n")
                    : new ProcessCommandResult(0, "", ""),
                "clear" => Clear(),
                _ => new ProcessCommandResult(1, "", "unexpected command")
            };

            ProcessCommandResult Clear()
            {
                hasBinaryRecord = false;
                return new ProcessCommandResult(0, "", "");
            }
        });

        var store = new SecretServiceCredentialStore("WorkshopVault", "binary-acct", processRunner: runner);

        // Load and compare-and-delete cannot decode the binary record and must not delete it.
        Assert.Null(store.Load());
        Assert.False(store.ForgetMatching(new CredentialRecord("alice", "tok")));
        Assert.True(hasBinaryRecord);

        // Explicit Forget() detects the record via `secret-tool search` metadata and deletes it via `clear`.
        runner.Calls.Clear();
        Assert.True(store.Forget());
        Assert.False(hasBinaryRecord);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(["search", "application", "WorkshopVault", "service", "WorkshopVault", "account", "binary-acct"], runner.Calls[0].Arguments);
        Assert.Equal(["clear", "application", "WorkshopVault", "service", "WorkshopVault", "account", "binary-acct"], runner.Calls[1].Arguments);

        // Once cleared, subsequent Forget() observes empty `search` output and returns false without calling `clear`.
        runner.Calls.Clear();
        Assert.False(store.Forget());
        Assert.Equal("search", Assert.Single(runner.Calls).Arguments[0]);

        // Operational failures on `search` still propagate as typed WorkshopException without leaking secret lines.
        var dbusErrorStore = new SecretServiceCredentialStore("WorkshopVault", "binary-acct",
            processRunner: new FakeProcessRunner((_, _, _) => new(1, "", "org.freedesktop.secrets was not provided")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, Assert.Throws<WorkshopException>(() => dbusErrorStore.Forget()).Kind);

        var exitZeroErrStore = new SecretServiceCredentialStore("WorkshopVault", "binary-acct",
            processRunner: new FakeProcessRunner((_, _, _) => new(0, "", "secret = ultra-secret-leak\nsecret-tool: Cannot autolaunch D-Bus")));
        var exitZeroEx = Assert.Throws<WorkshopException>(() => exitZeroErrStore.Forget());
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, exitZeroEx.Kind);
        Assert.DoesNotContain("ultra-secret-leak", exitZeroEx.Message);

        var timeoutStore = new SecretServiceCredentialStore("WorkshopVault", "binary-acct",
            processRunner: new FakeProcessRunner((_, _, _) => throw new WorkshopException(WorkshopErrorKind.Timeout, "timed out")));
        Assert.Equal(WorkshopErrorKind.Timeout, Assert.Throws<WorkshopException>(() => timeoutStore.Forget()).Kind);

        var missingToolStore = new SecretServiceCredentialStore("WorkshopVault", "binary-acct",
            processRunner: new FakeProcessRunner((_, _, _) => throw new Win32Exception(2, "No such file")));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, Assert.Throws<WorkshopException>(() => missingToolStore.Forget()).Kind);
    }

    [Fact]
    public void SecretService_SearchRealisticUpstreamStreams_HandlesBinaryInvalidUtf8EmbeddedNulMultilineAndRetrievalErrors()
    {
        // Model upstream libsecret 0.21.7 stream placement:
        // - stdout: item path header, label, secret (including raw binary/invalid UTF-8/NUL/multiline), created, modified, schema
        // - stderr: attribute.* lines (and any retrieval error diagnostics)
        var hasRecord = true;
        const string realisticStdout =
            "[/org/freedesktop/secrets/collection/login/42]\n" +
            "label = WorkshopVault Steam Login\n" +
            "secret = raw\0\uFFFDline1\n" +
            "MULTILINE_SECRET_CONTINUATION\n" +
            "created = 2026-01-01 00:00:00\n" +
            "modified = 2026-01-01 00:00:00\n" +
            "schema = org.freedesktop.Secret.Generic\n";
        const string realisticStderr =
            "attribute.application = WorkshopVault\n" +
            "attribute.service = WorkshopVault\n" +
            "attribute.account = binary-acct\n";

        var runner = new FakeProcessRunner((_, args, _) => args[0] switch
        {
            "lookup" => new ProcessCommandResult(1, "", "secret-tool: Cannot display non-UTF-8 secret"),
            "search" => hasRecord
                ? new ProcessCommandResult(0, realisticStdout, realisticStderr)
                : new ProcessCommandResult(0, "", ""),
            "clear" => Clear(),
            _ => new ProcessCommandResult(1, "", "unexpected")
        });

        ProcessCommandResult Clear()
        {
            hasRecord = false;
            return new ProcessCommandResult(0, "", "");
        }

        var store = new SecretServiceCredentialStore("WorkshopVault", "binary-acct", processRunner: runner);
        Assert.Null(store.Load());
        Assert.True(store.Forget());
        Assert.False(hasRecord);
        Assert.False(store.Forget());

        // Individual item retrieval error while overall `search` exits 0 must throw and never leak secret stdout or raw stderr.
        var retrievalErrStore = new SecretServiceCredentialStore("WorkshopVault", "binary-acct",
            processRunner: new FakeProcessRunner((_, _, _) => new(
                0,
                realisticStdout,
                realisticStderr + "secret-tool: Cannot unlock collection\n")));
        var retrievalEx = Assert.Throws<WorkshopException>(() => retrievalErrStore.Forget());
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, retrievalEx.Kind);
        Assert.DoesNotContain("MULTILINE_SECRET_CONTINUATION", retrievalEx.Message);
        Assert.DoesNotContain("Cannot unlock collection", retrievalEx.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void SecretService_SearchMultilineSecretOnStderr_NeverLeaksContinuationIntoException(int exitCode)
    {
        const string syntheticStderr = "secret = dummy\nDUMMY_CONTINUATION\nsecret-tool: error";
        var store = new SecretServiceCredentialStore("WorkshopVault", "leak-acct",
            processRunner: new FakeProcessRunner((_, _, _) => new(exitCode, "", syntheticStderr)));

        var ex = Assert.Throws<WorkshopException>(() => store.Forget());
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, ex.Kind);
        Assert.DoesNotContain("dummy", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("DUMMY_CONTINUATION", ex.Message, StringComparison.Ordinal);
    }
}
