using WorkshopVault.Mobile.Core.ViewModels;

namespace WorkshopVault.Mobile.Pages;

public partial class HistoryPage : ContentPage
{
    private readonly MobileMainViewModel _viewModel;

    public HistoryPage(MobileMainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    private async void OnOpenLoginClicked(object? sender, EventArgs e)
    {
        await Shell.Current.GoToAsync(AppShell.LoginRoute);
    }

    private void OnRecentQueryClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: string query }
            && _viewModel.UseRecentQueryCommand.CanExecute(query))
        {
            _viewModel.UseRecentQueryCommand.Execute(query);
        }
    }

    private void OnDownloadRevisionClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: MobileRevisionRow row }
            && _viewModel.DownloadSingleRevisionCommand.CanExecute(row))
        {
            _viewModel.DownloadSingleRevisionCommand.Execute(row);
        }
    }

    private void OnVerifyRevisionClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: MobileRevisionRow row }
            && _viewModel.VerifyLocalDownloadCommand.CanExecute(row))
        {
            _viewModel.VerifyLocalDownloadCommand.Execute(row);
        }
    }
}
