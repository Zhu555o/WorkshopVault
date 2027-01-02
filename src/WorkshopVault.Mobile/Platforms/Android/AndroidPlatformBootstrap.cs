using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using WorkshopVault.Mobile.Core.Auth;
using AndroidApp = Android.App.Application;

namespace WorkshopVault.Mobile.Platforms.Android;

/// <summary>
/// Registers Android app-private data directory and hardware-backed AndroidKeyStore credential store hooks
/// into <see cref="WorkshopVault.Core"/> before any backend or settings store is constructed.
/// </summary>
public static class AndroidPlatformBootstrap
{
    private static int _initialized;

    public static void Initialize()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
            return;

        WorkshopOptions.RegisterAndroidDefaultDataDirectoryProvider(ResolveAndroidDataDirectory);
        CredentialStoreFactory.RegisterPlatformStoreProvider(
            (dataDir, credentialFilePath) =>
            {
                var effectiveDir = string.IsNullOrWhiteSpace(dataDir)
                    ? ResolveAndroidDataDirectory()
                    : dataDir.Trim();
                var resolvedPath = !string.IsNullOrWhiteSpace(credentialFilePath)
                    ? credentialFilePath.Trim()
                    : Path.Combine(effectiveDir, "accounts", "steam-login-v1.enc");
                return new AndroidKeystoreCredentialStore(
                    resolvedPath,
                    new AndroidKeystoreCipher(),
                    "WorkshopVault");
            },
            AndroidKeystoreCredentialStore.DefaultBackendName);
    }

    private static string ResolveAndroidDataDirectory()
    {
        var filesDir = AndroidApp.Context.FilesDir?.AbsolutePath;
        if (!string.IsNullOrWhiteSpace(filesDir))
            return Path.Combine(filesDir, "WorkshopVault");

        return Path.Combine(FileSystem.AppDataDirectory, "WorkshopVault");
    }
}
