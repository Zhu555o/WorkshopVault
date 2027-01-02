using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.Mobile.Core.Storage;
using WorkshopVault.Mobile.Core.ViewModels;
using WorkshopVault.Mobile.Pages;
#if ANDROID
using WorkshopVault.Mobile.Platforms.Android;
#endif

namespace WorkshopVault.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
#if ANDROID
        AndroidPlatformBootstrap.Initialize();
#endif

        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

        var services = builder.Services;

#if ANDROID
        services.AddSingleton<IMobileUiServices, AndroidMobileUiServices>();
#endif
        services.AddSingleton<SafExportService>();

        services.AddSingleton(sp =>
        {
            var ui = sp.GetRequiredService<IMobileUiServices>();
            var settingsPath = Path.Combine(ui.GetDefaultAppDataDirectory(), SettingsStore.FileName);
            return new SettingsStore(settingsPath);
        });

        services.AddSingleton(sp =>
        {
            var store = sp.GetRequiredService<SettingsStore>();
            var ui = sp.GetRequiredService<IMobileUiServices>();
            var settings = store.Load();
            if (!File.Exists(store.FilePath))
            {
                settings.OutputDirectory = ui.GetDefaultPrivateDownloadDirectory();
                settings.Normalize();
            }
            return settings;
        });

        services.AddSingleton<IWorkshopBackend>(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            return new WorkshopClientBackend(settings.ToWorkshopOptions());
        });

        services.AddSingleton(sp => new MobileMainViewModel(
            sp.GetRequiredService<IWorkshopBackend>(),
            sp.GetRequiredService<SettingsStore>(),
            sp.GetRequiredService<AppSettings>(),
            sp.GetRequiredService<IMobileUiServices>(),
            sp.GetRequiredService<SafExportService>()));

        services.AddSingleton(sp => sp.GetRequiredService<MobileMainViewModel>().Login);
        services.AddSingleton(sp => sp.GetRequiredService<MobileMainViewModel>().SettingsViewModel);

        services.AddSingleton<AppShell>();
        services.AddSingleton<HistoryPage>();
        services.AddSingleton<ComparePage>();
        services.AddSingleton<CollectionPage>();
        services.AddSingleton<QueuePage>();
        services.AddSingleton<SettingsPage>();
        services.AddTransient<LoginPage>();

        return builder.Build();
    }
}
