using WorkshopVault.Mobile.Core.ViewModels;

namespace WorkshopVault.Mobile.Pages;

public partial class LoginPage : ContentPage
{
    private readonly MobileLoginViewModel _viewModel;

    public LoginPage(MobileLoginViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _viewModel.RefreshAuthState();
    }

    protected override void OnDisappearing()
    {
        _viewModel.CancelActive();
        base.OnDisappearing();
    }

    private async void OnCloseClicked(object? sender, EventArgs e)
    {
        _viewModel.CancelActive();
        await Shell.Current.GoToAsync("..");
    }
}
