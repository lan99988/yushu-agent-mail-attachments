#nullable enable

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using DocumentFormat.OpenXml.Packaging;
using SharpCompress.Compressors.Deflate;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace AgentMailAttachments;

internal sealed record TextPart(string Location, string Text, bool Truncated = false);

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
    private static readonly XmlReaderSettings OfficeXml = new()
    {
        CloseInput = true,
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxOfficeEntryBytes,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true
    };

    public static bool Supports(string path) => IsSupported(Path.GetExtension(path).ToLowerInvariant());

    private static bool IsSupported(string extension) =>
        extension is ".pdf" or ".docx" or ".xlsx" or ".csv" or ".txt" or ".md";

    public static IEnumerable<TextPart> Read(string path, CancellationToken cancelled)
    {
        cancelled.ThrowIfCancellationRequested();
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (!IsSupported(extension))
            throw new DocumentProblem("unsupported_format");

        using var source = File.OpenRead(path);
        bool office = extension is ".docx" or ".xlsx";
        long size = source.Length;
        if (size > (office || extension == ".pdf" ? MaxBinaryBytes : MaxTextBytes))
            throw new DocumentProblem("input_too_large");

        // Validate and parse the same Office bytes even if the source path can change.
        using var snapshot = office
            ? new MemoryStream(TakeSnapshot(source, (int)size, cancelled), writable: false)
            : null;
        IEnumerable<TextPart> parts;
        if (snapshot is not null)
        {
            ValidateOfficeZip(snapshot, cancelled);
            parts = extension == ".docx" ? ReadWord(snapshot, cancelled) : ReadWorkbook(snapshot, cancelled);
        }
        else if (extension == ".pdf")
        {
            parts = ReadPdf(source, cancelled);
        }
        else
        {
            string text = DecodeText(TakeSnapshot(source, (int)size, cancelled));
            parts = extension == ".csv" ? ReadCsv(text, cancelled) : text.Length == 0 ? [] : [new("text", text)];
        }

        foreach (TextPart part in LimitOutput(parts, cancelled))
            yield return part;
    }

    private static byte[] TakeSnapshot(Stream source, int size, CancellationToken cancelled)
    {
        var bytes = new byte[size];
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
                int count = FitUtf16(part.Text, offset, Math.Min(Math.Min(MaxPartChars, remaining), part.Text.Length - offset));
                if (count == 0 && offset < part.Text.Length)
                    break;
                yield return count == part.Text.Length ? part
                    : new TextPart($"{part.Location}/part:{++piece}", part.Text.Substring(offset, count));

                offset += count;
                remaining -= count;
                partCount++;
            } while (offset < part.Text.Length && remaining > 0 && partCount < MaxParts);

            if (remaining > 0 && partCount < MaxParts && offset == part.Text.Length)
                continue;
            cancelled.ThrowIfCancellationRequested();
            yield return new TextPart("", "", Truncated: true);
            yield break;
        }

        cancelled.ThrowIfCancellationRequested();
    }

    private static int FitUtf16(string text, int offset, int count)
    {
        int end = offset + count;
        return count > 0 && end < text.Length && char.IsSurrogatePair(text[end - 1], text[end]) ? count - 1 : count;
    }

    // Keep one extra UTF-16 code unit so the output limiter can see a split pair.
    private static void AppendBounded(StringBuilder buffer, ReadOnlySpan<char> text) =>
        buffer.Append(text[..Math.Min(MaxTotalChars + 1 - buffer.Length, text.Length)]);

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
                long remaining = entry.Length;
                var crc = new CRC32();
                while (true)
                {
                    cancelled.ThrowIfCancellationRequested();
                    int requested = (int)Math.Min(buffer.Length, remaining + 1);
                    int count = expanded.Read(buffer, 0, requested);
                    if (count == 0)
                        break;
                    remaining -= count;
                    if (remaining < 0)
                        throw new DocumentProblem("invalid_office_zip");
                    crc.SlurpBlock(buffer, 0, count);
                }
                // ZipArchive can cap the stream at the declared length, so also check its CRC.
                if (remaining != 0 || (uint)crc.Crc32Result != entry.Crc32)
                    throw new DocumentProblem("invalid_office_zip");
            }
        }
        catch (InvalidDataException error)
        {
            throw new DocumentProblem("invalid_office_zip", error);
        }

        snapshot.Position = 0;
    }

    private static XmlReader OpenPartXml(OpenXmlPart part) =>
        XmlReader.Create(part.GetStream(FileMode.Open, FileAccess.Read), OfficeXml);

    private static void CheckRoot(XmlReader xml, string name, string standard, string strict)
    {
        if (xml.MoveToContent() != XmlNodeType.Element || xml.LocalName != name ||
            (xml.NamespaceURI != standard && xml.NamespaceURI != strict))
            throw new DocumentProblem("invalid_office_document");
    }

    private static string ReadLeaf(XmlReader xml)
    {
        if (xml.IsEmptyElement)
            return "";
        xml.Read();
        string value = xml.NodeType == XmlNodeType.Element ? "" : xml.ReadContentAsString();
        if (xml.NodeType != XmlNodeType.EndElement)
            throw new XmlException("Expected text content in an Office value.");
        return value;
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
        using XmlReader xml = OpenPartXml(mainPart);
        CheckRoot(xml, "document", WordNamespace, StrictWordNamespace);
        while (xml.Read() && xml is not { NodeType: XmlNodeType.Element, Depth: 1, LocalName: "body",
            NamespaceURI: WordNamespace or StrictWordNamespace })
            cancelled.ThrowIfCancellationRequested();

        if (xml.EOF)
            throw new DocumentProblem("invalid_office_document");
        if (xml.IsEmptyElement)
            yield break;

        var tables = new Stack<WordTable>();
        var paragraphs = new Stack<string>();
        var text = new StringBuilder();
        int tableNumber = 0;
        int paragraphNumber = 0;
        while (xml.Read() && xml.Depth > 1)
        {
            cancelled.ThrowIfCancellationRequested();
            if (xml.NamespaceURI is not (WordNamespace or StrictWordNamespace))
                continue;

            switch (xml)
            {
                case { NodeType: XmlNodeType.EndElement, LocalName: "p" }:
                    string location = paragraphs.Pop();
                    if (text.Length > 0)
                    {
                        yield return new TextPart(location, text.ToString());
                        text.Clear();
                    }
                    break;
                case { NodeType: XmlNodeType.EndElement, LocalName: "tbl" }:
                    tables.Pop();
                    break;
                case { NodeType: XmlNodeType.Element, LocalName: "tbl" }:
                    tableNumber++;
                    if (!xml.IsEmptyElement)
                        tables.Push(new WordTable(tableNumber));
                    break;
                case { NodeType: XmlNodeType.Element, LocalName: "tr" } when tables.TryPeek(out WordTable? table):
                    table.Row++;
                    table.Cell = 0;
                    break;
                case { NodeType: XmlNodeType.Element, LocalName: "tc" } when tables.TryPeek(out WordTable? table):
                    table.Cell++;
                    break;
                case { NodeType: XmlNodeType.Element, LocalName: "p" }:
                    paragraphNumber++;
                    if (xml.IsEmptyElement)
                        break;

                    if (text.Length > 0)
                    {
                        yield return new TextPart(paragraphs.Peek(), text.ToString());
                        text.Clear();
                    }

                    string nextLocation = $"paragraph:{paragraphNumber}";
                    if (tables.TryPeek(out WordTable? current))
                        nextLocation = $"table:{current.Number}/row:{current.Row}/cell:{current.Cell}/{nextLocation}";
                    paragraphs.Push(nextLocation);
                    break;
                case { NodeType: XmlNodeType.Element, LocalName: "t" } when paragraphs.Count > 0:
                    AppendBounded(text, ReadLeaf(xml));
                    break;
                case { NodeType: XmlNodeType.Element, LocalName: "tab" } when paragraphs.Count > 0:
                    AppendBounded(text, '\t');
                    break;
                case { NodeType: XmlNodeType.Element, LocalName: "br" or "cr" } when paragraphs.Count > 0:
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
        using XmlReader xml = OpenPartXml(workbook);
        CheckRoot(xml, "workbook", SheetNamespace, StrictSheetNamespace);
        List<string> shared = ReadSharedStrings(workbook.SharedStringTablePart, cancelled);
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
        CheckRoot(xml, "sst", SheetNamespace, StrictSheetNamespace);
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

    private static string ReadRichString(XmlReader xml, CancellationToken cancelled)
    {
        if (xml.IsEmptyElement)
            return "";
        int itemDepth = xml.Depth;
        string first = "";
        StringBuilder? text = null;
        bool richRun = false;
        while (xml.Read() && xml.Depth > itemDepth)
        {
            cancelled.ThrowIfCancellationRequested();
            int depth = xml.Depth - itemDepth;
            if (depth == 1 && xml.NodeType == XmlNodeType.Element)
                richRun = IsSheetElement(xml, "r");

            // Only collect base text, including rich runs. Phonetic runs have their own text.
            if ((depth == 1 || (depth == 2 && richRun)) && IsSheetElement(xml, "t"))
            {
                string run = ReadLeaf(xml);
                if (first.Length == 0)
                    first = run.Length > MaxTotalChars ? run[..(MaxTotalChars + 1)] : run;
                else if (run.Length > 0 && first.Length <= MaxTotalChars)
                    AppendBounded(text ??= new StringBuilder(first), run);
            }
        }
        return text?.ToString() ?? first;
    }

    private static IEnumerable<TextPart> ReadWorksheet(
        WorksheetPart sheet, string name, List<string> shared, CancellationToken cancelled)
    {
        using XmlReader xml = OpenPartXml(sheet);
        CheckRoot(xml, "worksheet", SheetNamespace, StrictSheetNamespace);
        var text = new StringBuilder();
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

            if (xml.IsEmptyElement)
                continue;
            while (xml.Read() && xml.Depth > 2)
            {
                cancelled.ThrowIfCancellationRequested();
                if (xml.Depth != 3 || !IsSheetElement(xml, "c"))
                    continue;

                string? reference = xml.GetAttribute("r");
                string? value = ReadCell(xml, shared, cancelled);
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
            {
                yield return new TextPart($"sheet:{name}/row:{rowNumber}", text.ToString());
                text.Clear();
            }
        }
    }

    private static string? ReadCell(XmlReader xml, List<string> shared, CancellationToken cancelled)
    {
        if (xml.IsEmptyElement)
            return null;
        string? type = xml.GetAttribute("t");
        string? value = null;
        int childDepth = xml.Depth + 1;
        while (xml.Read() && xml.Depth >= childDepth)
        {
            cancelled.ThrowIfCancellationRequested();
            if (value is not null || xml.Depth != childDepth)
                continue;
            if (type == "inlineStr" && IsSheetElement(xml, "is"))
                value = ReadRichString(xml, cancelled);
            else if (IsSheetElement(xml, "v"))
                value = ReadLeaf(xml); // Formula cells expose their cached value here.
        }
        if (type != "s" || value is null)
            return type == "b" ? value switch { "0" => "FALSE", "1" => "TRUE", _ => value } : value;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)
            && (uint)index < (uint)shared.Count)
            return shared[index];
        throw new DocumentProblem("invalid_office_document");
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

    private static IEnumerable<TextPart> ReadCsv(string text, CancellationToken cancelled)
    {
        var record = new StringBuilder();
        int line = 1;
        for (int position = 0; position < text.Length; line++)
        {
            int startLine = line;
            string value = ReadCsvRecord(text, record, ref position, ref line, cancelled);
            string location = startLine == line ? $"line:{line}" : $"lines:{startLine}-{line}";
            yield return new TextPart(location, value);
            if (position < text.Length)
                position = AfterNewline(text, position);
        }
    }

    private static string ReadCsvRecord(string text, StringBuilder record, ref int position, ref int line,
        CancellationToken cancelled)
    {
        bool inQuotes = false;
        while (true)
        {
            cancelled.ThrowIfCancellationRequested();
            ReadOnlySpan<char> literal = text.AsSpan(position);
            int end = literal.IndexOfAny('"', '\r', '\n');
            if (end >= 0)
                literal = literal[..end];
            position += literal.Length;
            if (inQuotes)
            {
                AppendBounded(record, literal);
                if (position == text.Length)
                    throw new DocumentProblem("invalid_csv");
                if (text[position] != '"')
                {
                    AppendBounded(record, '\n');
                    position = AfterNewline(text, position);
                    line++;
                    continue;
                }
                if (++position == text.Length || text[position] is '\r' or '\n')
                    break;
                char next = text[position++];
                if (next is not ('"' or ','))
                    throw new DocumentProblem("invalid_csv");
                inQuotes = next == '"';
                AppendBounded(record, inQuotes ? '"' : '\t');
                continue;
            }

            bool startsQuotedField = position < text.Length && text[position] == '"';
            if (!startsQuotedField && record.Length == 0)
            {
                literal = literal[..Math.Min(literal.Length, MaxTotalChars + 1)];
                return string.Create(literal.Length, literal, static (destination, input) => input.Replace(destination, ',', '\t'));
            }
            if (!literal.IsEmpty)
            {
                if (startsQuotedField && literal[^1] != ',')
                    throw new DocumentProblem("invalid_csv");
                int start = record.Length;
                AppendBounded(record, literal);
                record.Replace(',', '\t', start, record.Length - start);
            }
            if (!startsQuotedField)
                break;
            position++;
            inQuotes = true;
        }

        string value = record.ToString();
        record.Clear();
        return value;
    }

    private static int AfterNewline(string text, int position) =>
        text[position] == '\r' && position + 1 < text.Length && text[position + 1] == '\n'
            ? position + 2 : position + 1;
}
