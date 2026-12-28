using System.Security;

namespace Cleaner;

internal enum ManualContentComparisonStatus
{
    ConsentRequired, UnsupportedPlatform, InvalidSelection, UnsafePathOrMetadata, Busy,
    Cancelled, TimeLimit, Unavailable, LimitReached, SameFileIdentity,
    DifferentLength, LengthMismatchOrChanged, EqualDefaultStream, DifferentDefaultStream
}

/// <summary>Только результат основной последовательности байтов, не разрешение на удаление.</summary>
internal sealed record ManualContentComparisonResult(
    ManualContentComparisonStatus Status, long? FirstLength = null, long? SecondLength = null,
    bool DistinctFileIdentitiesObserved = false, bool MultipleLinksObserved = false)
{
    internal long? ReclaimablePhysicalBytes => null;
}

internal static class ManualContentComparison
{
    private static readonly SemaphoreSlim SinglePair = new(1, 1);

    // Строки получены из системного выбора файлов, не из сохранённого индекса.
    // Явное согласие на эту пару включает предупреждение о возможной гидратации.
    internal static async Task<ManualContentComparisonResult> CompareAsync(string first, string second,
        bool consentToReadWithRecallWarning, CancellationToken cancellationToken = default)
    {
        if (!consentToReadWithRecallWarning) return new(ManualContentComparisonStatus.ConsentRequired);
        if (!OperatingSystem.IsWindows()) return new(ManualContentComparisonStatus.UnsupportedPlatform);
        if (cancellationToken.IsCancellationRequested) return new(ManualContentComparisonStatus.Cancelled);
        if (!ManualWindowsPath.TryParse(first, out var a) || !ManualWindowsPath.TryParse(second, out var b) ||
            string.Equals(first, second, StringComparison.Ordinal))
            return new(ManualContentComparisonStatus.InvalidSelection);
        if (!SinglePair.Wait(0)) return new(ManualContentComparisonStatus.Busy);
        try
        {
            using var timeout = new CancellationTokenSource(BoundedContentStreamComparer.DefaultTimeLimit);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                // Синхронный native scope на отдельном потоке; сравнение читает
                // через удерживаемые overlapped handles и контролирует отмену.
                // Не бросаем незавершившийся native I/O в фоне при таймауте.
                var result = await Task.Run(() => WindowsManualContentComparison.Compare(a!, b!, linked.Token))
                    .ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { return new(ManualContentComparisonStatus.Cancelled); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            { return new(ManualContentComparisonStatus.TimeLimit); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or
                InvalidOperationException or ArgumentException or NotSupportedException or OperationCanceledException)
            { return new(ManualContentComparisonStatus.Unavailable); }
        }
        finally { SinglePair.Release(); }
    }
}

/// <summary>Синтаксически обычный абсолютный путь с буквой диска, ещё не проверенный в ОС.</summary>
internal sealed record ManualWindowsPath(string Root, string Relative, string[] Components)
{
    internal static bool TryParse(string? value, out ManualWindowsPath? path)
    {
        path = null;
        if (value is not { Length: >= 4 and <= 4096 } || !char.IsAsciiLetter(value[0]) ||
            value[1] != ':' || value[2] != '\\') return false;
        string relative = value[3..];
        var components = relative.Split('\\');
        if (components.Length > 128 || components.Any(InvalidComponent)) return false;
        path = new(value[..3], relative, components);
        return true;
    }

    private static bool InvalidComponent(string component)
    {
        if (component.Length is 0 or > 255 || component.EndsWith('.') || component.EndsWith(' ') ||
            component.Any(c => char.IsControl(c) || c is ':' or '/' or '*' or '?' or '<' or '>' or '"' or '|'))
            return true;
        // Зарезервированные DOS-устройства не становятся обычными файлами
        // даже с расширением. Не принимаем имя с неоднозначным DOS-алиасом.
        string stem = component.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
            stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            stem[3] is >= '0' and <= '9' or '¹' or '²' or '³';
    }
}
