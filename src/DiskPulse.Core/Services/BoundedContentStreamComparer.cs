using System.Security.Cryptography;

namespace Cleaner;

internal enum ContentStreamComparisonStatus
{
    EqualBytes, DifferentBytes, LengthMismatch, InvalidInput, ConsentRequired,
    LimitReached, Cancelled, TimeLimit, Unavailable
}

/// <summary>
/// Результат сравнения только двух предоставленных потоков. Не является
/// свидетельством идентичности/неизменности объектов файловой системы.
/// </summary>
internal readonly record struct ContentStreamComparisonResult(ContentStreamComparisonStatus Status);

/// <summary>
/// Ограниченный последовательный сравнитель байтов без доступа к путям, ОС или сети.
/// Вызывающая сторона обязана предварительно получить безопасные неизменяемые
/// источники, начиная с позиции 0, и сама владеет их временем жизни. Данный этап
/// не предоставляет способ получить такие источники из живой файловой системы.
/// </summary>
internal static class BoundedContentStreamComparer
{
    internal const long MaxLogicalBytes = 64L * 1024 * 1024;
    internal const int BufferBytes = 64 * 1024;
    internal static readonly TimeSpan DefaultTimeLimit = TimeSpan.FromSeconds(30);

    internal static async Task<ContentStreamComparisonResult> CompareAsync(
        Stream first, Stream second, long expectedLength, bool explicitConsent,
        CancellationToken cancellationToken = default, TimeSpan? timeLimit = null)
    {
        if (!explicitConsent) return new(ContentStreamComparisonStatus.ConsentRequired);
        if (first is null || second is null || ReferenceEquals(first, second) || expectedLength <= 0 ||
            timeLimit is { } duration && (duration <= TimeSpan.Zero || duration > DefaultTimeLimit))
            return new(ContentStreamComparisonStatus.InvalidInput);
        if (expectedLength > MaxLogicalBytes) return new(ContentStreamComparisonStatus.LimitReached);
        if (cancellationToken.IsCancellationRequested) return new(ContentStreamComparisonStatus.Cancelled);

        using var deadline = new CancellationTokenSource(timeLimit ?? DefaultTimeLimit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked.Token;
        byte[] left = new byte[BufferBytes], right = new byte[BufferBytes];
        try
        {
            if (!first.CanRead || !second.CanRead) return new(ContentStreamComparisonStatus.InvalidInput);
            long remaining = expectedLength;
            bool equal = true;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(BufferBytes, remaining);
                if (!await FillAsync(first, left.AsMemory(0, count), token).ConfigureAwait(false) ||
                    !await FillAsync(second, right.AsMemory(0, count), token).ConfigureAwait(false))
                    return new(ContentStreamComparisonStatus.LengthMismatch);
                if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count))) equal = false;
                remaining -= count;
            }

            // Проверяем EOF у обоих источников даже при раннем отличии.
            // Это исключает ложное равенство префикса у более длинного потока.
            // Читается не более expectedLength + 1 байта из каждого.
            int firstExtra = await first.ReadAsync(left.AsMemory(0, 1), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            int secondExtra = await second.ReadAsync(right.AsMemory(0, 1), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (firstExtra != 0 || secondExtra != 0) return new(ContentStreamComparisonStatus.LengthMismatch);
            return new(equal ? ContentStreamComparisonStatus.EqualBytes : ContentStreamComparisonStatus.DifferentBytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(ContentStreamComparisonStatus.Cancelled);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return new(ContentStreamComparisonStatus.TimeLimit);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or
            NotSupportedException or OperationCanceledException or System.Security.SecurityException)
        {
            return new(ContentStreamComparisonStatus.Unavailable);
        }
        finally
        {
            // Не оставляем прочитанные байты в общих пулах или диагностике.
            CryptographicOperations.ZeroMemory(left);
            CryptographicOperations.ZeroMemory(right);
        }
    }

    private static async ValueTask<bool> FillAsync(Stream source, Memory<byte> destination, CancellationToken token)
    {
        while (!destination.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int count = await source.ReadAsync(destination, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (count < 0 || count > destination.Length)
                throw new IOException("Invalid stream read count.");
            if (count == 0) return false;
            destination = destination[count..];
        }
        return true;
    }
}
