using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Options;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// Shell view model. Registration, sync and backup status are placeholders until the
/// phases that implement them (3, 7 and 9) wire in real services.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(IOptions<ApplicationOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Title = options.Value.DisplayName;
    }

    public string Title { get; }

    [ObservableProperty]
    private string _registrationStatus = "Installation not registered";

    [ObservableProperty]
    private string _syncStatus = "Cloud sync: not configured";

    [ObservableProperty]
    private string _backupStatus = "Last backup: never";
}
