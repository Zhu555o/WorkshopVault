using WorkshopVault.Mobile.Core.ViewModels;

namespace WorkshopVault.Mobile.Pages;

public partial class ComparePage : ContentPage
{
    private readonly MobileMainViewModel _viewModel;

    public ComparePage(MobileMainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    private void OnBaseManifestPickerChanged(object? sender, EventArgs e)
    {
        if (sender is Picker { SelectedItem: string selected } && !string.IsNullOrWhiteSpace(selected))
            _viewModel.DiffBaseManifest = selected;
    }

    private void OnTargetManifestPickerChanged(object? sender, EventArgs e)
    {
        if (sender is Picker { SelectedItem: string selected } && !string.IsNullOrWhiteSpace(selected))
            _viewModel.DiffTargetManifest = selected;
    }
}
