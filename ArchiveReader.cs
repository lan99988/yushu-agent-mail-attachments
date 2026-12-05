using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using SharpCompress.Common.Rar;
using SharpCompress.Common.Rar.Headers;
using SharpCompress.Common.SevenZip;
using SharpCompress.Compressors.Deflate;
using SharpCompress.IO;
using SharpCompress.Providers;
using SharpCompress.Providers.System;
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
    public const int MaxPaths = 4096;
    public const long MaxBytes = 200L * 1024 * 1024;

    private readonly object gate = new();
    private int files;
    private int paths;
    private long remainingBytes = MaxBytes;

    internal void ChargeFile() => Charge(ref files, MaxFiles);
    internal void ChargePath() => Charge(ref paths, MaxPaths);

    private void Charge(ref int count, int limit)
    {
        lock (gate)
        {
            if (count == limit)
                throw new ArchiveProblem("limit");
            count++;
        }
    }

    internal int ReadSize(int bufferSize)
    {
        // One extra byte distinguishes EOF from overflow at the exact boundary.
        lock (gate)
            return (int)Math.Min(bufferSize, remainingBytes + 1);
    }

    internal void ChargeBytes(int count)
    {
        lock (gate)
        {
            remainingBytes -= count;
            if (remainingBytes >= 0)
                return;
            remainingBytes = 0;
            throw new ArchiveProblem("limit");
        }
    }
}

internal static class ArchiveReader
{
    private enum Format { Zip, Rar4, Rar5, SevenZip }

