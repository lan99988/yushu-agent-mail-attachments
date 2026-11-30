using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using SharpCompress.Common.Rar;
using SharpCompress.Common.SevenZip;
using SharpCompress.Compressors.Deflate;
using SharpCompress.Readers;
using SharpCompress.Readers.Rar;
using ArchiveCryptoException = SharpCompress.Common.CryptographicException;

namespace AgentMailAttachments;

internal sealed class ArchiveProblem : Exception
{
    public string Code { get; }

    internal ArchiveProblem(string code) : base(code) => Code = code;
}

internal sealed class ArchiveBudget
{
    public const int MaxDepth = 3;
    public const int MaxFiles = 200;
    public const long MaxBytes = 200L * 1024 * 1024;

    private readonly object gate = new();
    private int files;
    private long bytes;

    internal void ChargeFile()
    {
        lock (gate)
        {
            if (files == MaxFiles)
                throw new ArchiveProblem("limit");
            files++;
        }
    }

    internal int ReadSize(int bufferSize)
    {
        lock (gate)
        {
            // One extra byte distinguishes EOF from overflow at the exact boundary.
            return (int)Math.Min(bufferSize, MaxBytes - bytes + 1);
        }
    }

    internal void ChargeBytes(int count)
    {
        lock (gate)
        {
            if (count > MaxBytes - bytes)
            {
                bytes = MaxBytes;
                throw new ArchiveProblem("limit");
            }
            bytes += count;
        }
    }
}

internal static class ArchiveReader
{
    private enum Format { Zip, Rar4, Rar5, SevenZip }

