#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Xml;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace AgentMailAttachments;

internal sealed record TextPart(string Location, string Text);

internal sealed class DocumentProblem(string code, Exception? innerException = null)
    : Exception(code, innerException)
{
    public string Code { get; } = code;
}

internal static class DocumentReader
{
    private const int MaxBinaryBytes = 32 * 1024 * 1024;
    private const int MaxTextBytes = 8 * 1024 * 1024;
    private const int MaxOfficeEntries = 1024;
    private const int MaxOfficeEntryBytes = 16 * 1024 * 1024;
    private const int MaxOfficeExpandedBytes = 64 * 1024 * 1024;
    private const int MaxSharedStrings = 100_000;
    private const int MaxPartChars = 8 * 1024;
    private const int MaxTotalChars = 256 * 1024;
    private const int MaxParts = 2048;

    private const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string StrictWordNamespace = "http://purl.oclc.org/ooxml/wordprocessingml/main";
    private const string SheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string StrictSheetNamespace = "http://purl.oclc.org/ooxml/spreadsheetml/main";
    private const string RelationshipNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string StrictRelationshipNamespace = "http://purl.oclc.org/ooxml/officeDocument/relationships";

    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Utf16Le = new UnicodeEncoding(false, false, true);
    private static readonly Encoding Utf16Be = new UnicodeEncoding(true, false, true);
    private static readonly Encoding Utf32Le = new UTF32Encoding(false, false, true);
    private static readonly Encoding Utf32Be = new UTF32Encoding(true, false, true);
    private static readonly uint[] ZipCrcTable = BuildZipCrcTable();

