namespace AccessDesk.Domain.Interfaces;

/// <summary>
/// Provides explicit transactional boundaries and atomic persistence for multi-step
/// governance workflows (state transition + audit record + notifications + domain events).
/// </summary>
public interface IUnitOfWork
{
    Task<int> SaveChangesAsync(CancellationToken ct = default);

    Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken ct = default);
}
