using System.Buffers.Binary;
using System.Numerics;
using Cleaner;
using DiskPulse.PulseModule.Views;
using Xunit;

namespace Cleaner.Tests;

public sealed class WindowsNvmeHealthQueryTests
{
    internal static WindowsNvmeHealth ParseFixture() => WindowsNvmeHealthQuery.Parse(Fixture())!;

    private static byte[] Fixture()
    {
        byte[] response = WindowsNvmeHealthQuery.CreateRequest();
        BinaryPrimitives.WriteUInt32LittleEndian(response, 48);
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), 48);
        Span<byte> log = response.AsSpan(48);
        log[0] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(log[1..], 310);
        log[3] = 99;
        log[4] = 10;
        log[5] = 63;
        log[32] = 1;
        log[48 + 15] = 1; // 2^120 units: must not truncate to a 64-bit counter
        log[112] = 11;
        log[128] = 23;
        log[144] = 1;
        log[160] = 0;
        log[176] = 2;
        return response;
    }

    [Fact]
    public void Query_UsesOnlyFixedPropertyAndRetainsAsyncEvents()
    {
        var query = WindowsNvmeHealthQuery.CreateRequest();
        Assert.Equal(560, query.Length);
        Assert.Equal(new uint[] {50,0,3,2,2,0,40,512,0,0,0,1},
            Enumerable.Range(0,12).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(query.AsSpan(i * 4))));
        Assert.All(query.Skip(48), b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public void Parse_FixedLogCountersTemperatureAndWear()
    {
        var health = ParseFixture();
        Assert.Equal((byte)4, health.CriticalWarning);
        Assert.Equal((short)37, health.CompositeTemperatureCelsius);
        Assert.Equal((byte)99, health.AvailableSparePercent);
        Assert.Equal(37, health.RemainingEnduranceEstimatePercent);
        Assert.Equal<BigInteger?>(new BigInteger(512000), health.HostReadBytesRoundedUp);
        Assert.Equal<BigInteger?>((BigInteger.One << 120) * 512000, health.HostWrittenBytesRoundedUp);
        Assert.Equal(new BigInteger(11), health.PowerCycles);
        Assert.Equal(new BigInteger(23), health.PowerOnHours);
        Assert.Equal(BigInteger.One, health.UnsafeShutdowns);
        Assert.Equal(BigInteger.Zero, health.MediaErrors);
        Assert.Equal(new BigInteger(2), health.ErrorLogEntries);
    }

    [Fact]
    public void Parse_RejectsMalformedBoundsAndUnwrittenDriverBuffer()
    {
        var valid = Fixture();
        for (int length = 0; length < valid.Length; length++)
            Assert.Null(WindowsNvmeHealthQuery.Parse(valid.AsSpan(0, length)));
        foreach (int offset in new[] {0, 4, 8, 12, 16, 24, 28})
        {
            var invalid = (byte[])valid.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(invalid.AsSpan(offset), uint.MaxValue);
            Assert.Null(WindowsNvmeHealthQuery.Parse(invalid));
        }
        valid.AsSpan(48).Clear();
        Assert.Null(WindowsNvmeHealthQuery.Parse(valid));
        valid.AsSpan(48).Fill(255);
        Assert.Null(WindowsNvmeHealthQuery.Parse(valid));
    }

    [Fact]
    public void UnknownFieldsAndOverEnduranceAreNotFabricated()
    {
        var response = Fixture();
        response[49] = response[50] = 0;
        response[51] = 255;
        response[52] = 101;
        response[53] = 255;
        response[80] = 0;
        var health = WindowsNvmeHealthQuery.Parse(response);
        Assert.NotNull(health);
        Assert.Null(health.CompositeTemperatureCelsius);
        Assert.Null(health.AvailableSparePercent);
        Assert.Null(health.SpareThresholdPercent);
        Assert.Null(health.HostReadBytesRoundedUp);
        Assert.Equal(0, health.RemainingEnduranceEstimatePercent);
        Assert.Equal((byte)255, health.PercentageUsed);
    }

    [Fact]
    public void View_UsesObservedDataAndUnknownFallback()
    {
        var result = new WindowsDiskTemperatureObservation(3, WindowsDiskTemperatureStatus.Observed,
            [new(0, 42)], DateTimeOffset.UtcNow) { Health = ParseFixture() };
        string actual = VolumeInventoryView.FormatWindowsDiagnostics(result);
        Assert.Contains("NVMe SMART: 0x04", actual);
        Assert.Contains("37%", actual);
        Assert.Contains("37 °C", actual);
        Assert.Contains("42 °C", actual);
        var invalid = result with { Status = WindowsDiskTemperatureStatus.Changed };
        actual = VolumeInventoryView.FormatWindowsDiagnostics(invalid);
        Assert.DoesNotContain("37%", actual);
        Assert.DoesNotContain("42 °C", actual);
        Assert.Contains("SMART: —", actual);
    }
}
