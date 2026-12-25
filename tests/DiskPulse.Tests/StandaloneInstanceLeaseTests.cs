using Xunit;

namespace Cleaner.Tests;

public class StandaloneInstanceLeaseTests
{
    private static string NewKey() => "RKFSOCIETY.DiskPulse.Tests." + Guid.NewGuid().ToString("N");

    [Fact]
    public void ProductionNameIsStableAndProductSpecific()
    {
        var name = StandaloneInstanceLease.InstanceName;
        Assert.Equal(name, StandaloneInstanceLease.InstanceName);
        if (OperatingSystem.IsWindows())
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            Assert.Equal("RKFSociety.DiskPulse.Singleton." + identity.User!.Value, name);
        }
        else
        {
            Assert.Equal("RKFSociety.DiskPulse.Singleton", name);
        }
    }

    [Fact]
    public void SecondLaunchCannotAcquireUntilOwnerReleases()
    {
        var key = NewKey();
        var owner = StandaloneInstanceLease.TryAcquire(key);
        Assert.NotNull(owner);
        using (owner)
        {
            Assert.False(OnSeparateThread(() =>
            {
                using var second = StandaloneInstanceLease.TryAcquire(key);
                return second is not null;
            }));
            Assert.True(OnSeparateThread(() =>
            {
                using var otherProduct = StandaloneInstanceLease.TryAcquire(key + ".other-product");
                return otherProduct is not null;
            }));
        }

        Assert.True(OnSeparateThread(() =>
        {
            using var next = StandaloneInstanceLease.TryAcquire(key);
            return next is not null;
        }));
    }

    [Fact]
    public void AbandonedOwnerAllowsRestart()
    {
        var key = NewKey();
        // Имитация аварийного выхода владельца без явного ReleaseMutex.
        var abandoned = OnSeparateThread(() => StandaloneInstanceLease.TryAcquire(key));
        Assert.NotNull(abandoned);
        using var restarted = StandaloneInstanceLease.TryAcquire(key, TimeSpan.FromSeconds(2));
        Assert.NotNull(restarted);
        GC.KeepAlive(abandoned);
    }

    [Fact]
    public void OnlyTheOwnerThreadCanRelease()
    {
        using var owner = StandaloneInstanceLease.TryAcquire(NewKey());
        Assert.NotNull(owner);
        Assert.True(OnSeparateThread(() =>
        {
            try { owner!.Dispose(); return false; }
            catch (InvalidOperationException) { return true; }
        }));
        // Владелец освобождает блокировку в конце теста.
    }

    private static T OnSeparateThread<T>(Func<T> callback)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(callback()); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true };
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("Тестовый поток блокировки не завершился.");
        return completion.Task.GetAwaiter().GetResult();
    }
}
