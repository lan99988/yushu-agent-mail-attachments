using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AgentMailAttachments;

const int rows = 2048, cursor = 2040, samples = 300;
var label = string.Concat(Enumerable.Repeat("江苏某供应商采购报价", 11)) + "😀";
var scratch = Directory.CreateTempSubdirectory("agent-mail-paging-");
var oldPath = Path.Combine(scratch.FullName, "original.jsonl");
var indexedPath = SnippetFile.PathFor(scratch.FullName, "indexed");
var reader = new SnippetFile.Reader(scratch.FullName);
var baselineJson = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{ PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

try
{
    using (var old = new StreamWriter(oldPath))
    using (var indexed = new SnippetFile.Writer(indexedPath))
    {
        for (var row = 1; row <= rows; row++)
        {
            var part = new Snippet($"line:{row}", $"{row:0000}\t{label}");
            old.WriteLine(JsonSerializer.Serialize(part, baselineJson));
            indexed.Add(part.Location, part.Text);
        }
        indexed.Complete();
    }

    var oldSamples = new Observation[samples];
    var indexedSamples = new Observation[samples];
    var warmSamples = new Observation[samples];
    var expected = Original();
    for (var pass = -30; pass < samples; pass++)
    {
        var old = default(Observation);
        var indexed = default(Observation);
        if ((pass & 1) == 0)
        {
            old = Measure(Original);
            indexed = Measure(Indexed);
        }
        else
        {
            indexed = Measure(Indexed);
            old = Measure(Original);
        }
        var warm = Measure(Warm);
        if (pass < 0) continue;
        warmSamples[pass] = warm;
        oldSamples[pass] = old;
        indexedSamples[pass] = indexed;
    }
    Console.WriteLine($"rows={rows} cursor={cursor} returned={expected.Excerpts.Count} samples={samples}");
    Print("original", oldSamples, oldPath);
    Print("indexed", indexedSamples, indexedPath);
    Print("warm", warmSamples, indexedPath);

    Observation Measure(Func<(List<Snippet> Excerpts, int? Next)> read)
    {
        var memory = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        var page = read();
        var elapsed = Stopwatch.GetElapsedTime(start);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - memory;
        if (page.Next != expected.Next || !page.Excerpts.SequenceEqual(expected.Excerpts))
            throw new InvalidDataException("Page text, citations or cursor changed.");
        return new(elapsed.TotalMicroseconds, allocated);
    }
}
finally
{
    File.Delete(oldPath);
    File.Delete(indexedPath);
    scratch.Delete();
}

(List<Snippet> Excerpts, int? Next) Indexed()
{
    using var file = SnippetFile.OpenFile(indexedPath);
    return SnippetFile.ReadPage(file, cursor);
}

(List<Snippet> Excerpts, int? Next) Warm() => reader.Read("indexed", cursor);

// v0.1.0 MailService.Read, excluding the common session check and MCP serialization.
(List<Snippet> Excerpts, int? Next) Original()
{
    var page = new List<Snippet>();
    var size = 0;
    foreach (var line in File.ReadLines(oldPath).Skip(cursor))
    {
        if (JsonSerializer.Deserialize<Snippet>(line, baselineJson) is not { } part) continue;
        if (page.Count > 0 && (size + part.Text.Length > 6000 || page.Count >= 40))
            return (page, cursor + page.Count);
        page.Add(part);
        size += part.Text.Length;
    }
    return (page, null);
}

static void Print(string name, Observation[] measurements, string path)
{
    var time = measurements.Select(m => m.Microseconds).Order().ToArray();
    var memory = measurements.Select(m => m.Allocated).Order().ToArray();
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"{name} p50_us={time[time.Length / 2]:F2} p95_us={time[(int)Math.Ceiling(time.Length * .95) - 1]:F2} " +
        $"p50_allocated_bytes={memory[memory.Length / 2]} file_bytes={new FileInfo(path).Length}"));
}

internal readonly record struct Observation(double Microseconds, long Allocated);
