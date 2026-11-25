using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Security;

namespace MRF.Weighment.Desktop.ViewModels;

public sealed partial class LoginViewModel : ViewModelBase
{
    public LoginViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
    }

    [ObservableProperty]
    private string _username = string.Empty;

    public SignedInUser? SignedIn { get; private set; }

    public Task<bool> SignInAsync(string password) =>
        RunAsync<AuthenticationService>(async auth => SignedIn = await auth.SignInAsync(Username, password).ConfigureAwait(true));
}

public sealed class ChangePasswordViewModel : ViewModelBase
{
    public ChangePasswordViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
    }

    public Task<bool> ChangeAsync(string current, string newPassword, string confirm)
    {
        if (newPassword != confirm)
        {
            ErrorMessage = "The new passwords do not match.";
            return Task.FromResult(false);
        }

        return RunAsync<AuthenticationService>(auth => auth.ChangeOwnPasswordAsync(current, newPassword));
    }
}
