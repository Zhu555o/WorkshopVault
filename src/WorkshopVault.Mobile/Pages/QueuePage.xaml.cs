using WorkshopVault.Mobile.Core.ViewModels;

namespace WorkshopVault.Mobile.Pages;

public partial class QueuePage : ContentPage
{
    private readonly MobileMainViewModel _viewModel;

    public QueuePage(MobileMainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    private void OnExportTaskClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: MobileDownloadTaskRow row }
            && _viewModel.ExportTaskCommand.CanExecute(row))
        {
            _viewModel.ExportTaskCommand.Execute(row);
        }
    }

    private void OnRetryTaskClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: MobileDownloadTaskRow row }
            && _viewModel.RetryDownloadCommand.CanExecute(row))
        {
            _viewModel.RetryDownloadCommand.Execute(row);
        }
    }

    private void OnCancelTaskClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: MobileDownloadTaskRow row }
            && _viewModel.CancelDownloadCommand.CanExecute(row))
        {
            _viewModel.CancelDownloadCommand.Execute(row);
        }
    }
}
