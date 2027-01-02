using WorkshopVault.Mobile.Pages;

namespace WorkshopVault.Mobile;

public partial class AppShell : Shell
{
    public const string LoginRoute = "login";

    public AppShell()
    {
        InitializeComponent();
        Routing.RegisterRoute(LoginRoute, typeof(LoginPage));
    }
}
