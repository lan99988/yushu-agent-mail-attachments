using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentMailAttachments;

internal sealed partial class MailService : IAsyncDisposable
{
    private sealed record ReadSession(string Directory, SnippetFile.Reader Reader, object Source, Dictionary<string, FileFinding> Files, DateTimeOffset Expires);

    private readonly string instance;
    private readonly ConcurrentDictionary<string, ReadSession> sessions = new(StringComparer.Ordinal);
    private readonly UnlockStore unlock = new();
    private readonly SemaphoreSlim inspectGate = new(1, 1);
    private readonly Timer cleanup;
    public MailCli Cli { get; }

    public MailService()
    {
        var root = Environment.GetEnvironmentVariable("AGENT_MAIL_DATA");
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify), "agent-mail-attachments");
        if (!Path.IsPathFullyQualified(root)) throw new IOException("Data directory must be absolute.");
        root = Path.GetFullPath(root);
        Guard.SecureDirectory(root);
        var state = Path.Combine(root, "sessions");
        Guard.SecureDirectory(state);
        SweepAbandoned(state);
        instance = Path.Combine(state, $"instance-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Guard.SecureDirectory(instance);
        Cli = new MailCli(root);
        cleanup = new Timer(_ => Expire(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public async Task<object> Find(string? subject, string? sender, string? after, string? before, string? folder,
        bool hasAttachments, int limit, string? cursor, CancellationToken ct)
    {
        if (subject is { Length: > 256 } || cursor is { Length: > 2048 } ||
            subject?.Any(char.IsControl) == true || cursor?.Any(char.IsControl) == true)
            throw new ToolProblem("invalid_input", "主题或分页参数格式无效。");
        if (!string.IsNullOrWhiteSpace(sender) &&
            (sender.Length > 320 || !MailAddress.TryCreate(sender, out var parsed) || parsed.Address != sender))
            throw new ToolProblem("invalid_input", "请使用完整的发件人邮箱地址。");
        if (folder is not null && folder is not ("inbox" or "sent" or "spam" or "trash"))
            throw new ToolProblem("invalid_input", "邮箱目录只支持 inbox、sent、spam 或 trash。");
        var since = Date(after);
        var until = Date(before);
        if (since >= until)
            throw new ToolProblem("invalid_input", "起始日期必须早于结束日期。");
        var query = !string.IsNullOrWhiteSpace(subject) || !string.IsNullOrWhiteSpace(sender);
        List<string> args = ["message", query ? "+search" : "+list",
            "--dir", folder ?? "inbox", "--limit", Math.Clamp(limit, 1, 50).ToString(CultureInfo.InvariantCulture)];
        Add("--q", subject);
        if (!string.IsNullOrWhiteSpace(subject)) Add("--search-in", "SEARCH_IN_SUBJECT");
        Add("--from", sender);
        Add("--after", since?.ToString("o", CultureInfo.InvariantCulture));
        Add("--before", until?.ToString("o", CultureInfo.InvariantCulture));
        Add("--cursor", cursor);
        if (hasAttachments) args.Add("--has-attachments");
        var result = await Cli.Call(args, ct);
        var pagination = result.Get("pagination");
        return new { ok = true, messages = result.Get("data").Items().Where(m =>
                Guard.MessageId().IsMatch(m.Str("message_id") ?? "")).Select(m => Source(m)).ToArray(),
            next_cursor = pagination.Str("next_cursor"), has_more = pagination.IsTrue("has_more") };

        void Add(string flag, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) args.AddRange([flag, value]);
        }
    }

    public async Task<object> Inspect(string messageId, string[]? attachmentIds, string? unlockId, CancellationToken ct)
    {
        if (messageId is null || !Guard.MessageId().IsMatch(messageId))
            throw new ToolProblem("invalid_message_id", "请使用 find_mail 返回的邮件 ID。");
        if (attachmentIds is not null &&
            (attachmentIds.Length > 50 || attachmentIds.Any(id => id is null || !Guard.AttachmentId().IsMatch(id))))
            throw new ToolProblem("invalid_attachment_id", "附件 ID 格式或数量无效。");
        if (!await inspectGate.WaitAsync(TimeSpan.FromSeconds(3), ct))
            throw new ToolProblem("inspection_busy", "另一个附件任务正在运行，请稍后重试。");
        string? directory = null;
        try
        {
            Expire();
            if (sessions.Count >= 8) throw new ToolProblem("session_limit", "当前有 8 个读取会话，请等待旧会话到期后再试。");
            var attempt = string.IsNullOrEmpty(unlockId) ? null : unlock.Pending(unlockId, messageId);
            var message = await Cli.Call(["message", "+read", "--id", messageId], ct);
            var attachments = message.Get("attachments").Items().Take(51)
                .Select(a => (Id: a.Str("attachment_id") ?? "", Name: a.Str("filename") ?? "", Metadata: a)).ToArray();
            if (attachments.Length > 50)
                throw new ToolProblem("attachment_limit", "这封邮件的附件数量超过处理上限。");
            var available = attachments.Where(a => Guard.AttachmentId().IsMatch(a.Id)).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            if (attachments.Count(a => Guard.AttachmentId().IsMatch(a.Id)) != available.Count)
                throw new ToolProblem("attachment_metadata", "邮箱返回了重复的附件 ID，无法安全区分这些附件。");
            var ids = (attempt is null ? attachmentIds ?? [] : [attempt.AttachmentId]).ToHashSet(StringComparer.Ordinal);
            if (!ids.IsSubsetOf(available))
                throw new ToolProblem("attachment_not_found", "指定的附件不在这封邮件中。");
            var selected = attachments.Where(a => ids.Count == 0 || ids.Contains(a.Id));
            var labels = Labels(message.Str("body"), message.Str("body_format"));
            var uniqueNames = attachments.CountBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Where(a => a.Value == 1).Select(a => a.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var onlyArchive = attachments.Count(a => AttachmentWorker.IsArchive(a.Name)) == 1;
            ArchivePassword[] passwords = attempt?.Passwords ?? [];
            var redact = AttachmentWorker.Redactor(passwords.Select(p => p.Value)
                .Concat(attachments.Select(a => Candidate(a.Name))));
            var source = Source(message, redact);
            var sessionId = Guid.NewGuid().ToString("N");
            directory = Path.Combine(instance, sessionId);
            Guard.SecureDirectory(directory);
            var downloads = Path.Combine(directory, "downloads");
            Guard.SecureDirectory(downloads);
            List<MailFile> files = [];
            List<FileFinding> report = [];
            List<object> oversized = [];
            string? notice = null;
            const long maxDownload = 200L * 1024 * 1024;
            long bytes = 0;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(65));
            foreach (var (id, name, metadata) in selected)
            {
                ct.ThrowIfCancellationRequested();
                var caption = ScrubLabels(Guard.Caption(redact(name)));
                if (!available.Contains(id))
                {
                    var url = metadata.Str("download_url");
                    if (url is { Length: <= 4096 } && Uri.TryCreate(url, UriKind.Absolute, out var https) &&
                        https.Scheme == Uri.UriSchemeHttps && https.UserInfo.Length == 0)
                        oversized.Add(new { path = caption, status = "download_link_only", detail = "请在原邮件中打开超大附件。" });
                    else report.Add(new("", caption, "attachment_unavailable"));
                    continue;
                }
                if (!Guard.SafeName(name)) { report.Add(new(id, caption, "unsafe_name")); continue; }
                if (!AttachmentWorker.IsArchive(name) && !DocumentReader.Supports(name))
                {
                    report.Add(new(id, caption, AttachmentWorker.UnsupportedStatus(name)));
                    continue;
                }
                if (metadata.Number("size") is { } declared && (declared < 0 || declared > maxDownload - bytes))
                { report.Add(new(id, caption, "download_limit")); continue; }
                if (deadline.IsCancellationRequested) { report.Add(new(id, caption, "not_processed")); continue; }

                var target = Path.Combine(downloads, id);
                Guard.SecureDirectory(target);
                try
                {
                    var result = await Cli.Call(["attachment", "+download", "--msg", messageId, "--att", id, "--output", "."],
                        deadline.Token, target);
                    var local = DownloadPath(result.Str("saved_to"), target);
                    var length = new FileInfo(local).Length;
                    if (length > maxDownload - bytes)
                        throw new ToolProblem("download_limit", "附件超过剩余下载配额。");
                    bytes += length;
                    files.Add(new(id, name, local, Candidate(name)));
                }
                catch (ToolProblem error)
                {
                    Guard.DeleteTree(target);
                    report.Add(new(id, caption, error.Code, Detail: error.Message));
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    Guard.DeleteTree(target);
                    report.Add(new(id, caption, "download_timeout"));
                    notice = "达到下载时间上限，后面的附件暂未处理。";
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Guard.DeleteTree(target);
                    report.Add(new(id, caption, "download_path"));
                }
            }
            if (files.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (attempt is not null) unlock.Consume(unlockId!);
                try { await RunWorker(new WorkOrder(directory, files, passwords), ct); }
                catch (ToolProblem error) { notice = error.Message; }
            }
            Guard.DeleteTree(downloads);
            foreach (var path in Directory.EnumerateDirectories(directory, "unpack-*")) Guard.DeleteTree(path);
            var journal = Path.Combine(directory, "index.jsonl");
            if (File.Exists(journal))
            {
                foreach (var line in File.ReadLines(journal))
                {
                    try
                    {
                        if (JsonSerializer.Deserialize<FileFinding>(line, Wire.Json) is { } finding) report.Add(finding);
                    }
                    catch (JsonException) { notice ??= "解析中断，已呈现完成的部分。"; }
                }
                File.Delete(journal);
            }
            var completed = report.Select(f => f.AttachmentId).ToHashSet(StringComparer.Ordinal);
            foreach (var item in files.Where(f => !completed.Contains(f.AttachmentId)))
                report.Add(new(item.AttachmentId, ScrubLabels(Guard.Caption(redact(item.Name))), "not_processed"));
            var readable = report.Where(entry => entry.FileId is not null).ToDictionary(entry => entry.FileId!, StringComparer.Ordinal);
            List<object> output = [];
            foreach (var entry in report)
            {
                string? link = null, ticket = null;
                if (entry.UnlockKeys is { Length: > 0 } trail)
                {
                    try { (ticket, link) = await unlock.Create(messageId, entry.AttachmentId, trail, passwords, ct); }
                    catch (ToolProblem) { }
                }
                output.Add(new { attachment_id = entry.AttachmentId, path = entry.Path, status = entry.Status, file_id = entry.FileId,
                    detail = entry.Detail, truncated = entry.Truncated, unlock_id = ticket, unlock_url = link });
            }
            var expires = DateTimeOffset.UtcNow.AddMinutes(15);
            if (readable.Count > 0)
            {
                sessions[sessionId] = new(directory, new SnippetFile.Reader(Path.Combine(directory, "parts")), source, readable, expires);
                directory = null;
            }
            return new { ok = true, source, session_id = directory is null ? sessionId : null, expires_at = directory is null ?
                 expires.ToString("o", CultureInfo.InvariantCulture) : null, files = output, large_attachments = oversized, notice };

            string? Candidate(string name)
            {
                if (!AttachmentWorker.IsArchive(name)) return null;
                var named = uniqueNames.Contains(name) ? labels.GetValueOrDefault(name) : null;
                var candidates = named ?? (onlyArchive ? labels.GetValueOrDefault("") : null);
                return candidates is { Length: 1 } ? candidates[0] : null;
            }
        }
        finally
        {
            if (directory is not null) Guard.DeleteTree(directory);
            inspectGate.Release();
        }
    }

    public object Read(string sessionId, string fileId, int cursor = 0)
    {
        if (cursor is < 0 or > 100_000)
            throw new ToolProblem("invalid_cursor", "请使用读取工具返回的分页位置。");
        if (sessionId is null || !sessions.TryGetValue(sessionId, out var session) || session.Expires <= DateTimeOffset.UtcNow)
            throw new ToolProblem("session_expired", "读取会话已失效，请重新检查附件。");
        if (fileId is null || !session.Files.TryGetValue(fileId, out var finding))
            throw new ToolProblem("file_not_found", "文件 ID 不属于这个会话。");
        try
        {
            var (excerpts, next) = session.Reader.Read(fileId, cursor);
            return new { ok = true, source = session.Source, attachment_id = finding.AttachmentId, path = finding.Path,
                excerpts, next_cursor = next, truncated = finding.Truncated };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or FormatException or UnauthorizedAccessException)
        { throw new ToolProblem("session_expired", "临时文件已失效，请重新检查附件。"); }
    }

    public async Task<object> Doctor(bool online, CancellationToken token)
    {
        var info = await Cli.Call(["auth", "status"], token);
        if (!info.IsTrue("logged_in"))
            throw new ToolProblem("auth_required", "未找到此配置的授权。请设置相同 AGENTLY_WORKSPACE 后运行 agently-cli auth login。");
        if (online) await Cli.Call(["+me"], token);
        return new { ok = true, workspace = Cli.Profile, storage = Guard.Caption(info.Str("storage")),
            token_status = Guard.Caption(info.Str("token_status")), verified_connection = online };
    }

    private static object Source(JsonElement message, Func<string, string>? redact = null) => new
    {
        message_id = Guard.Caption(message.Str("message_id")),
        subject = ScrubLabels(Guard.Caption(redact?.Invoke(message.Str("subject") ?? "") ?? message.Str("subject"))),
        sender = Guard.Caption(message.Get("from").Str("email")),
        sent_at = Guard.Caption(message.Str("created_at"))
    };

    private static DateTimeOffset? Date(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length > 80 || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date))
            throw new ToolProblem("invalid_date", "请使用 ISO 8601 日期或时间。");
        return date;
    }

    private static string DownloadPath(string? saved, string target)
    {
        if (string.IsNullOrWhiteSpace(saved))
            throw new ToolProblem("download_response", "下载没有返回可用的附件文件。");
        try
        {
            var absolute = Path.GetFullPath(saved, target);
            if (string.Equals(Path.GetDirectoryName(absolute), target,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                Guard.SafeName(Path.GetFileName(absolute)) &&
                (File.GetAttributes(absolute) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0)
                return absolute;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
        throw new ToolProblem("download_path", "下载结果未通过本机文件路径检查。");
    }

    [GeneratedRegex(@"<\s*(?:br\s*/?|/p|/div|/li)\s*>", RegexOptions.IgnoreCase, 500)]
    private static partial Regex HtmlLine();
    [GeneratedRegex(@"<!--.*?-->|<\s*(?<block>script|style|head|template)\b[^>]*>.*?<\s*/\k<block>\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 500)]
    private static partial Regex HtmlHidden();
    [GeneratedRegex(@"<[^>]{0,512}>", RegexOptions.None, 500)]
    private static partial Regex HtmlTag();
    [GeneratedRegex(@"(?im)^[ \t]*(?:(?<name>[^\r\n:：]{1,185}?\.(?:zip|rar|7z))[ \t]*(?:的[ \t]*)?)?(?:解压密码|压缩包密码|提取密码|archive password|password)[ \t]*[:：=][ \t]*(?<password>[^\r\n]{1,256})\r?$", RegexOptions.CultureInvariant, 500)]
    private static partial Regex PasswordLabel();
    [GeneratedRegex(@"(?i)(解压密码|压缩包密码|提取密码|archive password|password)\s*[:：=].*$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex InlineLabel();
    private static string ScrubLabels(string value) => InlineLabel().Replace(value, "$1：[已隐藏]");

    private static Dictionary<string, string[]> Labels(string? raw, string? format)
    {
        if (raw is null || raw.Length > 512_000) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var text = string.Equals(format, "HTML", StringComparison.OrdinalIgnoreCase)
                ? WebUtility.HtmlDecode(HtmlTag().Replace(HtmlLine().Replace(HtmlHidden().Replace(raw, ""), "\n"), ""))
                : raw;
            return PasswordLabel().Matches(text).Cast<Match>()
                .Select(m => (Name: m.Groups["name"].Value.Trim(), Pass: Unquote(m.Groups["password"].Value.Trim())))
                .Where(p => p.Pass.Length > 0 && !p.Pass.Any(char.IsControl))
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(p => p.Pass).Distinct(StringComparer.Ordinal).ToArray(),
                    StringComparer.OrdinalIgnoreCase);
        }
        catch (RegexMatchTimeoutException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    private static string Unquote(string value) => value.Length >= 2 && ((value[0], value[^1]) is
        ('\'', '\'') or ('"', '"') or ('“', '”') or ('‘', '’') || (value[0] == '`' && value[^1] == '`'))
        ? value[1..^1] : value;

    private static async Task RunWorker(WorkOrder order, CancellationToken cancellationToken)
    {
        var executable = Environment.ProcessPath ?? throw new ToolProblem("worker_launch", "无法定位附件解析程序。");
        var start = MailCli.Child(executable, order.Directory);
        start.StandardInputEncoding = new UTF8Encoding(false);
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(MailService).Assembly.Location);
        start.ArgumentList.Add("--attachment-worker");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        try
        {
            var exit = await MailCli.RunBounded(start, deadline.Token, JsonSerializer.Serialize(order, Wire.Json));
            if (exit != 0) throw new ToolProblem("worker_error", "部分附件未处理完成，已保留可读结果。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new ToolProblem("worker_timeout", "附件解析达到时间上限，已保留可读结果。"); }
        catch (System.ComponentModel.Win32Exception)
        { throw new ToolProblem("worker_launch", "无法启动附件解析程序。"); }
        catch (IOException) { throw new ToolProblem("worker_error", "附件解析进程已退出，已保留可读结果。"); }
    }

    private void Expire()
    {
        unlock.Expire();
        var now = DateTimeOffset.UtcNow;
        foreach (var item in sessions)
            if (item.Value.Expires <= now && sessions.TryRemove(item.Key, out var expired))
                Guard.DeleteTree(expired.Directory);
    }

    private static void SweepAbandoned(string state)
    {
        foreach (var dir in Directory.EnumerateDirectories(state, "instance-*"))
        {
            var info = new DirectoryInfo(dir);
            var parts = info.Name.Split('-');
            if (parts.Length != 3 || !int.TryParse(parts[1], out var pid) || pid <= 0 ||
                !Guid.TryParseExact(parts[2], "N", out _) || info.LastWriteTimeUtc > DateTime.UtcNow.AddMinutes(-15) ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            try { using var active = Process.GetProcessById(pid); if (!active.HasExited) continue; }
            catch (ArgumentException) { }
            Guard.DeleteTree(dir);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await cleanup.DisposeAsync();
        await unlock.DisposeAsync();
        Guard.DeleteTree(instance);
        inspectGate.Dispose();
    }
}
