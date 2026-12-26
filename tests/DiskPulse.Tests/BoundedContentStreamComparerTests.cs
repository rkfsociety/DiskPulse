using Xunit;

namespace Cleaner.Tests;

public sealed class BoundedContentStreamComparerTests
{
    private static Task<ContentStreamComparisonResult> Compare(Stream first, Stream second, long length,
        bool consent = true, CancellationToken token = default, TimeSpan? time = null) =>
        BoundedContentStreamComparer.CompareAsync(first, second, length, consent, token, time);

    [Fact]
    public async Task EqualAndDifferentAcrossBufferBoundariesAndShortReads()
    {
        int count = BoundedContentStreamComparer.BufferBytes * 2 + 19;
        byte[] left = Enumerable.Range(0, count).Select(i => (byte)(i % 251)).ToArray();
        byte[] right = left.ToArray();
        using var a = new ChunkStream(left, 17);
        using var b = new ChunkStream(right, 509);
        Assert.Equal(ContentStreamComparisonStatus.EqualBytes, (await Compare(a, b, count)).Status);
        Assert.Equal(count, a.TotalRead);
        Assert.Equal(count, b.TotalRead);
        right[^1] ^= 0x80;
        using var c = new ChunkStream(left, 1024);
        using var d = new ChunkStream(right, 4096);
        Assert.Equal(ContentStreamComparisonStatus.DifferentBytes, (await Compare(c, d, count)).Status);
        Assert.Equal(count, c.TotalRead);
        Assert.Equal(count, d.TotalRead);
    }

    [Theory]
    [InlineData(2, 3, 3)]
    [InlineData(3, 2, 3)]
    [InlineData(4, 3, 3)]
    [InlineData(3, 4, 3)]
    [InlineData(2, 2, 3)]
    public async Task ShortOrLongStreamDoesNotClaimEquality(int left, int right, int expected)
    {
        using var a = new ChunkStream(new byte[left], 1);
        using var b = new ChunkStream(new byte[right], 1);
        Assert.Equal(ContentStreamComparisonStatus.LengthMismatch, (await Compare(a, b, expected)).Status);
        Assert.InRange(a.TotalRead, 0, expected + 1);
        Assert.InRange(b.TotalRead, 0, expected + 1);
    }

    [Fact]
    public async Task PolicyRejectionsAndPreCancelledRequestReadNoBytes()
    {
        using var a = new ChunkStream([1], 1);
        using var b = new ChunkStream([1], 1);
        Assert.Equal(ContentStreamComparisonStatus.ConsentRequired, (await Compare(a, b, 1, consent: false)).Status);
        Assert.Equal(ContentStreamComparisonStatus.InvalidInput, (await Compare(a, a, 1)).Status);
        Assert.Equal(ContentStreamComparisonStatus.InvalidInput, (await Compare(a, b, 0)).Status);
        Assert.Equal(ContentStreamComparisonStatus.InvalidInput, (await Compare(a, b, 1, time: TimeSpan.Zero)).Status);
        Assert.Equal(ContentStreamComparisonStatus.LimitReached, (await Compare(a, b, BoundedContentStreamComparer.MaxLogicalBytes + 1)).Status);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(ContentStreamComparisonStatus.Cancelled, (await Compare(a, b, 1, token: cts.Token)).Status);
        Assert.Equal(0, a.ReadCalls);
        Assert.Equal(0, b.ReadCalls);
    }

    [Fact]
    public async Task ExplicitCancellationDuringReadDoesNotReturnPartialEquality()
    {
        using var cts = new CancellationTokenSource();
        using var a = new ChunkStream([1, 2], 1, onRead: cts.Cancel);
        using var b = new ChunkStream([1, 2], 1);
        Assert.Equal(ContentStreamComparisonStatus.Cancelled, (await Compare(a, b, 2, token: cts.Token)).Status);
        Assert.Equal(0, b.ReadCalls);
    }

    [Fact]
    public async Task DeadlineCancelsCooperativeStreamAndReportsTimeLimit()
    {
        using var a = new WaitingStream();
        using var b = new ChunkStream([1], 1);
        Assert.Equal(ContentStreamComparisonStatus.TimeLimit,
            (await Compare(a, b, 1, time: TimeSpan.FromMilliseconds(20))).Status);
        Assert.Equal(0, b.ReadCalls);
    }

    [Fact]
    public async Task IoFailureReturnsUnavailableWithoutContentOrExceptionDetails()
    {
        using var a = new ChunkStream([1], 1, onRead: () => throw new IOException("synthetic private detail"));
        using var b = new ChunkStream([1], 1);
        Assert.Equal(ContentStreamComparisonStatus.Unavailable, (await Compare(a, b, 1)).Status);
        Assert.Equal(0, b.ReadCalls);
    }

    private sealed class ChunkStream(byte[] data, int maxChunk, Action? onRead = null) : MemoryStream(data, writable: false)
    {
        public int ReadCalls { get; private set; }
        public int TotalRead { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            onRead?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            int received = Read(buffer.Span[..Math.Min(maxChunk, buffer.Length)]);
            TotalRead += received;
            return ValueTask.FromResult(received);
        }
    }

    private sealed class WaitingStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
