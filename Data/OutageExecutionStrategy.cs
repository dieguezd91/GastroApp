using GastroApp.Services;
using Microsoft.EntityFrameworkCore.Storage;

namespace GastroApp.Data;

/// <summary>
/// Runs every query and save once, and turns an outage into a <see cref="DatabaseUnavailableException"/> that a person
/// can read. It does not retry: whoever started the operation decides.
/// </summary>
public sealed class OutageExecutionStrategy(ExecutionStrategyDependencies dependencies) : IExecutionStrategy
{
    public bool RetriesOnFailure => false;

    public TResult Execute<TState, TResult>(
        TState state,
        Func<Microsoft.EntityFrameworkCore.DbContext, TState, TResult> operation,
        Func<Microsoft.EntityFrameworkCore.DbContext, TState, ExecutionResult<TResult>>? verifySucceeded)
    {
        try
        {
            return operation(dependencies.CurrentContext.Context, state);
        }
        catch (Exception ex) when (ex is not DatabaseUnavailableException && DatabaseFailure.IsOutage(ex))
        {
            throw new DatabaseUnavailableException(ex);
        }
    }

    public async Task<TResult> ExecuteAsync<TState, TResult>(
        TState state,
        Func<Microsoft.EntityFrameworkCore.DbContext, TState, CancellationToken, Task<TResult>> operation,
        Func<Microsoft.EntityFrameworkCore.DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await operation(dependencies.CurrentContext.Context, state, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not DatabaseUnavailableException && DatabaseFailure.IsOutage(ex))
        {
            throw new DatabaseUnavailableException(ex);
        }
    }
}
