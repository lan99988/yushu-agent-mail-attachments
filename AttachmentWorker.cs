using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Text.RegularExpressions;

namespace AgentMailAttachments;

internal static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };
}

internal sealed record MailFile(string AttachmentId, string Name, string LocalPath, string? MailPassword);
internal sealed record ArchivePassword(string Key, string Value);
internal sealed record UnlockAttempt(string AttachmentId, ArchivePassword[] Passwords);
internal sealed record WorkOrder(string Directory, List<MailFile> Files, ArchivePassword[] Passwords);
internal sealed record FileFinding(string AttachmentId, string Path, string Status, string? FileId = null,
    string? Detail = null, bool Truncated = false, string[]? UnlockKeys = null);

internal static partial class AttachmentWorker
{
    private const int MaxFileText = 4_000_000;
    private const int MaxSessionText = 12_000_000;

    public static bool IsArchive(string path) => Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".rar" or ".7z";

    [GeneratedRegex(@"\.(r\d\d|z\d\d|\d{3})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SplitArchive();

    public static string UnsupportedStatus(string name) => SplitArchive().IsMatch(name) ? "split_archive" : "unsupported_file";
    public static bool NeedsPassword(string status) => status is "password_required" or "password_invalid";

    public static Func<string, string> Redactor(IEnumerable<string?> passwords)
    {
        const string hidden = "[解压密码已隐藏]";
        var literals = passwords.OfType<string>().Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).Select(Regex.Escape).ToArray();
        if (literals.Length == 0) return value => value;
        var pattern = new Regex(string.Join('|', literals), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        return value =>
        {
            try { return pattern.Replace(value, hidden); }
            catch (RegexMatchTimeoutException) { return hidden; }
        };
    }

    public static async Task<int> MainAsync()
    {
        var json = await Console.In.ReadLineAsync();
        if (json is null || JsonSerializer.Deserialize<WorkOrder>(json, Wire.Json) is not { } order) return 2;
        var parts = Path.Combine(order.Directory, "parts");
        Guard.SecureDirectory(parts);
        using var journal = new StreamWriter(Path.Combine(order.Directory, "index.jsonl")) { AutoFlush = true };
        var budget = new ArchiveBudget();
        var textWritten = 0;
        var redact = Redactor(order.Files.Select(file => file.MailPassword).Concat(order.Passwords.Select(item => item.Value)));
        var passwords = order.Passwords.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        foreach (var item in order.Files) Walk(item, item.LocalPath, item.Name, item.Name, []);
        return 0;

        void Report(FileFinding finding) => journal.WriteLine(JsonSerializer.Serialize(finding, Wire.Json));

        void Walk(MailFile top, string local, string display, string entryName, string[] parents)
        {
            var caption = Guard.Caption(redact(display), 1800);
            void Failure(string code, string? detail = null, string[]? keys = null) =>
                Report(new(top.AttachmentId, caption, code, Detail: detail, UnlockKeys: keys));
            if (IsArchive(local))
            {
                if (parents.Length >= ArchiveBudget.MaxDepth)
                {
                    Failure("depth_limit", "最多解压三层归档。");
                    return;
                }
                var parentKey = parents.Length == 0 ? top.AttachmentId : parents[^1];
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(parentKey + '\0' + entryName)));
                string[] trail = [.. parents, key];
                var into = Path.Combine(order.Directory, "unpack-" + Guid.NewGuid().ToString("N"));
                Guard.SecureDirectory(into);
                try
                {
                    var password = passwords.GetValueOrDefault(key) ?? (parents.Length == 0 ? top.MailPassword : null);
                    ArchiveReader.Extract(local, into, password, budget, CancellationToken.None);
                    Report(new(top.AttachmentId, caption, "archive_opened"));
                    foreach (var child in Directory.EnumerateFiles(into, "*", SearchOption.AllDirectories)
                                 .OrderBy(path => path, StringComparer.Ordinal))
                    {
                        var relative = Path.GetRelativePath(into, child).Replace(Path.DirectorySeparatorChar, '/');
                        Walk(top, child, display + "!/" + relative, relative, trail);
                    }
                }
                catch (ArchiveProblem error) { Failure(error.Code, keys: NeedsPassword(error.Code) ? trail : null); }
                catch (IOException) { Failure("archive_io"); }
                finally { Guard.DeleteTree(into); }
                return;
            }
            if (!DocumentReader.Supports(local)) { Failure(UnsupportedStatus(local)); return; }
            var capacity = Math.Min(MaxFileText, MaxSessionText - textWritten);
            if (capacity == 0) { Failure("text_limit"); return; }

            var handle = Guid.NewGuid().ToString("N");
            var path = SnippetFile.PathFor(parts, handle);
            var committed = false;
            try
            {
                var written = 0;
                var truncated = false;
                using (var output = new SnippetFile.Writer(path))
                {
                    foreach (var part in DocumentReader.Read(local, CancellationToken.None))
                    {
                        var value = redact(part.Text);
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            var take = Fit(value, 0, Math.Min(capacity - written, value.Length));
                            var location = Guard.Caption(redact(part.Location));
                            for (var start = 0; start < take;)
                            {
                                var count = Fit(value, start, Math.Min(SnippetFile.TextPageSize, take - start));
                                output.Add(location, value.Substring(start, count));
                                start += count;
                            }
                            written += take;
                            truncated = take < value.Length;
                        }
                        truncated |= part.Truncated;
                        if (truncated) break;
                    }
                    output.Complete();
                }
                if (written == 0) { Failure("no_text", "文件没有可提取的文本。"); return; }
                Report(new(top.AttachmentId, caption, "readable", handle, Truncated: truncated));
                committed = true;
                textWritten += written;
            }
            catch (DocumentProblem error) { Failure(error.Code); }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            { Failure("unreadable_file"); }
            finally { if (!committed) File.Delete(path); }
        }
    }

    private static int Fit(string value, int start, int count)
    {
        var end = start + count;
        return count > 0 && end < value.Length && char.IsSurrogatePair(value[end - 1], value[end]) ? count - 1 : count;
    }
}
