using System.Buffers.Binary;
using System.Text;

namespace Cleaner;

/// <summary>
/// One record from an OS-supplied FILE_ID_BOTH_DIR_INFO buffer. This is an
/// observation, never authority to access an arbitrary path or arbitrary ID.
/// No native handle opening is performed by this parser.
/// </summary>
internal sealed class WindowsDirectoryMetadataObservation
{
    internal WindowsDirectoryMetadataObservation(string name, ulong fileId, uint attributes,
        long? logicalBytes, long? reportedAllocationBytes, long? creationTime, long? lastWriteTime, long? changeTime)
    {
        Name = name;
        FileId = fileId;
        Attributes = attributes;
        LogicalBytes = logicalBytes;
        ReportedAllocationBytes = reportedAllocationBytes;
        CreationTime = creationTime;
        LastWriteTime = lastWriteTime;
        ChangeTime = changeTime;
    }

    internal string Name { get; }
    internal ulong FileId { get; } // opaque local 64-bit NTFS ID; never serialize
    internal uint Attributes { get; }
    internal bool IsDirectory => (Attributes & 0x10) != 0;
    internal long? LogicalBytes { get; }
    internal long? ReportedAllocationBytes { get; }
    internal long? CreationTime { get; }
    internal long? LastWriteTime { get; }
    internal long? ChangeTime { get; }
    public override string ToString() => "Local directory metadata observation";
}

internal sealed record WindowsDirectoryMetadataBatch(
    IReadOnlyList<WindowsDirectoryMetadataObservation> Entries,
    int SkippedUnsafe, int SkippedDotEntries);

/// <summary>
/// Strict bounded parser for FILE_ID_BOTH_DIR_INFO, intended only for results of
/// GetFileInformationByHandleEx on a verified, retained local directory handle.
/// The caller must pass a freshly zeroed, aligned 64 KiB buffer only after the
/// native call reports success. A zero next-offset terminates that batch, not
/// the entire directory. This is not a filesystem traversal or allocator.
/// </summary>
internal static class WindowsDirectoryMetadataParser
{
    internal const int MaximumBufferBytes = 64 * 1024;
    internal const int FileNameOffset = 104;
    private const int FileIdOffset = 96;
    private const int MaximumNameBytes = 510; // 255 UTF-16 code units, conservative
    internal const uint ExcludedAttributes =
        0x00000040 | // device
        0x00000400 | // reparse
        0x00001000 | // offline
        0x00010000 | // virtual
        0x00040000 | // recall / EA
        0x00100000 | // unpinned
        0x00400000;  // recall on data access
    private static readonly UnicodeEncoding StrictUtf16 = new(false, false, true);

    internal static bool TryParse(ReadOnlySpan<byte> buffer, out WindowsDirectoryMetadataBatch? batch)
    {
        batch = null;
        if (buffer.Length < FileNameOffset || buffer.Length > MaximumBufferBytes)
            return false;
        // A maximum of roughly 618 fixed headers can fit in a 64 KiB batch.
        var entries = new List<WindowsDirectoryMetadataObservation>();
        int skipped = 0, dots = 0, offset = 0;
        while (true)
        {
            if (buffer.Length - offset < FileNameOffset)
                return false;
            var record = buffer[offset..];
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(record);
            uint nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(record[60..]);
            if (nameBytes == 0 || nameBytes > MaximumNameBytes || (nameBytes & 1) != 0)
                return false;
            int recordBytes = FileNameOffset + (int)nameBytes;
            if (record.Length < recordBytes)
                return false;
            if (next != 0 &&
                ((next & 7) != 0 || next < recordBytes ||
                next > record.Length - FileNameOffset))
                return false;

            string? name;
            try { name = StrictUtf16.GetString(record.Slice(FileNameOffset, (int)nameBytes)); }
            catch (DecoderFallbackException) { name = null; }
            uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(record[56..]);
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(record[FileIdOffset..]);
            long logical = BinaryPrimitives.ReadInt64LittleEndian(record[40..]);
            long allocation = BinaryPrimitives.ReadInt64LittleEndian(record[48..]);
            if (name is "." or "..")
                dots++;
            else if (name is null || !IsSingleSafeComponent(name) ||
                     attributes == 0 || attributes == uint.MaxValue ||
                     (attributes & ExcludedAttributes) != 0 || id == 0 ||
                     logical < 0 || allocation < 0)
                skipped++;
            else
                {
                bool directory = (attributes & 0x10) != 0;
                const uint specialStorage = 0x200 | 0x800 | 0x4000;
                long? reported = !directory && (attributes & specialStorage) == 0 && allocation >= logical
                    ? allocation : null;
                entries.Add(new(name, id, attributes, directory ? null : logical, reported,
                    TimeOrUnknown(BinaryPrimitives.ReadInt64LittleEndian(record[8..])),
                    TimeOrUnknown(BinaryPrimitives.ReadInt64LittleEndian(record[24..])),
                    TimeOrUnknown(BinaryPrimitives.ReadInt64LittleEndian(record[32..]))));
            }

            if (next == 0)
            {
                batch = new(entries.AsReadOnly(), skipped, dots);
                return true;
            }
            offset += (int)next; // positive/aligned/in bounds checked above
        }
    }

    internal static long? TimeOrUnknown(long time) => time is > 0 and <= 2_650_467_743_999_999_999L ? time : null;

    // Reject namespace escapes, streams, DOS normalization ambiguities and
    // controls. Do not normalize/trim or substitute an untrusted name.
    internal static bool IsSingleSafeComponent(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255 || name is "." or ".." ||
            name.EndsWith('.') || name.EndsWith(' '))
            return false;
        try { _ = StrictUtf16.GetByteCount(name); }
        catch (EncoderFallbackException) { return false; }
        foreach (char c in name)
            if (char.IsControl(c) || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                return false;
        // Device names are refused even though the future opener uses IDs,
        // never the string; this protects later consumers that display paths.
        string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$")
            return false;
        if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
            stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            stem[3] is >= '1' and <= '9' or '¹' or '²' or '³')
            return false;
        return true;
    }
}