    // The caller supplies a private output directory and removes it after any failure.
    // Keep this method synchronous so the caller can enforce a hard deadline at the worker boundary.
    public static void Extract(string archivePath, string outputDirectory, string? password,
        ArchiveBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(budget);
        cancellationToken.ThrowIfCancellationRequested();

        var inputPath = Path.GetFullPath(archivePath);
        var inputAttributes = File.GetAttributes(inputPath);
        if ((inputAttributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new ArchiveProblem("unsafe_archive");

        using var input = File.OpenRead(inputPath);
        var format = DetectFormat(input);
        var output = new OutputPaths(outputDirectory);
        var options = new ReaderOptions { Password = password, LeaveStreamOpen = true };
        if (format == Format.Zip)
        {
            // ZIP names without a UTF-8 flag or Unicode extra field default to IBM code page 437.
            options.ArchiveEncoding = new ArchiveEncoding
            {
                Default = CodePagesEncodingProvider.Instance.GetEncoding(437)!,
            };
        }
        var buffer = new byte[64 * 1024];

        try
        {
            if (format == Format.Zip)
            {
                ExtractZip(input, options, output, budget, buffer, cancellationToken);
            }
            else if (format == Format.SevenZip)
            {
                using var archive = SevenZipArchive.OpenArchive(input, options);
                // 0.50.12 shares the decoder between entries in a solid 7z block.
                using var reader = archive.ExtractAllEntries();
                ExtractSequential(reader, format, options, output, budget, buffer, cancellationToken);
            }
            else
            {
                using var reader = RarReader.OpenReader(input, options);
                ExtractSequential(reader, format, options, output, budget, buffer, cancellationToken);
            }
        }
        catch (Exception error) when (IsArchiveError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var problem = DecodeProblem(error, password);
            if (problem.Code == "corrupt" && password is not null && format != Format.Zip
                && RequiresHeaderPassword(input, format, cancellationToken))
            {
                problem = new ArchiveProblem("password_invalid");
            }
            throw problem;
        }
    }

    private static Format DetectFormat(Stream input)
    {
        Span<byte> signature = stackalloc byte[8];
        var length = input.ReadAtLeast(signature, signature.Length, false);
        input.Position = 0;
        var header = signature[..length];
        if (header.StartsWith(new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c }))
            return Format.SevenZip;
        if (header.StartsWith("Rar!\u001a\u0007\u0001\0"u8))
            return Format.Rar5;
        if (header.StartsWith("Rar!\u001a\u0007\0"u8))
            return Format.Rar4;
        if (header.StartsWith("PK\u0003\u0004"u8) || header.StartsWith("PK\u0005\u0006"u8)
            || header.StartsWith("PK\u0006\u0006"u8))
            return Format.Zip;
        throw new ArchiveProblem("unsupported");
    }

    private static void ExtractZip(Stream input, ReaderOptions options, OutputPaths output,
        ArchiveBudget budget, byte[] buffer, CancellationToken cancellationToken)
    {
        var expectedEntries = ReadZipEntryCount(input);
        using var archive = ZipArchive.OpenArchive(input, options);
        long entryCount = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++entryCount > expectedEntries)
                throw new ArchiveProblem("corrupt");

            var path = output.Register(entry, Format.Zip);
            RequireEntryPassword(entry, options.Password);
            if (entry.IsDirectory)
                continue;

            // Opening the stream replaces the central-directory metadata with the local header.
            var centralName = entry.Key;
            var length = entry.Size;
            var crc = entry.Crc;
            var encrypted = entry.IsEncrypted;
            using var source = entry.OpenEntryStream();
            if (entry.Key != centralName || entry.IsDirectory || entry.IsEncrypted != encrypted
                || entry.Size != length || entry.Crc != crc)
            {
                throw new ArchiveProblem("corrupt");
            }

            // AES AE-2 uses a zero CRC and is authenticated by the entry stream.
            CopyFile(source, path, length, encrypted && crc == 0 ? null : crc, budget, buffer,
                cancellationToken, ambiguousPassword: false);
        }
        if (entryCount != expectedEntries)
            throw new ArchiveProblem("corrupt");
    }

    private static long ReadZipEntryCount(Stream input)
    {
        const int footerLength = 22;
        Span<byte> localPrefix = stackalloc byte[8];
        var tail = new byte[(int)Math.Min(input.Length, footerLength + ushort.MaxValue)];
        input.Position = input.Length - tail.Length;
        input.ReadExactly(tail);
        for (var offset = tail.Length - footerLength; offset >= 0; offset--)
        {
            var footer = tail.AsSpan(offset);
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != 0x06054b50
                || BinaryPrimitives.ReadUInt16LittleEndian(footer[20..]) != footer.Length - footerLength)
                continue;

            var disk = BinaryPrimitives.ReadUInt16LittleEndian(footer[4..]);
            var centralDisk = BinaryPrimitives.ReadUInt16LittleEndian(footer[6..]);
            var countOnDisk = BinaryPrimitives.ReadUInt16LittleEndian(footer[8..]);
            var count = BinaryPrimitives.ReadUInt16LittleEndian(footer[10..]);
            var centralSize = BinaryPrimitives.ReadUInt32LittleEndian(footer[12..]);
            var centralOffset = BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]);
            var footerOffset = input.Length - tail.Length + offset;
            if (disk is not (0 or ushort.MaxValue) || centralDisk is not (0 or ushort.MaxValue)
                || (countOnDisk != count && countOnDisk != ushort.MaxValue && count != ushort.MaxValue))
                throw new ArchiveProblem("unsupported");

            long total = count;
            long start = centralOffset;
            if (disk == ushort.MaxValue || centralDisk == ushort.MaxValue || countOnDisk == ushort.MaxValue
                || count == ushort.MaxValue || centralSize == uint.MaxValue || centralOffset == uint.MaxValue)
                (total, start) = ReadZip64Directory(input, footerOffset);

            if (start < 0 || start > footerOffset || total < 0)
                throw new ArchiveProblem("corrupt");
            input.Position = 0;
            input.ReadExactly(localPrefix);
            var startsWithFile = BinaryPrimitives.ReadUInt32LittleEndian(localPrefix) == 0x04034b50;
            if (startsWithFile && (BinaryPrimitives.ReadUInt16LittleEndian(localPrefix[6..]) & 0x2040) != 0)
                throw new ArchiveProblem("unsupported");
            if ((total == 0) == startsWithFile)
                throw new ArchiveProblem("corrupt");
            if (total != 0)
            {
                input.Position = start;
                input.ReadExactly(localPrefix[..4]);
                if (BinaryPrimitives.ReadUInt32LittleEndian(localPrefix) != 0x02014b50)
                    throw new ArchiveProblem("corrupt");
            }
            input.Position = 0;
            return total;
        }
        throw new ArchiveProblem("corrupt");
    }

    private static (long Count, long Start) ReadZip64Directory(Stream input, long footerOffset)
    {
        Span<byte> locator = stackalloc byte[20];
        Span<byte> directory = stackalloc byte[56];
        if (footerOffset < locator.Length)
            throw new ArchiveProblem("corrupt");
        input.Position = footerOffset - locator.Length;
        input.ReadExactly(locator);
        if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != 0x07064b50)
            throw new ArchiveProblem("corrupt");
        if (BinaryPrimitives.ReadUInt32LittleEndian(locator[4..]) != 0
            || BinaryPrimitives.ReadUInt32LittleEndian(locator[16..]) != 1)
            throw new ArchiveProblem("unsupported");

        var directoryOffset = BinaryPrimitives.ReadInt64LittleEndian(locator[8..]);
        if (directoryOffset < 0 || directoryOffset > footerOffset - locator.Length - directory.Length)
            throw new ArchiveProblem("corrupt");
        input.Position = directoryOffset;
        input.ReadExactly(directory);
        if (BinaryPrimitives.ReadUInt32LittleEndian(directory) != 0x06064b50
            || BinaryPrimitives.ReadInt64LittleEndian(directory[4..]) < 44)
            throw new ArchiveProblem("corrupt");
        if (BinaryPrimitives.ReadUInt64LittleEndian(directory[16..]) != 0
            || BinaryPrimitives.ReadInt64LittleEndian(directory[24..]) != BinaryPrimitives.ReadInt64LittleEndian(directory[32..]))
            throw new ArchiveProblem("unsupported");
        return (BinaryPrimitives.ReadInt64LittleEndian(directory[32..]),
            BinaryPrimitives.ReadInt64LittleEndian(directory[48..]));
    }

    private static void ExtractSequential(IReader reader, Format format, ReaderOptions options,
        OutputPaths output, ArchiveBudget budget, byte[] buffer, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.MoveToNextEntry())
                return;

            var entry = reader.Entry;
            var path = output.Register(entry, format);
            RequireEntryPassword(entry, options.Password);
            if (entry.IsDirectory)
                continue;

            var ambiguousPassword = entry.IsEncrypted && format is Format.SevenZip or Format.Rar4;
            long? crc = format switch
            {
                Format.SevenZip when entry.Crc != 0 => entry.Crc,
                Format.Rar4 when entry.IsEncrypted => entry.Crc,
                _ => null,
            };
            try
            {
                using var source = reader.OpenEntryStream();
                try
                {
                    CopyFile(source, path, entry.Size, crc, budget, buffer, cancellationToken, ambiguousPassword);
                }
                catch
                {
                    // EntryStream.Dispose otherwise drains the entry outside the byte budget.
                    reader.Cancel();
                    throw;
                }
            }
            catch (Exception error) when (IsArchiveError(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw DecodeProblem(error, options.Password, ambiguousPassword);
            }
        }
    }

    private static void RequireEntryPassword(IEntry entry, string? password)
    {
        if (entry.IsEncrypted && password is null)
            throw new ArchiveProblem("password_required");
    }

    private static void CopyFile(Stream source, string path, long expectedSize, long? expectedCrc,
        ArchiveBudget budget, byte[] buffer, CancellationToken cancellationToken, bool ambiguousPassword)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedSize < 0)
            throw new ArchiveProblem("corrupt");
        if (GetAttributesIfPresent(path) is not null)
            throw new ArchiveProblem("unsafe_archive");

        budget.ChargeFile();
        using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var crc = expectedCrc.HasValue ? new CRC32() : null;
        long actualSize = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = source.Read(buffer, 0, budget.ReadSize(buffer.Length));
            if (count == 0)
                break;

            budget.ChargeBytes(count);
            cancellationToken.ThrowIfCancellationRequested();
            actualSize += count;
            if (actualSize > expectedSize)
                throw new ArchiveProblem("corrupt");
            crc?.SlurpBlock(buffer, 0, count);
            destination.Write(buffer, 0, count);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (actualSize != expectedSize || (crc is not null && (uint)crc.Crc32Result != expectedCrc))
            throw new ArchiveProblem(ambiguousPassword ? "password_invalid" : "corrupt");
    }

    private static bool IsArchiveError(Exception error) => error is
        SharpCompressException or InvalidDataException or EndOfStreamException or NotSupportedException
        or System.Security.Cryptography.CryptographicException or ArgumentException or OverflowException
        or IndexOutOfRangeException or InvalidOperationException;

    private static ArchiveProblem DecodeProblem(Exception error, string? password, bool ambiguousPassword = false)
    {
        // Never retain library exception messages or inner exceptions in the worker result.
        if (error is NotSupportedException or MultipartStreamRequiredException or MultiVolumeExtractionException)
            return new ArchiveProblem("unsupported");
        if (IsMissingPassword(error))
            return new ArchiveProblem("password_required");
        if (error is ArchiveCryptoException || error is InvalidFormatException { Message: "bad password" })
            return new ArchiveProblem(password is null ? "password_required" : "password_invalid");
        if (ambiguousPassword && error is not EndOfStreamException and not IncompleteArchiveException)
            return new ArchiveProblem("password_invalid");
        return new ArchiveProblem("corrupt");
    }

    private static bool IsMissingPassword(Exception error) => error is ArchiveCryptoException
    {
        Message: "Encrypted Rar archive has no password specified."
            or "Encrypted 7Zip archive has no password specified."
            or "No password supplied for encrypted zip."
    };

    // RAR4 and 7z can report a header decode/CRC error for a wrong password. Only
    // classify that case as a password error when a no-password probe confirms encryption.
    private static bool RequiresHeaderPassword(Stream input, Format format, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        input.Position = 0;
        var options = new ReaderOptions { LeaveStreamOpen = true };
        try
        {
            if (format == Format.SevenZip)
            {
                using var archive = SevenZipArchive.OpenArchive(input, options);
                using var entries = archive.Entries.GetEnumerator();
                entries.MoveNext();
            }
            else
            {
                using var reader = RarReader.OpenReader(input, options);
                reader.MoveToNextEntry();
            }
            return false;
        }
        catch (Exception error) when (IsArchiveError(error))
        {
            return IsMissingPassword(error);
        }
    }

    private static FileAttributes? GetAttributesIfPresent(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private sealed class OutputPaths
    {
        private const int UnixTypeMask = 0xf000;
        private const int UnixRegular = 0x8000;
        private const int UnixDirectory = 0x4000;
        private const FileAttributes NonRegularWindows = FileAttributes.ReparsePoint | FileAttributes.Device;
        private static readonly char[] ForbiddenCharacters = ['<', '>', ':', '"', '|', '?', '*', '\ufffd'];

        private readonly string root;
        private readonly Dictionary<string, (string Spelling, bool Directory, bool Explicit)> knownPaths =
            new(StringComparer.OrdinalIgnoreCase);

        internal OutputPaths(string directory)
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var ancestors = new Stack<string>();
            for (DirectoryInfo? ancestor = new(root); ancestor is not null; ancestor = ancestor.Parent)
                ancestors.Push(ancestor.FullName);
            foreach (var ancestor in ancestors)
            {
                if (GetAttributesIfPresent(ancestor) is { } attributes)
                    RequireDirectory(attributes);
            }
            Directory.CreateDirectory(root);
            using var existing = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
            if (existing.MoveNext())
                throw new ArchiveProblem("unsafe_archive");
        }

        internal string Register(IEntry entry, Format format)
        {
            ValidateType(entry, format);
            var parts = GetPathParts(entry.Key, entry.IsDirectory);
            var path = root;
            for (var i = 0; i < parts.Length; i++)
            {
                path = Path.Join(path, parts[i]);
                var isExplicit = i == parts.Length - 1;
                var isDirectory = !isExplicit || entry.IsDirectory;
                if (knownPaths.TryGetValue(path, out var previous))
                {
                    if (!previous.Directory || !isDirectory || (isExplicit && previous.Explicit)
                        || !string.Equals(path, previous.Spelling, StringComparison.Ordinal))
                        throw new ArchiveProblem("unsafe_archive");
                    if (isExplicit)
                        knownPaths[path] = (path, isDirectory, true);
                    RequireDirectory(File.GetAttributes(path));
                }
                else
                {
                    // Also catches names the filesystem aliases, such as an NTFS short name.
                    if (GetAttributesIfPresent(path) is not null)
                        throw new ArchiveProblem("unsafe_archive");
                    if (isDirectory)
                        Directory.CreateDirectory(path);
                    knownPaths.Add(path, (path, isDirectory, isExplicit));
                }
            }
            return path;
        }

        private static void RequireDirectory(FileAttributes attributes)
        {
            if ((attributes & (NonRegularWindows | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new ArchiveProblem("unsafe_archive");
        }

        private static void ValidateType(IEntry entry, Format format)
        {
            if (entry.IsSplitAfter)
                throw new ArchiveProblem("unsupported");
            if (entry.LinkTarget is not null || entry is RarEntry { IsRedir: true }
                || entry is RarEntry { RedirTargetName: not null } || entry is SevenZipArchiveEntry { IsAnti: true })
                throw new ArchiveProblem("unsafe_archive");

            var attributes = (entry as SevenZipEntry)?.ExtendedAttrib ?? entry.Attrib ?? 0;
            var isRar = format is Format.Rar4 or Format.Rar5;
            var unixType = (isRar ? attributes : attributes >>> 16) & UnixTypeMask;
            if ((unixType != 0 && unixType != (entry.IsDirectory ? UnixDirectory : UnixRegular))
                || ((!isRar || unixType == 0) && ((FileAttributes)attributes & NonRegularWindows) != 0))
                throw new ArchiveProblem("unsafe_archive");
            if (entry.IsDirectory && entry.Size != 0)
                throw new ArchiveProblem("unsafe_archive");
        }

        private static string[] GetPathParts(string? key, bool directory)
        {
            if (string.IsNullOrEmpty(key))
                throw new ArchiveProblem("unsafe_archive");

            string relative;
            try { relative = key.Replace('\\', '/').Normalize(NormalizationForm.FormC); }
            catch (ArgumentException) { throw new ArchiveProblem("unsafe_archive"); }
            if (directory && relative.EndsWith('/'))
                relative = relative[..^1];
            if (Encoding.UTF8.GetByteCount(relative) > 4095)
                throw new ArchiveProblem("unsafe_archive");

            var parts = relative.Split('/');
            foreach (var part in parts)
            {
                if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')
                    || part.IndexOfAny(ForbiddenCharacters) >= 0 || Encoding.UTF8.GetByteCount(part) > 255
                    || IsDeviceName(part))
                    throw new ArchiveProblem("unsafe_archive");
                foreach (var character in part)
                {
                    if (char.IsControl(character))
                        throw new ArchiveProblem("unsafe_archive");
                }
            }
            return parts;
        }

        private static bool IsDeviceName(string segment)
        {
            var dot = segment.IndexOf('.');
            var name = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ').ToUpperInvariant();
            return name is "CON" or "PRN" or "AUX" or "NUL" or "CLOCK$" or "CONIN$" or "CONOUT$"
                || (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal)
                    || name.StartsWith("LPT", StringComparison.Ordinal))
                    && name[3] is >= '1' and <= '9' or '¹' or '²' or '³');
        }
    }
}
