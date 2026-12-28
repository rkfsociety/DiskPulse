using System.Buffers.Binary;
using System.Numerics;

namespace Cleaner;

/// <summary>Отчёт NVMe SMART/Health, а не универсальная оценка состояния диска.
/// Счётчики относятся к области журнала, которую вернул контроллер, а не разделу.
/// </summary>
public sealed record WindowsNvmeHealth(
    byte CriticalWarning, short? CompositeTemperatureCelsius,
    byte? AvailableSparePercent, byte? SpareThresholdPercent, byte PercentageUsed,
    BigInteger? HostReadBytesRoundedUp, BigInteger? HostWrittenBytesRoundedUp,
    BigInteger PowerCycles, BigInteger PowerOnHours, BigInteger UnsafeShutdowns,
    BigInteger MediaErrors, BigInteger ErrorLogEntries)
{
    // Оценка производителя, не срок службы и не прогноз отказа.
    public int RemainingEnduranceEstimatePercent => Math.Max(0, 100 - PercentageUsed);
}

internal static class WindowsNvmeHealthQuery
{
    internal const int DescriptorSize = 48;
    internal const int ProtocolSize = 40;
    internal const int LogSize = 512;
    internal const int BufferSize = DescriptorSize + LogSize;

    internal static byte[] CreateRequest()
    {
        var request = new byte[BufferSize];
        BinaryPrimitives.WriteUInt32LittleEndian(request, 50); // StorageDeviceProtocolSpecificProperty
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), 3); // ProtocolTypeNvme
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(12), 2); // NVMeDataTypeLogPage
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(16), 2); // SMART/Health log page 02h
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(24), ProtocolSize);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(28), LogSize);
        // RetainAsynEvent: не подтверждать и не очищать уведомления контроллера.
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(44), 1);
        return request;
    }

    internal static WindowsNvmeHealth? Parse(ReadOnlySpan<byte> data)
    {
        // Запрос фиксированной длины: никакой обработки сторонних или усечённых форматов.
        if (data.Length != BufferSize ||
            BinaryPrimitives.ReadUInt32LittleEndian(data) != DescriptorSize ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != DescriptorSize ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) != 3 ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[12..]) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[16..]) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[24..]) != ProtocolSize ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[28..]) != LogSize)
            return null;
        var log = data[DescriptorSize..];
        // Не принимаем незаполненный драйвером буфер за отчёт без ошибок.
        if (log.IndexOfAnyExcept((byte)0) < 0 || log.IndexOfAnyExcept((byte)255) < 0)
            return null;
        int kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        short? temperature = kelvin is > 0 and <= 573 ? (short)(kelvin - 273) : null;
        var readUnits = Counter(log, 32);
        var writeUnits = Counter(log, 48);
        // Нулевой Data Unit означает отсутствие отчёта, а не нулевой объём.
        return new(log[0], temperature, Percent(log[3]), Percent(log[4]), log[5],
            readUnits.IsZero ? null : readUnits * 512000,
            writeUnits.IsZero ? null : writeUnits * 512000,
            Counter(log, 112), Counter(log, 128), Counter(log, 144), Counter(log, 160), Counter(log, 176));
    }

    private static byte? Percent(byte value) => value <= 100 ? value : null;

    // 128-битные little endian счётчики не переполняются при пересчёте в байты.
    private static BigInteger Counter(ReadOnlySpan<byte> log, int offset) =>
        new(log.Slice(offset, 16), isUnsigned: true, isBigEndian: false);
}
