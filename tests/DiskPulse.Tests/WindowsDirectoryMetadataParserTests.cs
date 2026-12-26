using System.Buffers.Binary;
using System.Text;
using Cleaner;
using Xunit;

namespace Cleaner.Tests;

public sealed class WindowsDirectoryMetadataParserTests
{
    private static byte[] Record(string name, ulong id = 42, uint attributes = 0x80,
        long logical = 123, long allocated = 4096, bool more = false)
    {
        byte[] chars = Encoding.Unicode.GetBytes(name);
        int size = (WindowsDirectoryMetadataParser.FileNameOffset + chars.Length + 7) & ~7;
        byte[] data = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(data, more ? (uint)size : 0u);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(40), logical);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(48), allocated);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(56), attributes);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(60), (uint)chars.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(96), id);
        chars.CopyTo(data, 104);
        return data;
    }

    [Fact]
    public void Parse_ObservedNamesAndAllocationOnly()
    {
        byte[] buffer = Record("обычный.txt", more: true)
            .Concat(Record("folder", 43, 0x10, more: true))
            .Concat(Record("empty.dat", 44, logical: 0, allocated: 0)).ToArray();
        Assert.True(WindowsDirectoryMetadataParser.TryParse(buffer, out var batch));
        Assert.NotNull(batch);
        Assert.Equal(3, batch.Entries.Count);
        Assert.Equal("обычный.txt", batch.Entries[0].Name);
        Assert.Equal(123L, batch.Entries[0].LogicalBytes);
        Assert.Equal(4096L, batch.Entries[0].ReportedAllocationBytes);
        Assert.Equal("Local directory metadata observation", batch.Entries[0].ToString());
        Assert.True(batch.Entries[1].IsDirectory);
        Assert.Null(batch.Entries[1].LogicalBytes);
        Assert.Null(batch.Entries[1].ReportedAllocationBytes);
        Assert.Equal(0L, batch.Entries[2].ReportedAllocationBytes);
    }

    [Fact]
    public void Parse_SkipsReparseRecallOfflineAndZeroIdAndDots()
    {
        byte[] buffer = Record(".", more: true)
            .Concat(Record("..", more: true))
            .Concat(Record("remote", attributes: 0x1000, more: true))
            .Concat(Record("link", attributes: 0x410, more: true))
            .Concat(Record("recall", attributes: 0x400000, more: true))
            .Concat(Record("unknown", id: 0, more: true))
            .Concat(Record("safe")).ToArray();
        Assert.True(WindowsDirectoryMetadataParser.TryParse(buffer, out var batch));
        Assert.NotNull(batch);
        Assert.Equal(2, batch.SkippedDotEntries);
        Assert.Equal(4, batch.SkippedUnsafe);
        Assert.Equal("safe", Assert.Single(batch.Entries).Name);
    }

    [Theory]
    [InlineData(0x200u)]
    [InlineData(0x800u)]
    [InlineData(0x4000u)]
    public void Parse_SpecialStorageAllocationRemainsUnknown(uint attributes)
    {
        Assert.True(WindowsDirectoryMetadataParser.TryParse(Record("special", attributes: attributes), out var batch));
        Assert.NotNull(batch);
        Assert.Null(Assert.Single(batch.Entries).ReportedAllocationBytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../abc")]
    [InlineData("C:\\abc")]
    [InlineData("\\\\server\\share")]
    [InlineData("normal:stream")]
    [InlineData("normal?name")]
    [InlineData("name.")]
    [InlineData("name ")]
    [InlineData("CON.txt")]
    [InlineData("LPT¹.txt")]
    public void UnsafeComponentRejected(string name) =>
        Assert.False(WindowsDirectoryMetadataParser.IsSingleSafeComponent(name));

    [Fact]
    public void Parse_InvalidOffsetOrLengthDiscardsEntireBatch()
    {
        foreach (uint next in new[] { 1u, 104u, uint.MaxValue })
        {
            var broken = Record("safe", more: true).Concat(Record("next")).ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(broken, next);
            Assert.False(WindowsDirectoryMetadataParser.TryParse(broken, out var result));
            Assert.Null(result);
        }
        foreach (uint length in new[] { 0u, 3u, 512u, uint.MaxValue })
        {
            var broken = Record("safe");
            BinaryPrimitives.WriteUInt32LittleEndian(broken.AsSpan(60), length);
            Assert.False(WindowsDirectoryMetadataParser.TryParse(broken, out var result));
            Assert.Null(result);
        }
        Assert.False(WindowsDirectoryMetadataParser.TryParse(new byte[64 * 1024 + 1], out _));
    }

    [Fact]
    public void Parse_HardLinkNamesRemainSeparateAndSameOpaqueId()
    {
        var buffer = Record("first", id: 91, more: true).Concat(Record("second", id: 91)).ToArray();
        Assert.True(WindowsDirectoryMetadataParser.TryParse(buffer, out var batch));
        Assert.NotNull(batch);
        Assert.Equal(2, batch.Entries.Count);
        Assert.Equal(batch.Entries[0].FileId, batch.Entries[1].FileId);
        Assert.NotEqual(batch.Entries[0].Name, batch.Entries[1].Name);
    }
}
