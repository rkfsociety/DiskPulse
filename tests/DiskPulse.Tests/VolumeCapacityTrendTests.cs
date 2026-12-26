using Xunit;

namespace Cleaner.Tests;

public sealed class VolumeCapacityTrendTests
{
    private static readonly DateTimeOffset Start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string First = @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\";
    private const string Second = @"\\?\Volume{12345678-9abc-def0-1234-56789abcdef0}\";
    private const long GiB = 1024L * 1024 * 1024;
    private const long Total = 512 * GiB;
    private static readonly int[] Hours = [0, 36, 78, 105, 144, 192];

    private static VolumeInventoryEntry Entry(long free, long total = Total, string id = First) =>
        new(id, [@"C:\"], null, "NTFS", VolumeInventoryKind.Fixed, VolumeInventoryAvailability.Available,
            total, free, null, null);

    private static VolumeCapacitySample Sample(int hours, long free, long total = Total, string id = First)
    {
        Assert.True(VolumeCapacityHistoryService.TryGetVolumeKey(Entry(free, total, id), out var key));
        return new(key, Start.AddHours(hours), total, free, null);
    }

    private static VolumeCapacitySample[] Falling(long startFree = 220 * GiB) =>
        Hours.Select(hour => Sample(hour, startFree - hour * GiB)).ToArray();

    private static VolumeCapacityTrend Estimate(VolumeCapacitySample[] samples, long currentFree,
        DateTimeOffset? now = null, long total = Total, bool unique = true,
        VolumeCapacityHistoryStatus status = VolumeCapacityHistoryStatus.Available) =>
        VolumeCapacityTrendService.Estimate(Entry(currentFree, total), new(status, samples),
            now ?? Start.AddHours(192), unique);

    [Fact]
    public void StrongIrregularMeasuredDeclineUsesActualTimeAndFiniteEstimate()
    {
        var samples = Falling();
        // Посторонний том и перемешанный порядок не влияют на результат.
        var trend = Estimate(samples.Reverse().Append(Sample(191, 1, id: Second)).ToArray(), samples[^1].FreeBytes);
        Assert.Equal(VolumeCapacityTrendStatus.Decreasing, trend.Status);
        Assert.Equal(6, trend.ObservationCount);
        Assert.Equal<TimeSpan?>(TimeSpan.FromDays(8), trend.ObservedSpan);
        var expired = Estimate(samples, samples[^1].FreeBytes, Start.AddHours(224));
        Assert.Equal(VolumeCapacityTrendStatus.Decreasing, expired.Status);
        Assert.Null(expired.EstimatedDaysToZero);
        Assert.Equal<DateTimeOffset?>(samples[^1].ObservedAt, trend.LatestObservedAt);
        Assert.Equal(-24 * (double)GiB, trend.FreeBytesPerDay!.Value, precision: 3);
        Assert.Equal<double?>(1d, trend.DirectionAgreement);
        Assert.Equal(28d / 24, trend.EstimatedDaysToZero!.Value, precision: 6);
        Assert.Equal(samples[0].VolumeKey, trend.VolumeKey);
        Assert.Equal<long?>(Total, trend.CapacityBytes);
    }

    [Fact]
    public void SameDayUsesOnlyLatestRealSampleAndIdenticalTimestampDuplicatesDoNotMultiplyEvidence()
    {
        var samples = Falling();
        var input = samples.Append(Sample(2, 218 * GiB)).Append(samples[1]).ToArray();
        var trend = Estimate(input, samples[^1].FreeBytes);
        Assert.Equal(VolumeCapacityTrendStatus.Decreasing, trend.Status);
        Assert.Equal(6, trend.ObservationCount);
        Assert.Equal<TimeSpan?>(TimeSpan.FromHours(190), trend.ObservedSpan);
        Assert.Equal(-24 * (double)GiB, trend.FreeBytesPerDay!.Value, precision: 3);
    }

    [Fact]
    public void IncreasingAndLongHorizonNeverPredictTimeToZero()
    {
        var increasing = Hours.Select(hour => Sample(hour, 10 * GiB + hour * GiB)).ToArray();
        var rise = Estimate(increasing, increasing[^1].FreeBytes);
        Assert.Equal(VolumeCapacityTrendStatus.Increasing, rise.Status);
        Assert.Equal(24 * (double)GiB, rise.FreeBytesPerDay!.Value, precision: 3);
        Assert.Null(rise.EstimatedDaysToZero);
        var far = Hours.Select(h => Sample(h, 500 * GiB - h * GiB / 24)).ToArray();
        var forecast = Estimate(far, far[^1].FreeBytes);
        Assert.Equal(VolumeCapacityTrendStatus.Decreasing, forecast.Status);
        Assert.Null(forecast.EstimatedDaysToZero);
    }

    [Fact]
    public void NoGuessForTooFewDaysShortSpanOrMissingGap()
    {
        var samples = Falling();
        Assert.Equal(VolumeCapacityTrendStatus.InsufficientHistory,
            Estimate(samples.Skip(3).ToArray(), samples[^1].FreeBytes).Status);
        var shortSpan = new[] { 0, 24, 48, 72, 96 }.Select(h => Sample(h, 220 * GiB - h * GiB)).ToArray();
        Assert.Equal(VolumeCapacityTrendStatus.InsufficientHistory,
            Estimate(shortSpan, shortSpan[^1].FreeBytes, Start.AddHours(96)).Status);
        var gap = new[] { 0, 24, 48, 144, 168, 192 }.Select(h => Sample(h, 220 * GiB - h * GiB)).ToArray();
        var estimated = Estimate(gap, gap[^1].FreeBytes);
        Assert.Equal(VolumeCapacityTrendStatus.InsufficientHistory, estimated.Status);
        Assert.Null(estimated.FreeBytesPerDay);
        Assert.Null(estimated.EstimatedDaysToZero);
    }

    [Fact]
    public void CapacityChangeEvenWithinSameDayAndCurrentDivergenceInvalidate()
    {
        var samples = Falling();
        var changed = samples.Append(Sample(1, 100 * GiB, Total + GiB)).ToArray();
        Assert.Equal(VolumeCapacityTrendStatus.CapacityChanged, Estimate(changed, samples[^1].FreeBytes).Status);
        Assert.Equal(VolumeCapacityTrendStatus.CapacityChanged,
            Estimate(samples, samples[^1].FreeBytes, total: Total + GiB).Status);
        Assert.Equal(VolumeCapacityTrendStatus.CurrentReadingChanged,
            Estimate(samples, samples[^1].FreeBytes + 5 * GiB).Status);
        Assert.Equal(VolumeCapacityTrendStatus.CurrentReadingChanged,
            Estimate(samples, 0).Status);
        var empty = Hours.Select(h => Sample(h, (192 - h) * GiB)).ToArray();
        var zero = Estimate(empty, 0);
        Assert.Equal(VolumeCapacityTrendStatus.LatestEmpty, zero.Status);
        Assert.Null(zero.EstimatedDaysToZero);
    }

    [Fact]
    public void StaleFutureConflictingInvalidAndWeakSignalsDoNotForecast()
    {
        var samples = Falling();
        Assert.Equal(VolumeCapacityTrendStatus.Stale,
            Estimate(samples, samples[^1].FreeBytes, Start.AddHours(241)).Status);
        foreach (var invalid in new[]
        {
            samples.Append(Sample(193, 1)).ToArray(),
            samples.Append(Sample(36, 99)).ToArray(),
            samples.Append(Sample(1, -1)).ToArray()
        })
        {
            var result = Estimate(invalid, samples[^1].FreeBytes);
            Assert.Equal(VolumeCapacityTrendStatus.Unstable, result.Status);
            Assert.Null(result.EstimatedDaysToZero);
        }
        var weak = Hours.Select(h => Sample(h, 100 * GiB - h)).ToArray();
        Assert.Equal(VolumeCapacityTrendStatus.Unstable, Estimate(weak, weak[^1].FreeBytes).Status);
        var oscillating = Hours.Select((h, i) => Sample(h, (i % 2 == 0 ? 200 : 20) * GiB)).ToArray();
        Assert.Equal(VolumeCapacityTrendStatus.Unstable, Estimate(oscillating, oscillating[^1].FreeBytes).Status);
    }

    [Fact]
    public void UnverifiedOrBackupHistoryAndOtherIdentityNeverYieldTrend()
    {
        var samples = Falling();
        foreach (var state in new[] { VolumeCapacityHistoryStatus.BackupAvailable, VolumeCapacityHistoryStatus.RecoveryRequired,
            VolumeCapacityHistoryStatus.Unavailable, VolumeCapacityHistoryStatus.Busy, VolumeCapacityHistoryStatus.WriteBlocked })
            Assert.Equal(VolumeCapacityTrendStatus.Unavailable, Estimate(samples, samples[^1].FreeBytes, status: state).Status);
        Assert.Equal(VolumeCapacityTrendStatus.Unavailable, Estimate(samples, samples[^1].FreeBytes, unique: false).Status);
        var different = VolumeCapacityTrendService.Estimate(Entry(samples[^1].FreeBytes, id: Second),
            new(VolumeCapacityHistoryStatus.Available, samples), Start.AddHours(192), true);
        Assert.Equal(VolumeCapacityTrendStatus.InsufficientHistory, different.Status);
    }

    [Fact]
    public void InventoryBindingRequiresFreshCompleteUniqueGuidEvenWithUnavailableDuplicate()
    {
        DateTimeOffset now = Start.AddHours(192);
        var first = Entry(10 * GiB);
        var second = Entry(20 * GiB, id: Second);
        Assert.True(VolumeCapacityHistoryService.TryGetVolumeKey(first, out var firstKey));
        Assert.True(VolumeCapacityHistoryService.TryGetVolumeKey(second, out var secondKey));
        var duplicate = first with { Availability = VolumeInventoryAvailability.Unavailable };
        var snapshot = new VolumeInventorySnapshot(now, [first, duplicate, second], true);
        var unique = VolumeCapacityTrendService.GetFreshUniqueVolumeKeys(snapshot, now);
        Assert.DoesNotContain(firstKey, unique);
        Assert.Contains(secondKey, unique);
        var unknownDuplicate = duplicate with { Kind = VolumeInventoryKind.Unknown };
        Assert.DoesNotContain(firstKey, VolumeCapacityTrendService.GetFreshUniqueVolumeKeys(snapshot with { Volumes = [first, unknownDuplicate, second] }, now));
        Assert.Empty(VolumeCapacityTrendService.GetFreshUniqueVolumeKeys(snapshot with { Complete = false }, now));
        Assert.Empty(VolumeCapacityTrendService.GetFreshUniqueVolumeKeys(snapshot with { ObservedAt = now.AddMinutes(-3) }, now));
        Assert.Empty(VolumeCapacityTrendService.GetFreshUniqueVolumeKeys(snapshot with { ObservedAt = now.AddMinutes(1) }, now));
    }

    [Fact]
    public void HugeCapacityDifferencesRemainFiniteAndNoOverflow()
    {
        long total = long.MaxValue;
        const long step = 10_000_000_000_000_000L;
        var samples = Hours.Select(h => Sample(h, 3_000_000_000_000_000_000L - h * step, total)).ToArray();
        var trend = Estimate(samples, samples[^1].FreeBytes, total: total);
        Assert.Equal(VolumeCapacityTrendStatus.Decreasing, trend.Status);
        Assert.True(double.IsFinite(trend.FreeBytesPerDay!.Value));
        Assert.True(trend.EstimatedDaysToZero is > 0 and <= 16);
    }
}
