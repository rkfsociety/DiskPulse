namespace DiskPulse.PulseModule.Views;

/// <summary>
/// Время жизни сохранённой страницы модуля; видимость отличается от выгрузки.
/// Вызывается владельцем на UI-потоке. Источники отмены освобождаются
/// самим выполняющимся действием после завершения.
/// </summary>
public sealed class RetainedOperationLifetime
{
    private bool _everAttached;
    public bool IsAttached { get; private set; }
    public bool IsDisposed { get; private set; }

    /// <returns>True только при первом подключении страницы.</returns>
    public bool Attach()
    {
        if (IsDisposed) return false;
        IsAttached = true;
        bool first = !_everAttached;
        _everAttached = true;
        return first;
    }

    /// <summary>Навигация отменяет только ещё не подтверждённое действие.</summary>
    public void Detach(CancellationTokenSource? pendingConfirmation = null)
    {
        IsAttached = false;
        pendingConfirmation?.Cancel();
    }

    public bool Dispose(params CancellationTokenSource?[] active)
    {
        if (IsDisposed) return false;
        IsDisposed = true;
        IsAttached = false;
        foreach (var operation in active) operation?.Cancel();
        return true;
    }

    public bool CanPublish(CancellationTokenSource? current, CancellationTokenSource operation) =>
        !IsDisposed && ReferenceEquals(current, operation) && !operation.IsCancellationRequested;

    public bool CanAcceptConfirmation(CancellationTokenSource? current, CancellationTokenSource operation) =>
        IsAttached && CanPublish(current, operation);
}

/// <summary>
/// Один конфликтующий пользовательский анализ/индекс либо удаление.
/// Не блокирует навигацию, чтение сводок или отдельные безопасные действия.
/// Все вызывающие из одного модуля работают на UI-потоке.
/// </summary>
public sealed class ModuleOperationAdmission
{
    private Lease? _active;
    private bool _analysis;
    public bool AnalysisActive => _active is not null && _analysis;
    public bool MutationActive => _active is not null && !_analysis;
    public bool CanAnalyze => _active is null;
    public bool CanMutate => _active is null;
    public event Action? Changed;

    public IDisposable? TryEnterAnalysis() => TryEnter(analysis: true);
    public IDisposable? TryEnterMutation() => TryEnter(analysis: false);

    private IDisposable? TryEnter(bool analysis)
    {
        if (_active is not null) return null;
        _analysis = analysis;
        var lease = new Lease(this);
        _active = lease;
        try { Changed?.Invoke(); }
        catch
        {
            // Ошибка обновления интерфейса не должна оставлять занятый слот.
            if (ReferenceEquals(_active, lease)) _active = null;
            throw;
        }
        return lease;
    }

    private void Leave(Lease lease)
    {
        if (!ReferenceEquals(_active, lease)) return;
        _active = null;
        Changed?.Invoke();
    }

    private sealed class Lease(ModuleOperationAdmission owner) : IDisposable
    {
        public void Dispose() => owner.Leave(this);
    }
}
