using DiskPulse.PulseModule.Views;
using Xunit;

namespace Cleaner.Tests;

/// <summary>Синтетические операции без доступа к томам и без запуска Avalonia.</summary>
public sealed class RetainedOperationLifetimeTests
{
    [Fact]
    public async Task ActiveOperationFinishesWhileHiddenAndReattachDoesNotRestart()
    {
        var lifetime = new RetainedOperationLifetime();
        using var cts = new CancellationTokenSource();
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        int? result = null;
        if (lifetime.Attach()) starts++;
        async Task FinishAsync()
        {
            int value = await completion.Task;
            if (lifetime.CanPublish(cts, cts)) result = value;
        }
        Task pending = FinishAsync();
        lifetime.Detach();
        Assert.False(lifetime.IsAttached);
        Assert.False(cts.IsCancellationRequested);
        completion.SetResult(42);
        await pending;
        Assert.Equal<int?>(42, result);
        if (lifetime.Attach()) starts++;
        Assert.True(lifetime.IsAttached);
        Assert.Equal(1, starts);
        Assert.Equal<int?>(42, result);
    }

    [Fact]
    public void NavigationCancelsOnlyPendingConfirmationAndNeverAcceptsLateConsent()
    {
        var lifetime = new RetainedOperationLifetime();
        lifetime.Attach();
        using var waiting = new CancellationTokenSource();
        Assert.True(lifetime.CanAcceptConfirmation(waiting, waiting));
        lifetime.Detach(waiting);
        Assert.True(waiting.IsCancellationRequested);
        Assert.False(lifetime.CanAcceptConfirmation(waiting, waiting));
        lifetime.Attach();
        Assert.False(lifetime.CanAcceptConfirmation(waiting, waiting));
        using var confirmed = new CancellationTokenSource();
        Assert.True(lifetime.CanAcceptConfirmation(confirmed, confirmed));
        lifetime.Detach();
        Assert.False(confirmed.IsCancellationRequested);
        Assert.True(lifetime.CanPublish(confirmed, confirmed));
    }

    [Fact]
    public void ExplicitCancelAndChangedOperationRejectLatePublication()
    {
        var lifetime = new RetainedOperationLifetime();
        lifetime.Attach();
        using var old = new CancellationTokenSource();
        using var current = new CancellationTokenSource();
        Assert.False(lifetime.CanPublish(current, old));
        current.Cancel();
        Assert.False(lifetime.CanPublish(current, current));
        lifetime.Detach();
        Assert.False(lifetime.CanPublish(current, current));
    }

    [Fact]
    public void ActualDisposeCancelsEveryOwnedOperationAndCannotReattach()
    {
        var lifetime = new RetainedOperationLifetime();
        lifetime.Attach();
        using var read = new CancellationTokenSource();
        using var analysis = new CancellationTokenSource();
        Assert.True(lifetime.Dispose(read, analysis));
        Assert.True(read.IsCancellationRequested);
        Assert.True(analysis.IsCancellationRequested);
        Assert.True(lifetime.IsDisposed);
        Assert.False(lifetime.Attach());
        Assert.False(lifetime.IsAttached);
        Assert.False(lifetime.CanPublish(read, read));
        Assert.False(lifetime.CanPublish(analysis, analysis));
        Assert.False(lifetime.Dispose());
    }

    [Fact]
    public void AdmissionIsHeldAcrossNavigationAndPreventsConflictingMutation()
    {
        var admission = new ModuleOperationAdmission();
        var lifetime = new RetainedOperationLifetime();
        lifetime.Attach();
        using var cts = new CancellationTokenSource();
        using var first = admission.TryEnterAnalysis();
        Assert.NotNull(first);
        Assert.True(admission.AnalysisActive);
        lifetime.Detach();
        Assert.Null(admission.TryEnterMutation());
        Assert.Null(admission.TryEnterAnalysis());
        lifetime.Attach();
        Assert.True(lifetime.CanPublish(cts, cts));
        first!.Dispose();
        using var mutation = admission.TryEnterMutation();
        Assert.NotNull(mutation);
        Assert.True(admission.MutationActive);
        Assert.Null(admission.TryEnterAnalysis());
        first.Dispose();
        Assert.True(admission.MutationActive);
        mutation!.Dispose();
        Assert.True(admission.CanAnalyze);
        Assert.True(admission.CanMutate);
    }

    [Fact]
    public void AdmissionIsReleasedEvenIfUiNotificationFails()
    {
        var admission = new ModuleOperationAdmission();
        Action fail = () => throw new InvalidOperationException("synthetic UI failure");
        admission.Changed += fail;
        Assert.Throws<InvalidOperationException>(() => admission.TryEnterAnalysis());
        Assert.False(admission.AnalysisActive);
        admission.Changed -= fail;
        using var mutation = admission.TryEnterMutation();
        Assert.NotNull(mutation);
    }

    [Fact]
    public async Task CancelledBackgroundOperationKeepsGuardUntilItsWorkerFinishes()
    {
        var admission = new ModuleOperationAdmission();
        var lifetime = new RetainedOperationLifetime();
        lifetime.Attach();
        using var cts = new CancellationTokenSource();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task RunAsync()
        {
            using var lease = admission.TryEnterAnalysis();
            Assert.NotNull(lease);
            await done.Task;
            Assert.False(lifetime.CanPublish(cts, cts));
        }
        var pending = RunAsync();
        lifetime.Detach();
        cts.Cancel();
        Assert.Null(admission.TryEnterMutation());
        done.SetResult();
        await pending;
        using var mutation = admission.TryEnterMutation();
        Assert.NotNull(mutation);
    }
}