    public static bool Supports(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".pdf" or ".docx" or ".xlsx" or ".csv" or ".txt" or ".md";

    public static IEnumerable<TextPart> Read(string path, CancellationToken cancelled)
    {
        cancelled.ThrowIfCancellationRequested();
        if (!Supports(path))
            throw new DocumentProblem("unsupported_format");

        using var source = File.OpenRead(path);
        foreach (TextPart part in Read(source, Path.GetExtension(path).ToLowerInvariant(), cancelled))
            yield return part;
    }

    private static IEnumerable<TextPart> Read(Stream source, string extension, CancellationToken cancelled)
    {
        cancelled.ThrowIfCancellationRequested();

        if (extension == ".pdf")
        {
            CheckInputLength(source, MaxBinaryBytes);
            foreach (TextPart part in LimitOutput(ReadPdf(source, cancelled), cancelled))
                yield return part;
            yield break;
        }

        bool isOffice = extension is ".docx" or ".xlsx";
        byte[] bytes = TakeSnapshot(source, isOffice ? MaxBinaryBytes : MaxTextBytes, cancelled);
        if (isOffice)
        {
            // Validate and parse the same bytes even if the source path can change.
            using var snapshot = new MemoryStream(bytes, writable: false);
            ValidateOfficeZip(snapshot, cancelled);
            IEnumerable<TextPart> office = extension == ".docx"
                ? ReadWord(snapshot, cancelled)
                : ReadWorkbook(snapshot, cancelled);
            foreach (TextPart part in LimitOutput(office, cancelled))
                yield return part;
            yield break;
        }

        string text = DecodeText(bytes);
        IEnumerable<TextPart> parts = extension == ".csv"
            ? ReadCsv(text, cancelled)
            : text.Length == 0 ? [] : [new TextPart("text", text)];
        foreach (TextPart part in LimitOutput(parts, cancelled))
            yield return part;
    }

    private static int CheckInputLength(Stream source, int limit)
    {
        long size = source.Length - source.Position;
        if (size < 0 || size > limit)
            throw new DocumentProblem("input_too_large");
        return (int)size;
    }

    private static byte[] TakeSnapshot(Stream source, int limit, CancellationToken cancelled)
    {
        var bytes = new byte[CheckInputLength(source, limit)];
        for (int offset = 0; offset < bytes.Length;)
        {
            cancelled.ThrowIfCancellationRequested();
            int count = Math.Min(64 * 1024, bytes.Length - offset);
            source.ReadExactly(bytes.AsSpan(offset, count));
            offset += count;
        }
        return bytes;
    }

    private static IEnumerable<TextPart> LimitOutput(IEnumerable<TextPart> parts, CancellationToken cancelled)
    {
        int remaining = MaxTotalChars;
        int partCount = 0;
        foreach (TextPart part in parts)
        {
            int offset = 0;
            int piece = 0;
            do
            {
                cancelled.ThrowIfCancellationRequested();
                int count = Math.Min(Math.Min(MaxPartChars, remaining), part.Text.Length - offset);
                count = FitUtf16(part.Text, offset, count);
                if (count == 0 && offset < part.Text.Length)
                    yield break;

                string location = part.Text.Length > count
                    ? $"{part.Location}/part:{++piece}"
                    : part.Location;
                yield return new TextPart(location, part.Text.Substring(offset, count));

                offset += count;
                remaining -= count;
                if (++partCount == MaxParts || remaining == 0)
                    yield break;
            } while (offset < part.Text.Length);
        }

        cancelled.ThrowIfCancellationRequested();
    }

    private static int FitUtf16(string text, int offset, int count)
    {
        int end = offset + count;
        return count > 0 && end < text.Length && char.IsHighSurrogate(text[end - 1]) &&
            char.IsLowSurrogate(text[end]) ? count - 1 : count;
    }

    private static void AppendBounded(StringBuilder buffer, string text)
    {
        // Keep one extra UTF-16 code unit so the output limiter can see a split pair.
        int count = Math.Min(MaxTotalChars + 1 - buffer.Length, text.Length);
        buffer.Append(text, 0, count);
    }

    private static void AppendBounded(StringBuilder buffer, char value)
    {
        if (buffer.Length <= MaxTotalChars)
            buffer.Append(value);
    }

    private static IEnumerable<TextPart> ReadPdf(Stream source, CancellationToken cancelled)
    {
        using var pdf = PdfDocument.Open(source);
        bool foundText = false;
        bool foundImage = false;
        for (int number = 1; number <= pdf.NumberOfPages; number++)
        {
            cancelled.ThrowIfCancellationRequested();
            var page = pdf.GetPage(number);
            string text = ContentOrderTextExtractor.GetText(page);
            if (string.IsNullOrWhiteSpace(text))
            {
                foundImage |= page.NumberOfImages > 0;
                continue;
            }

            foundText = true;
            yield return new TextPart($"page:{number}", text);
        }

        cancelled.ThrowIfCancellationRequested();
        if (!foundText)
            throw new DocumentProblem(foundImage ? "pdf_requires_ocr" : "pdf_no_text");
    }

    private static void ValidateOfficeZip(Stream snapshot, CancellationToken cancelled)
    {
        try
        {
            using var zip = new ZipArchive(snapshot, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > MaxOfficeEntries)
                throw new DocumentProblem("office_zip_limit");

            long declaredTotal = 0;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                cancelled.ThrowIfCancellationRequested();
                if (!names.Add(entry.FullName) || entry.Length < 0)
                    throw new DocumentProblem("invalid_office_zip");
                if (entry.Length > MaxOfficeEntryBytes || entry.Length > MaxOfficeExpandedBytes - declaredTotal)
                    throw new DocumentProblem("office_zip_limit");
                declaredTotal += entry.Length;
            }

            var buffer = new byte[64 * 1024];
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                using Stream expanded = entry.Open();
                long actual = 0;
                uint crc = uint.MaxValue;
                while (true)
                {
                    cancelled.ThrowIfCancellationRequested();
                    int requested = (int)Math.Min(buffer.Length, entry.Length - actual + 1);
                    int count = expanded.Read(buffer, 0, requested);
                    if (count == 0)
                        break;
                    actual += count;
                    if (actual > entry.Length)
                        throw new DocumentProblem("invalid_office_zip");
                    for (int index = 0; index < count; index++)
                        crc = ZipCrcTable[(byte)(crc ^ buffer[index])] ^ (crc >> 8);
                }
                // ZipArchive can cap the stream at the declared length, so also check its CRC.
                if (actual != entry.Length || ~crc != entry.Crc32)
                    throw new DocumentProblem("invalid_office_zip");
            }
        }
        catch (InvalidDataException error)
        {
            throw new DocumentProblem("invalid_office_zip", error);
        }

