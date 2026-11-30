using System.Text;
using System.Text.Json;

namespace AgentMailAttachments;

internal static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
}

internal sealed record MailFile(string AttachmentId, string Name, string LocalPath, string? MailPassword);
internal sealed record ManualPassword(string AttachmentId, string Path, string Value);
internal sealed record WorkOrder(string Directory, List<MailFile> Files, ManualPassword? Manual);
internal sealed record FileFinding(string AttachmentId, string Path, string Status, string? FileId = null,
    string? Detail = null, bool Truncated = false);
internal sealed record Snippet(string Location, string Text);

internal static class AttachmentWorker
{
    private const int MaxFileText = 4_000_000;
    private const int MaxSessionText = 12_000_000;
    internal const int TextPageSize = 6000;

    public static bool IsArchive(string path) => Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".rar" or ".7z";

    public static async Task<int> MainAsync()
    {
        var json = await Console.In.ReadLineAsync();
        if (json is null) return 2;
        var order = JsonSerializer.Deserialize<WorkOrder>(json, Wire.Json);
        if (order is null) return 2;
        var parts = Path.Combine(order.Directory, "parts");
        Guard.SecureDirectory(parts);
        using var journal = new StreamWriter(Path.Combine(order.Directory, "index.jsonl"), append: false, new UTF8Encoding(false))
        { AutoFlush = true };
        var budget = new ArchiveBudget();
        var textWritten = 0;
        var secrets = order.Files.Select(f => f.MailPassword).Append(order.Manual?.Value).Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal).Cast<string>().OrderByDescending(s => s.Length).ToArray();
        foreach (var item in order.Files) Walk(item, item.LocalPath, item.Name, 0);
        return 0;

        string Redact(string value)
        {
            foreach (var secret in secrets) value = value.Replace(secret, "[解压密码已隐藏]", StringComparison.Ordinal);
            return value;
        }

        void Report(FileFinding finding) => journal.WriteLine(JsonSerializer.Serialize(finding, Wire.Json));

        void Walk(MailFile top, string local, string display, int levels)
        {
            var safeDisplay = Redact(Guard.Caption(display, 1800));
            void Failure(string code, string? detail = null) => Report(new(top.AttachmentId, safeDisplay, code, Detail: detail));
            if (IsArchive(local))
            {
                if (levels >= ArchiveBudget.MaxDepth)
                {
                    Failure("depth_limit", "最多解压三层归档。");
                    return;
                }
                var into = Path.Combine(order.Directory, "unpack-" + Guid.NewGuid().ToString("N"));
                Guard.SecureDirectory(into);
                try
                {
                    var manual = order.Manual?.AttachmentId == top.AttachmentId &&
                        order.Manual.Path == safeDisplay ? order.Manual.Value : null;
                    var password = manual ?? (levels == 0 ? top.MailPassword : null);
                    ArchiveReader.Extract(local, into, password, budget, CancellationToken.None);
                    Report(new(top.AttachmentId, safeDisplay, "archive_opened"));
                    foreach (var child in Directory.EnumerateFiles(into, "*", SearchOption.AllDirectories)
                        .OrderBy(p => p, StringComparer.Ordinal))
                    {
                        var relative = Path.GetRelativePath(into, child).Replace(Path.DirectorySeparatorChar, '/');
                        Walk(top, child, display + "!/" + relative, levels + 1);
                    }
                }
                catch (ArchiveProblem e) { Failure(e.Code); }
                catch (IOException) { Failure("archive_io"); }
                finally { Guard.DeleteTree(into); }
                return;
            }
            if (!DocumentReader.Supports(local))
            {
                Failure(System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(local),
                    @"\.(r\d\d|z\d\d|\d{3})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    ? "split_archive" : "unsupported_file");
                return;
            }
            if (textWritten >= MaxSessionText) { Failure("text_limit"); return; }

            var handle = Guid.NewGuid().ToString("N");
            var partFile = Path.Combine(parts, handle + ".jsonl");
            var committed = false;
            try
            {
                var fileText = 0;
                var truncated = false;
                using (var stream = new StreamWriter(partFile, append: false, new UTF8Encoding(false)))
                {
                    foreach (var part in DocumentReader.Read(local, CancellationToken.None))
                    {
                        var value = Redact(part.Text);
                        if (string.IsNullOrWhiteSpace(value)) continue;
                        var space = Math.Min(MaxSessionText - textWritten, MaxFileText - fileText);
                        var take = Math.Min(space, value.Length);
                        if (take > 0 && take < value.Length && char.IsHighSurrogate(value[take - 1])) take--;
                        for (var i = 0; i < take;)
                        {
                            var count = Math.Min(TextPageSize, take - i);
                            if (char.IsHighSurrogate(value[i + count - 1])) count--;
                            if (count <= 0) break;
                            var text = value.Substring(i, count);
                            stream.WriteLine(JsonSerializer.Serialize(new Snippet(Redact(Guard.Caption(part.Location)), text), Wire.Json));
                            i += count;
                        }
                        fileText += take;
                        textWritten += take;
                        if (take < value.Length)
                        {
                            truncated = true;
                            break;
                        }
                    }
                }
                if (fileText == 0) { Failure("no_text", "文件没有可提取的文本。"); return; }
                Report(new(top.AttachmentId, safeDisplay, "readable", handle, Truncated: truncated));
                committed = true;
            }
            catch (DocumentProblem e) { Failure(e.Code); }
            catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
            { Failure("unreadable_file"); }
            finally { if (!committed) File.Delete(partFile); }
        }
    }
}
