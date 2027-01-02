using WorkshopVault.App.Services;

namespace WorkshopVault.Mobile.Core.Services;

/// <summary>
/// Exposes embedded license and notice texts bundled into <c>WorkshopVault.Mobile.Core</c>.
/// </summary>
public static class LicenseTextProvider
{
    public static IReadOnlyList<string> Names => LicenseText.Names;
    public static string? Read(string name) => LicenseText.Read(name);
    public static string Summary => LicenseText.Summary;
    public static string Full() => LicenseText.Full();
    public static string Version => LicenseText.Version;
}
