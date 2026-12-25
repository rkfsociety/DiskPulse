using System.Security.Principal;

namespace Cleaner;

/// <summary>
/// Единственный самостоятельный процесс DiskPulse на пользователя, включая
/// параллельные сеансы. Имя не зависит от версии или каталога установки.
/// </summary>
internal sealed class StandaloneInstanceLease : IDisposable
{
    private readonly Mutex _mutex;
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private bool _disposed;

    private StandaloneInstanceLease(Mutex mutex) => _mutex = mutex;

    internal static string InstanceName
    {
        get
        {
            const string product = "RKFSociety.DiskPulse.Singleton";
            if (!OperatingSystem.IsWindows()) return product;

            // ACL CurrentUserOnly ограничивает доступ, но сам глобальный
            // namespace Windows общий. SID разделяет имена разных пользователей.
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value
                ?? throw new InvalidOperationException("Не удалось определить пользователя DiskPulse.");
            return product + "." + sid;
        }
    }

    internal static StandaloneInstanceLease? TryAcquire(string name, TimeSpan? wait = null)
    {
        // Пользовательские данные общие между сеансами одного пользователя.
        // ОС изолирует имя от других пользователей; разные продукты имеют разные имена.
        var mutex = new Mutex(initiallyOwned: false, name, new NamedWaitHandleOptions
        {
            CurrentUserOnly = true,
            CurrentSessionOnly = false
        });
        try
        {
            bool acquired;
            try
            {
                acquired = mutex.WaitOne(wait ?? TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                // ОС передаёт владение ожидающему потоку после аварии владельца.
                acquired = true;
            }

            if (acquired)
                return new StandaloneInstanceLease(mutex);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }

        mutex.Dispose();
        return null;
    }

    // Main выполняет синхронный цикл UI и освобождает mutex на том же потоке.
    // Никогда не освобождаем захват из другого потока или процесса.
    public void Dispose()
    {
        if (_disposed) return;
        if (_ownerThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Блокировка запуска принадлежит другому потоку.");

        _mutex.ReleaseMutex();
        _mutex.Dispose();
        _disposed = true;
    }
}
