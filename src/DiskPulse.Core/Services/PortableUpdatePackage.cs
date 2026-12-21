using System.IO.Compression;
using System.Security.Cryptography;

namespace Cleaner;

internal static class PortableUpdatePackage
{
    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static string Extract(string archive)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(archive))!;
        using var zip = ZipFile.OpenRead(archive);
        string[] names = ["DiskPulse.exe", "DiskPulse.Helper.exe"];
        if (zip.Entries.Count != names.Length ||
            names.Any(name => zip.Entries.Count(entry => entry.FullName == name) != 1))
            throw new InvalidDataException("Некорректный состав portable-пакета.");

        foreach (var name in names)
        {
            var entry = zip.GetEntry(name)!;
            if (entry.Length <= 0 || entry.Length > 1024L * 1024 * 1024)
                throw new InvalidDataException("Некорректный размер файла portable-пакета.");
        }

        foreach (var name in names)
        {
            using var input = zip.GetEntry(name)!.Open();
            using var output = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            if (output.Length != zip.GetEntry(name)!.Length)
                throw new InvalidDataException("Размер распакованного файла не совпадает.");
        }

        return Path.Combine(directory, names[0]);
    }
}
