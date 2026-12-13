using System.IO.Compression;

namespace FamilyMoney.Updates;

/// <summary>Безопасная распаковка zip: без path traversal, symlink и zip-bomb.</summary>
public static class UpdatePackageExtractor
{
    private const int MaxEntries = 10_000;
    private const long MaxUncompressedBytes = 1L * 1024 * 1024 * 1024;
    private const int UnixFileTypeMask = 0xF000;
    private const int UnixSymlink = 0xA000;

    public static void Extract(string archivePath, string destinationDirectory)
    {
        var destinationRoot = Path.GetFullPath(destinationDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        Directory.CreateDirectory(destinationRoot);

        using var archive = ZipFile.OpenRead(archivePath);
        var entries = 0;
        long totalBytes = 0;

        foreach (var entry in archive.Entries)
        {
            entries++;
            if (entries > MaxEntries)
            {
                throw new InvalidDataException("В архиве слишком много файлов.");
            }

            var relative = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(relative))
            {
                continue;
            }

            var isDirectory = relative.EndsWith('/');
            var trimmed = isDirectory ? relative.TrimEnd('/') : relative;
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (Path.IsPathRooted(trimmed)
                || trimmed.Contains(':')
                || trimmed.Split('/').Any(part => part is "" or "." or ".."))
            {
                throw new InvalidDataException($"Небезопасный путь в архиве: {entry.FullName}");
            }

            if (isDirectory)
            {
                Directory.CreateDirectory(Path.Combine(destinationRoot, trimmed));
                continue;
            }

            var unixMode = (entry.ExternalAttributes >> 16) & UnixFileTypeMask;
            if (unixMode == UnixSymlink)
            {
                throw new InvalidDataException($"Символическая ссылка в архиве: {entry.FullName}");
            }

            totalBytes += entry.Length;
            if (totalBytes > MaxUncompressedBytes)
            {
                throw new InvalidDataException("Распакованный архив слишком большой.");
            }

            var target = Path.GetFullPath(Path.Combine(destinationRoot, relative));
            if (!target.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Путь выходит за каталог распаковки: {entry.FullName}");
            }

            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            entry.ExtractToFile(target, overwrite: false);
        }
    }
}
