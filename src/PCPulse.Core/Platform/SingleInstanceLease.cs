using System.Security.Principal;
using System.Threading;

namespace PCPulse.Core.Platform;

/// <summary>
/// Межпроцессная аренда запуска приложения. Создаётся и освобождается
/// синхронно на одном потоке; ОС снимает владение при аварийном завершении.
/// </summary>
public sealed class SingleInstanceLease : IDisposable
{
    private Mutex? _mutex;
    private readonly int _ownerThreadId;

    private SingleInstanceLease(Mutex mutex)
    {
        _mutex = mutex;
        _ownerThreadId = Environment.CurrentManagedThreadId;
    }

    /// <summary>
    /// Возвращает null, если экземпляр продукта уже работает. Имя должно
    /// быть одинаковым для Portable и установленной версии.
    /// </summary>
    public static SingleInstanceLease? TryAcquire(string productId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productId);
        // Один пользователь может открывать приложение и через RDP, и
        // локально; оба процесса используют один каталог состояния.
        // Сеансы не разделяем, но другой пользователь имеет свой mutex.
        var options = new NamedWaitHandleOptions
        {
            CurrentUserOnly = true,
            CurrentSessionOnly = false
        };
        string name = "RKFSociety." + productId + ".Singleton";
        // На Windows CurrentUserOnly ограничивает ACL, а не пространство
        // имён. SID нужен, чтобы другой пользователь не столкнулся с этим
        // глобальным именем. В Unix namespace уже привязан к пользователю.
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            name += "." + (identity.User?.Value
                ?? throw new InvalidOperationException("Не удалось определить пользователя Windows."));
        }
        var mutex = new Mutex(initiallyOwned: false, name, options);
        try
        {
            bool owns;
            try { owns = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owns = true; }
            if (owns)
                return new SingleInstanceLease(mutex);
            mutex.Dispose();
            return null;
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_mutex is not { } mutex)
            return;
        // Mutex привязан к потоку: не освобождаем его из обработчика
        // асинхронного выхода или из потока, который его не захватывал.
        if (Environment.CurrentManagedThreadId != _ownerThreadId)
            throw new InvalidOperationException("Аренда экземпляра должна освобождаться потоком-владельцем.");

        _mutex = null;
        try { mutex.ReleaseMutex(); }
        finally { mutex.Dispose(); }
    }
}
