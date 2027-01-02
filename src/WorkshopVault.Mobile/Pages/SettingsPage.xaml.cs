using WorkshopVault.Mobile.Core.ViewModels;

namespace WorkshopVault.Mobile.Pages;

public partial class SettingsPage : ContentPage
{
    private readonly MobileSettingsViewModel _viewModel;

    public SettingsPage(MobileSettingsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    private void OnSelectGeneralClicked(object? sender, EventArgs e) => _viewModel.SelectedSectionIndex = 0;
    private void OnSelectNetworkClicked(object? sender, EventArgs e) => _viewModel.SelectedSectionIndex = 1;
    private void OnSelectStorageClicked(object? sender, EventArgs e) => _viewModel.SelectedSectionIndex = 2;
    private void OnSelectLicensesClicked(object? sender, EventArgs e) => _viewModel.SelectedSectionIndex = 3;
    private void OnSelectAboutClicked(object? sender, EventArgs e) => _viewModel.SelectedSectionIndex = 4;

    private void OnSelectTemplatePresetClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: string preset })
            _viewModel.FolderTemplate = preset;
    }

    private async void OnOpenLoginClicked(object? sender, EventArgs e)
    {
        await Shell.Current.GoToAsync(AppShell.LoginRoute);
    }
}
