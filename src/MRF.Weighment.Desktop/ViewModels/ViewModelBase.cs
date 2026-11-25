using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Domain.Common;
using Serilog;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// Runs each user action in its own DI scope (fresh unit of work) and turns expected
/// business errors into a message for the screen; unexpected errors are logged.
/// </summary>
public abstract partial class ViewModelBase : ObservableObject
{
    private readonly IServiceScopeFactory _scopes;

    protected ViewModelBase(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _isBusy;

    protected async Task<bool> RunAsync<TService>(Func<TService, Task> action)
        where TService : notnull
    {
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            await action(scope.ServiceProvider.GetRequiredService<TService>()).ConfigureAwait(true);
            return true;
        }
        catch (Exception ex) when (ex is DomainException or AuthenticationFailedException or AccessDeniedException
                                       or NotFoundException or ConcurrencyException or ConfigurationInvalidException)
        {
            ErrorMessage = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unexpected error in {ViewModel}", GetType().Name);
            ErrorMessage = "An unexpected error occurred. Details were written to the log.";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
