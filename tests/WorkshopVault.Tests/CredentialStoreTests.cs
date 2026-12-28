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
            Assert.Throws<IOException>(() => store.Save(new CredentialRecord("fixture-player", "newer")));
            Assert.Throws<IOException>(() => store.Forget());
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
}