        snapshot.Position = 0;
    }

    private static uint[] BuildZipCrcTable()
    {
        const uint polynomial = 0xEDB88320;
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            uint crc = index;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : polynomial);
            table[index] = crc;
        }
        return table;
    }

    private static XmlReader OpenPartXml(OpenXmlPart part) =>
        XmlReader.Create(part.GetStream(FileMode.Open, FileAccess.Read), new XmlReaderSettings
        {
            CloseInput = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxOfficeEntryBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        });

    private static string ReadLeaf(XmlReader xml)
    {
        // Disposing the subtree leaves its parent on this element's end tag.
        using XmlReader leaf = xml.ReadSubtree();
        leaf.Read();
        return leaf.ReadElementContentAsString();
    }

    private sealed class WordTable(int number)
    {
        public int Number { get; } = number;
        public int Row { get; set; }
        public int Cell { get; set; }
    }

    private static IEnumerable<TextPart> ReadWord(Stream snapshot, CancellationToken cancelled)
    {
        using var document = WordprocessingDocument.Open(snapshot, isEditable: false);
        var mainPart = document.MainDocumentPart ?? throw new DocumentProblem("invalid_office_document");
        using XmlReader documentXml = OpenPartXml(mainPart);
        while (documentXml.Read())
        {
            cancelled.ThrowIfCancellationRequested();
            if (documentXml is { NodeType: XmlNodeType.Element, Depth: 1, LocalName: "body",
                NamespaceURI: WordNamespace or StrictWordNamespace })
                break;
        }

        if (documentXml.EOF)
            throw new DocumentProblem("invalid_office_document");

        using XmlReader xml = documentXml.ReadSubtree();
        var tables = new Stack<WordTable>();
        var paragraphs = new Stack<string>();
        var text = new StringBuilder();
        int tableNumber = 0;
        int paragraphNumber = 0;
        while (xml.Read())
        {
            cancelled.ThrowIfCancellationRequested();
            if (xml.NamespaceURI is not (WordNamespace or StrictWordNamespace))
                continue;

            if (xml.NodeType == XmlNodeType.EndElement)
            {
                if (xml.LocalName == "p")
                {
                    string location = paragraphs.Pop();
                    if (text.Length > 0)
                    {
                        yield return new TextPart(location, text.ToString());
                        text.Clear();
                    }
                }
                else if (xml.LocalName == "tbl")
                {
                    tables.Pop();
                }
                continue;
            }

            if (xml.NodeType != XmlNodeType.Element)
                continue;
            switch (xml.LocalName)
            {
                case "tbl":
                    tableNumber++;
                    if (!xml.IsEmptyElement)
                        tables.Push(new WordTable(tableNumber));
                    break;
                case "tr" when tables.TryPeek(out WordTable? table):
                    table.Row++;
                    table.Cell = 0;
                    break;
                case "tc" when tables.TryPeek(out WordTable? table):
                    table.Cell++;
                    break;
                case "p":
                    paragraphNumber++;
                    if (xml.IsEmptyElement)
                        break;

                    if (text.Length > 0 && paragraphs.TryPeek(out string? previous))
                    {
                        yield return new TextPart(previous, text.ToString());
                        text.Clear();
                    }

                    string location = $"paragraph:{paragraphNumber}";
                    if (tables.TryPeek(out WordTable? current))
                        location = $"table:{current.Number}/row:{current.Row}/cell:{current.Cell}/{location}";
                    paragraphs.Push(location);
                    break;
                case "t" when paragraphs.Count > 0:
                    AppendBounded(text, ReadLeaf(xml));
                    break;
                case "tab" when paragraphs.Count > 0:
                    AppendBounded(text, '\t');
                    break;
                case "br" or "cr" when paragraphs.Count > 0:
                    AppendBounded(text, '\n');
                    break;
            }
        }
    }

    private static bool IsSheetElement(XmlReader xml, string name) =>
        xml.NodeType == XmlNodeType.Element && xml.LocalName == name &&
        xml.NamespaceURI is SheetNamespace or StrictSheetNamespace;

    private static IEnumerable<TextPart> ReadWorkbook(Stream snapshot, CancellationToken cancelled)
    {
        using var document = SpreadsheetDocument.Open(snapshot, isEditable: false);
        var workbook = document.WorkbookPart ?? throw new DocumentProblem("invalid_office_document");
        List<string> shared = ReadSharedStrings(workbook.SharedStringTablePart, cancelled);
        using XmlReader xml = OpenPartXml(workbook);
        while (xml.Read())
        {
            cancelled.ThrowIfCancellationRequested();
            if (xml.Depth != 2 || !IsSheetElement(xml, "sheet"))
                continue;

            string? id = xml.GetAttribute("id", RelationshipNamespace)
                ?? xml.GetAttribute("id", StrictRelationshipNamespace);
            if (id is null || !workbook.TryGetPartById(id, out OpenXmlPart? part) || part is not WorksheetPart sheet)
                continue;

            string name = xml.GetAttribute("name") ?? "worksheet";
            name = name[..FitUtf16(name, 0, Math.Min(128, name.Length))];
            foreach (TextPart row in ReadWorksheet(sheet, name, shared, cancelled))
                yield return row;
        }
    }

    private static List<string> ReadSharedStrings(SharedStringTablePart? part, CancellationToken cancelled)
    {
        var strings = new List<string>();
        if (part is null)
            return strings;

        using XmlReader xml = OpenPartXml(part);
        while (xml.Read())
        {
            cancelled.ThrowIfCancellationRequested();
            if (xml.Depth != 1 || !IsSheetElement(xml, "si"))
                continue;
            if (strings.Count == MaxSharedStrings)
                throw new DocumentProblem("office_content_limit");
            strings.Add(ReadRichString(xml, cancelled));
        }
        return strings;
    }

    private static string ReadRichString(XmlReader element, CancellationToken cancelled)
    {
        using XmlReader xml = element.ReadSubtree();
        var text = new StringBuilder();
        bool richRun = false;
        while (xml.Read())
        {
            cancelled.ThrowIfCancellationRequested();
            if (xml is { Depth: 1, NodeType: XmlNodeType.Element })
                richRun = IsSheetElement(xml, "r");

            // Only collect base text, including rich runs. Phonetic runs have their own text.
            if ((xml.Depth == 1 || (xml.Depth == 2 && richRun)) && IsSheetElement(xml, "t"))
                AppendBounded(text, ReadLeaf(xml));
        }
        return text.ToString();
    }

    private static IEnumerable<TextPart> ReadWorksheet(
        WorksheetPart sheet, string name, List<string> shared, CancellationToken cancelled)
    {
        using XmlReader xml = OpenPartXml(sheet);
        int rowNumber = 0;
        while (xml.Read())
        {
            cancelled.ThrowIfCancellationRequested();
            if (xml.Depth != 2 || !IsSheetElement(xml, "row"))
                continue;

            if (int.TryParse(xml.GetAttribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out int specified)
                && specified is > 0 and <= 1_048_576)
                rowNumber = specified;
            else
                rowNumber++;

            using XmlReader row = xml.ReadSubtree();
            var text = new StringBuilder();
            while (row.Read())
            {
                cancelled.ThrowIfCancellationRequested();
                if (row.Depth != 1 || !IsSheetElement(row, "c"))
                    continue;

                string? reference = row.GetAttribute("r");
                string? value = ReadCell(row, shared, cancelled);
                if (string.IsNullOrEmpty(value))
                    continue;
                if (text.Length > 0)
                    AppendBounded(text, '\t');
                if (reference is { Length: > 0 and <= 16 })
                {
                    AppendBounded(text, reference);
                    AppendBounded(text, '=');
                }
                AppendBounded(text, value);
            }

            if (text.Length > 0)
                yield return new TextPart($"sheet:{name}/row:{rowNumber}", text.ToString());
        }
    }

    private static string? ReadCell(XmlReader cell, List<string> shared, CancellationToken cancelled)
    {
        string? type = cell.GetAttribute("t");
        using XmlReader xml = cell.ReadSubtree();
        while (xml.Read())
        {
            cancelled.ThrowIfCancellationRequested();
            if (xml.Depth != 1)
                continue;
            if (type == "inlineStr" && IsSheetElement(xml, "is"))
                return ReadRichString(xml, cancelled);
            if (!IsSheetElement(xml, "v"))
                continue;

            // The stored value is also the cached result of a formula.
            string value = ReadLeaf(xml);
            if (type == "s")
            {
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)
                    && (uint)index < (uint)shared.Count)
                    return shared[index];
                throw new DocumentProblem("invalid_office_document");
            }
            return type == "b" ? value switch { "0" => "FALSE", "1" => "TRUE", _ => value } : value;
        }
        return null;
    }

    private static string DecodeText(byte[] bytes)
    {
        ReadOnlySpan<byte> input = bytes;
        (Encoding? Encoding, int Length) bom = input switch
        {
            [0x00, 0x00, 0xFE, 0xFF, ..] => (Utf32Be, 4),
            [0xFF, 0xFE, 0x00, 0x00, ..] => (Utf32Le, 4),
            [0xEF, 0xBB, 0xBF, ..] => (Utf8, 3),
            [0xFE, 0xFF, ..] => (Utf16Be, 2),
            [0xFF, 0xFE, ..] => (Utf16Le, 2),
            _ => (null, 0)
        };
        try
        {
            if (bom.Encoding is { } encoding)
                return encoding.GetString(input[bom.Length..]);

            try
            {
                return Utf8.GetString(input);
            }
            catch (DecoderFallbackException)
            {
                Encoding? gb18030 = CodePagesEncodingProvider.Instance.GetEncoding(
                    54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                return (gb18030 ?? throw new DocumentProblem("invalid_text_encoding")).GetString(input);
            }
        }
        catch (DecoderFallbackException error)
        {
            throw new DocumentProblem("invalid_text_encoding", error);
        }
    }

    private enum CsvState { FieldStart, Unquoted, Quoted, AfterQuote }

    private static IEnumerable<TextPart> ReadCsv(string text, CancellationToken cancelled)
    {
        var record = new StringBuilder();
        CsvState state = CsvState.FieldStart;
        int startLine = 1;
        int line = 1;
        int recordStart = 0;
        for (int index = 0; index < text.Length; index++)
        {
            if ((index & 1023) == 0)
                cancelled.ThrowIfCancellationRequested();

            char character = text[index];
            if (character is '\r' or '\n')
            {
                if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                    index++;
                if (state == CsvState.Quoted)
                    AppendBounded(record, '\n');
                else
                {
                    yield return new TextPart(CsvLocation(startLine, line), record.ToString());
                    record.Clear();
                    state = CsvState.FieldStart;
                    recordStart = index + 1;
                    startLine = line + 1;
                }
                line++;
                continue;
            }

            if (state == CsvState.Quoted)
            {
                if (character == '"')
                    state = CsvState.AfterQuote;
                else
                    AppendBounded(record, character);
            }
            else if (character == ',')
            {
                AppendBounded(record, '\t');
                state = CsvState.FieldStart;
            }
            else if (character == '"')
            {
                if (state == CsvState.Unquoted)
                    throw new DocumentProblem("invalid_csv");
                if (state == CsvState.AfterQuote)
                    AppendBounded(record, '"');
                state = CsvState.Quoted;
            }
            else
            {
                if (state == CsvState.AfterQuote)
                    throw new DocumentProblem("invalid_csv");
                AppendBounded(record, character);
                state = CsvState.Unquoted;
            }
        }

        if (state == CsvState.Quoted)
            throw new DocumentProblem("invalid_csv");
        if (recordStart < text.Length)
            yield return new TextPart(CsvLocation(startLine, line), record.ToString());
    }

    private static string CsvLocation(int startLine, int endLine) =>
        startLine == endLine ? $"line:{startLine}" : $"lines:{startLine}-{endLine}";
}
