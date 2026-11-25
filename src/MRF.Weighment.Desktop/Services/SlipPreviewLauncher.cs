using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Desktop.ViewModels;
using MRF.Weighment.Desktop.Views;

namespace MRF.Weighment.Desktop.Services;

/// <summary>Opens the slip preview for a weighment as a dialog owned by the main window.</summary>
public sealed class SlipPreviewLauncher
{
    private readonly IServiceProvider _services;

    public SlipPreviewLauncher(IServiceProvider services)
    {
        _services = services;
    }

    /// <summary>Returns an error message if the slip cannot be previewed, otherwise null.</summary>
    public async Task<string?> ShowAsync(Guid weighmentId)
    {
        var viewModel = _services.GetRequiredService<SlipPreviewViewModel>();
        if (!await viewModel.LoadAsync(weighmentId).ConfigureAwait(true))
        {
            return viewModel.ErrorMessage;
        }

        var window = new SlipPreviewWindow(viewModel) { Owner = System.Windows.Application.Current.MainWindow };
        window.ShowDialog();
        return null;
    }
}