    private static readonly ReaderOptions ZipOptions = new()
    {
        LeaveStreamOpen = true,
        ArchiveEncoding = new ArchiveEncoding { Default = CodePagesEncodingProvider.Instance.GetEncoding(437)! },
        Providers = CompressionProviderRegistry.Default.With(new SystemDeflateCompressionProvider()),
    };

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
        var output = new OutputPaths(outputDirectory, budget);
        var buffer = new byte[64 * 1024];
        var readEntry = false;
        try
        {
            if (format == Format.Zip)
            {
                ExtractZip(input, ZipOptions with { Password = password }, output, budget, buffer, cancellationToken);
                return;
            }

            var options = new ReaderOptions { Password = password, LeaveStreamOpen = true };
            using var archive = format == Format.SevenZip ? SevenZipArchive.OpenArchive(input, options) : null;
            // 0.50.12 shares the decoder between entries in a solid 7z block.
            using var reader = archive?.ExtractAllEntries() ?? RarReader.OpenReader(input, options);
            ExtractSequential(reader, format, options.Password, output, budget, buffer, cancellationToken, ref readEntry);

            if (!readEntry && archive is null)
            {
                // The RAR reader treats EOF during header discovery as an empty archive.
                input.Position = 0;
                var headers = new RarHeaderFactory(StreamingMode.Seekable, options).ReadHeaders(input);
                if (!headers.Any(header => header.HeaderType == HeaderType.Archive))
                    throw new ArchiveProblem("corrupt");
            }
        }
        catch (Exception error) when (IsArchiveError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var problem = DecodeProblem(error, password);
            if (!readEntry && format != Format.Zip && password is not null && problem.Code == "corrupt"
                && RequiresHeaderPassword(input, format, cancellationToken))
                throw new ArchiveProblem("password_invalid");
            throw problem;
        }
    }

    private static Format DetectFormat(Stream input)
    {
        Span<byte> signature = stackalloc byte[8];
        var length = input.ReadAtLeast(signature, signature.Length, false);
        input.Position = 0;
        var header = signature[..length];
        if (header.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c]))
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
        var remainingEntries = ReadZipEntryCount(input);
        using var archive = ZipArchive.OpenArchive(input, options);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (--remainingEntries < 0)
                throw new ArchiveProblem("corrupt");

            var path = output.Register(entry, Format.Zip);
            RequireEntryPassword(entry, options.Password);
            if (entry.IsDirectory)
                continue;

            // Opening the stream replaces the central-directory metadata with the local header.
            var central = (entry.Key, entry.Size, entry.Crc, entry.IsEncrypted);
            using var source = entry.OpenEntryStream();
            // Seekable ZIP uses a non-disposing wrapper for descriptor entries. Release the
            // decoder too, so it can finalize authentication and free its buffers.
            using var decoder = source is SharpCompressStream { LeaveStreamOpen: true } wrapper
                ? wrapper.BaseStream() : null;
            if (entry.IsDirectory || central != (entry.Key, entry.Size, entry.Crc, entry.IsEncrypted))
                throw new ArchiveProblem("corrupt");

            // AES AE-2 uses a zero CRC and is authenticated by the entry stream.
            var crc = central.IsEncrypted && central.Crc == 0 ? (long?)null : central.Crc;
            CopyFile(source, path, central.Size, crc, budget, buffer, cancellationToken);
        }
        if (remainingEntries != 0)
            throw new ArchiveProblem("corrupt");
    }

    private static long ReadZipEntryCount(Stream input)
    {
        const int footerLength = 22;
        const int entryHeaderLength = 46;
        Span<byte> prefix = stackalloc byte[8];
        var tail = new byte[(int)Math.Min(input.Length, footerLength + ushort.MaxValue)];
        var tailStart = input.Seek(-tail.Length, SeekOrigin.End);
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
            if (disk is not (0 or ushort.MaxValue) || centralDisk is not (0 or ushort.MaxValue)
                || (countOnDisk != count && countOnDisk != ushort.MaxValue && count != ushort.MaxValue))
                throw new ArchiveProblem("unsupported");

            var end = tailStart + offset;
            (long total, long start, long size) = (count, centralOffset, centralSize);
            if (disk == ushort.MaxValue || centralDisk == ushort.MaxValue || countOnDisk == ushort.MaxValue
                || count == ushort.MaxValue || centralSize == uint.MaxValue || centralOffset == uint.MaxValue)
                (total, start, size, end) = ReadZip64Directory(input, end);

            if (start < 0 || start > end || size < 0 || size > end - start || total < 0
                || total > size / entryHeaderLength)
                throw new ArchiveProblem("corrupt");

            input.Position = 0;
            input.ReadExactly(prefix);
            var startsWithFile = prefix.StartsWith("PK\u0003\u0004"u8);
            if (startsWithFile && (BinaryPrimitives.ReadUInt16LittleEndian(prefix[6..]) & 0x2040) != 0)
                throw new ArchiveProblem("unsupported");
            if (startsWithFile != (total != 0))
                throw new ArchiveProblem("corrupt");
            if (startsWithFile)
            {
                input.Position = start;
                input.ReadExactly(prefix[..4]);
                if (!prefix.StartsWith("PK\u0001\u0002"u8))
                    throw new ArchiveProblem("corrupt");
            }
            input.Position = 0;
            return total;
        }
        throw new ArchiveProblem("corrupt");
    }

    private static (long Count, long Start, long Size, long End) ReadZip64Directory(Stream input, long footerOffset)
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
        var recordSize = BinaryPrimitives.ReadInt64LittleEndian(directory[4..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(directory) != 0x06064b50
            || recordSize < 44 || recordSize > footerOffset - locator.Length - directoryOffset - 12)
            throw new ArchiveProblem("corrupt");
        if (BinaryPrimitives.ReadUInt64LittleEndian(directory[16..]) != 0
            || BinaryPrimitives.ReadInt64LittleEndian(directory[24..]) != BinaryPrimitives.ReadInt64LittleEndian(directory[32..]))
            throw new ArchiveProblem("unsupported");
        return (BinaryPrimitives.ReadInt64LittleEndian(directory[32..]),
            BinaryPrimitives.ReadInt64LittleEndian(directory[48..]),
            BinaryPrimitives.ReadInt64LittleEndian(directory[40..]), directoryOffset);
    }

    private static void ExtractSequential(IReader reader, Format format, string? password,
        OutputPaths output, ArchiveBudget budget, byte[] buffer, CancellationToken cancellationToken, ref bool readEntry)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.MoveToNextEntry())
                return;

            readEntry = true;
            var entry = reader.Entry;
            var path = output.Register(entry, format);
            RequireEntryPassword(entry, password);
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
                throw DecodeProblem(error, password, ambiguousPassword);
            }
        }
    }

    private static void RequireEntryPassword(IEntry entry, string? password)
    {
        if (entry.IsEncrypted && password is null)
            throw new ArchiveProblem("password_required");
    }

    private static void CopyFile(Stream source, string path, long expectedSize, long? expectedCrc,
        ArchiveBudget budget, byte[] buffer, CancellationToken cancellationToken, bool ambiguousPassword = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedSize < 0)
            throw new ArchiveProblem("corrupt");

        budget.ChargeFile();
        // Register checks for aliases. CreateNew also refuses an existing leaf atomically.
        using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var crc = expectedCrc.HasValue ? new CRC32() : null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = source.Read(buffer, 0, budget.ReadSize(buffer.Length));
            if (count == 0)
                break;

            budget.ChargeBytes(count);
            cancellationToken.ThrowIfCancellationRequested();
            expectedSize -= count;
            if (expectedSize < 0)
                throw new ArchiveProblem("corrupt");
            crc?.SlurpBlock(buffer, 0, count);
            destination.Write(buffer, 0, count);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedSize != 0 || (crc is not null && (uint)crc.Crc32Result != expectedCrc))
            throw new ArchiveProblem(ambiguousPassword ? "password_invalid" : "corrupt");
    }

    private static bool IsArchiveError(Exception error) => error is
        SharpCompressException or InvalidDataException or EndOfStreamException or NotSupportedException
        or System.Security.Cryptography.CryptographicException or ArgumentException or OverflowException
        or IndexOutOfRangeException or InvalidOperationException;

    // Never retain library exception messages or inner exceptions in the worker result.
    private static ArchiveProblem DecodeProblem(Exception error, string? password, bool ambiguousPassword = false) =>
        new(error switch
        {
            NotSupportedException or MultipartStreamRequiredException or MultiVolumeExtractionException => "unsupported",
            _ when IsMissingPassword(error) => "password_required",
            ArchiveCryptoException or InvalidFormatException { Message: "bad password" }
                => password is null ? "password_required" : "password_invalid",
            not (EndOfStreamException or IncompleteArchiveException) when ambiguousPassword => "password_invalid",
            _ => "corrupt",
        });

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
        var options = ReaderOptions.ForExternalStream;
        try
        {
            if (format == Format.SevenZip)
            {
                using var archive = SevenZipArchive.OpenArchive(input, options);
                _ = archive.Entries.FirstOrDefault();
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
        // FileSystemInfo returns -1 for a missing path without throwing on the hot path.
        var attributes = new FileInfo(path).Attributes;
        return attributes == (FileAttributes)(-1) ? null : attributes;
    }

    private sealed class OutputPaths
    {
        private const int UnixTypeMask = 0xf000;
        private const int UnixRegular = 0x8000;
        private const int UnixDirectory = 0x4000;
        private const FileAttributes NonRegularWindows = FileAttributes.ReparsePoint | FileAttributes.Device;
        private static readonly SearchValues<char> ForbiddenCharacters = SearchValues.Create(
            new string(Enumerable.Range(0, 0xa0).Select(value => (char)value).Where(char.IsControl).ToArray())
            + "<>:\"|?*\ufffd");

        private readonly string root;
        private readonly ArchiveBudget budget;
        private readonly Dictionary<string, (string Spelling, bool Directory, bool Explicit)> knownPaths =
            new(StringComparer.OrdinalIgnoreCase);

        internal OutputPaths(string directory, ArchiveBudget budget)
        {
            this.budget = budget;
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
            if (Directory.EnumerateFileSystemEntries(root).Any())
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
                    continue;
                }

                // Also catches names the filesystem aliases, such as an NTFS short name.
                if (GetAttributesIfPresent(path) is not null)
                    throw new ArchiveProblem("unsafe_archive");
                budget.ChargePath();
                if (isDirectory)
                    Directory.CreateDirectory(path);
                knownPaths.Add(path, (path, isDirectory, isExplicit));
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
            if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')
                || part.IndexOfAny(ForbiddenCharacters) >= 0 || Encoding.UTF8.GetByteCount(part) > 255 || IsDeviceName(part)))
                throw new ArchiveProblem("unsafe_archive");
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
