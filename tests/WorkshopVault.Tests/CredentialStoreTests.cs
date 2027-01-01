using System.Security.Cryptography;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class CredentialStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wv-creds-");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void CredentialRecord_ToString_NeverLeaksToken()
    {
        var rec = new CredentialRecord("test-user", "super-secret-refresh-token");
        var text = rec.ToString();
        Assert.Contains("test-user", text);
        Assert.DoesNotContain("super-secret-refresh-token", text);
    }

    [Fact]
    public void DpapiStore_RoundTripsProtectsAndCompareDeletes()
    {
        if (!OperatingSystem.IsWindows()) return;

        var path = Path.Combine(_root.FullName, "accounts", "fixture.dpapi");
        var store = new DpapiCredentialStore(path);
        var creds = new CredentialRecord("fixture-player", "fixture-refresh-token");

        Assert.Null(store.Load());
        Assert.False(store.HasSavedLogin());

        store.Save(creds);
        var raw = File.ReadAllBytes(path);
        Assert.True(raw.AsSpan().IndexOf("fixture-player"u8) < 0);
        Assert.True(raw.AsSpan().IndexOf("fixture-refresh-token"u8) < 0);

        var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.Equal("fixture-player", loaded!.AccountName);
        Assert.Equal("fixture-refresh-token", loaded.RefreshToken);
        Assert.True(store.HasSavedLogin());
        Assert.Equal("fixture-player", store.GetSavedAccountName());

        // Compare-and-delete fails when token mismatches
        Assert.False(store.ForgetMatching(new CredentialRecord("fixture-player", "other-token")));
        Assert.True(store.HasSavedLogin());

        // Sibling lock prevents concurrent mutation
        var lockPath = Path.Combine(_root.FullName, "accounts.wv-login.lock");
        using (File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(WorkshopErrorKind.IoError,
                Assert.Throws<WorkshopException>(() => store.Save(new CredentialRecord("fixture-player", "newer"))).Kind);
            Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.Forget()).Kind);
        }

        // Compare-and-delete succeeds when matching
        Assert.True(store.ForgetMatching(creds));
        Assert.Null(store.Load());
        Assert.False(File.Exists(path));

        // Corrupt blob returns null safely
        store.Save(creds);
        raw = File.ReadAllBytes(path);
        raw[^1] ^= 0xFF;
        File.WriteAllBytes(path, raw);
        Assert.Null(store.Load());
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("oversized")]
    [InlineData("unprotected")]
    [InlineData("json")]
    [InlineData("incomplete")]
    [InlineData("locked")]
    public void DpapiStore_RememberRejectsUnreadableSnapshotAndPreservesExistingFile(string fault)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root.FullName, "accounts", "fixture.dpapi");
        var store = new DpapiCredentialStore(path);
        Assert.Null(CredentialStoreFactory.ReadRememberSnapshot(store));
        store.Save(new("alice", "old"), expectedPrevious: null, checkExpectedPrevious: true);
        Assert.Equal("alice", CredentialStoreFactory.ReadRememberSnapshot(store)?.AccountName);

        byte[] original = fault switch
        {
            "empty" => [],
            "oversized" => new byte[CredentialPayloadCodec.MaxBlobBytes + 1],
            "unprotected" => "SENSITIVE"u8.ToArray(),
            "json" => ProtectedData.Protect("{SENSITIVE"u8.ToArray(), null, DataProtectionScope.CurrentUser),
            "incomplete" => ProtectedData.Protect("{\"AccountName\":\"SENSITIVE\"}"u8.ToArray(), null, DataProtectionScope.CurrentUser),
            "locked" => File.ReadAllBytes(path),
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        File.WriteAllBytes(path, original);
        // Permit replacement but deny reads, so a mistaken "absent" result could overwrite the file.
        using (fault == "locked" ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Delete) : null)
        {
            Assert.Null(store.Load());
            Assert.False(store.HasSavedLogin());
            var precheck = Assert.Throws<WorkshopException>(() => CredentialStoreFactory.VerifyRememberAvailable(store));
            var save = Assert.Throws<WorkshopException>(() =>
                store.Save(new("bob", "new"), expectedPrevious: null, checkExpectedPrevious: true));
            foreach (var error in new[] { precheck, save })
            {
                Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
                Assert.DoesNotContain("SENSITIVE", error.ToString());
                Assert.Null(error.InnerException);
            }
        }
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void DpapiStore_DirectoryAtCredentialPathIsNotAnAbsentFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Directory.CreateDirectory(Path.Combine(_root.FullName, "accounts", "fixture.dpapi")).FullName;
        var store = new DpapiCredentialStore(path);
        Assert.Null(store.Load());
        Assert.Throws<WorkshopException>(() => CredentialStoreFactory.ReadRememberSnapshot(store));
        Assert.Throws<WorkshopException>(() => store.Save(new("alice", "new"), null, checkExpectedPrevious: true));
        Assert.True(Directory.Exists(path));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("file-ancestor")]
    [InlineData("lock-directory")]
    [InlineData("locked-file")]
    public void DpapiStore_ForgetReportsInaccessiblePaths(string fault)
    {
        if (!OperatingSystem.IsWindows()) return;
        var parent = Path.Combine(_root.FullName, "accounts");
        var store = new DpapiCredentialStore(Path.Combine(parent, "fixture.dpapi"));
        if (fault == "directory") Directory.CreateDirectory(store.FilePath);
        if (fault == "file-ancestor") File.WriteAllText(parent, "SENSITIVE");
        if (fault == "lock-directory") Directory.CreateDirectory(store.LockPath);
        if (fault == "locked-file") Directory.CreateDirectory(parent);
        using var held = fault == "locked-file" ? File.Open(store.FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None) : null;

        var error = Assert.Throws<WorkshopException>(() => store.Forget());
        Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
        Assert.DoesNotContain("SENSITIVE", error.ToString());
        if (fault == "directory") Assert.True(Directory.Exists(store.FilePath));
        if (fault == "file-ancestor") Assert.Equal("SENSITIVE", File.ReadAllText(parent));
    }

    [Fact]
    public void DpapiStore_ForgetConfirmsAbsenceUnderValidDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new DpapiCredentialStore(Path.Combine(_root.CreateSubdirectory("accounts").FullName, "fixture.dpapi"));
        Assert.False(store.Forget());
        Assert.False(File.Exists(store.FilePath));
    }

    [Fact]
    public void DpapiStore_RejectsOversizedProtectedBlobAndPreservesExistingLogin()
    {
        var path = Path.Combine(_root.FullName, "accounts", "fixture.dpapi");
        var store = new DpapiCredentialStore(path);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(WorkshopErrorKind.PlatformNotSupported,
                Assert.Throws<WorkshopException>(() => store.CreateDeferredSave(new("a", "b"), true, null)?.Invoke()).Kind);
            return;
        }
        store.Save(new("alice", "original"));
        // Serialized JSON fits in 64 KiB, but DPAPI protection pushes it over the limit.
        var ex = Assert.Throws<WorkshopException>(() => store.Save(new("alice", new string('x', 65480))));
        Assert.Equal(WorkshopErrorKind.InvalidArgument, ex.Kind);
        Assert.Equal("original", store.Load()?.RefreshToken);
    }
}
