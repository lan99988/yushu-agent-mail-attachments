using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentMailAttachments;

internal sealed class ToolProblem(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal static partial class Guard
{
    [GeneratedRegex(@"^msg_[a-zA-Z0-9_-]{1,240}$", RegexOptions.CultureInvariant)]
    public static partial Regex MessageId();
    [GeneratedRegex(@"^att_[a-zA-Z0-9_-]{1,240}$", RegexOptions.CultureInvariant)]
    public static partial Regex AttachmentId();
    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Device();

    public static bool SafeName(string name) =>
        name.Length is > 0 and <= 200 && name is not "." and not ".." &&
        !name.EndsWith('.') && !name.EndsWith(' ') &&
        !name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) &&
        !Device().IsMatch(name.Split('.')[0].TrimEnd(' '));

    public static string Caption(string? value, int max = 240)
    {
        if (value is null) return "";
        return new string(value.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) !=
            System.Globalization.UnicodeCategory.Format).Take(max).ToArray());
    }

    public static void SecureDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Data directory is a link.");
    }

    public static void DeleteTree(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class JsonValue
{
    public static JsonElement Get(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) ? v : default;
    public static string? Str(this JsonElement element, string name) =>
        element.Get(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    public static bool IsTrue(this JsonElement element, string name) => element.Get(name).ValueKind == JsonValueKind.True;
    public static IEnumerable<JsonElement> Items(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray().ToArray() : [];
    public static long? Number(this JsonElement element, string name)
    {
        var v = element.Get(name);
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var numeric)) return numeric;
        return long.TryParse(element.Str(name), out var text) ? text : null;
    }
}

internal sealed class MailCli(string root)
{
    public string Profile { get; } = Environment.GetEnvironmentVariable("AGENTLY_WORKSPACE") is { Length: > 0 } profile
        ? profile : "agent-mail-attachments";

    public string Resolve()
    {
        var configured = Environment.GetEnvironmentVariable("AGENTLY_CLI_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (Path.IsPathFullyQualified(configured) && File.Exists(configured) &&
                (!OperatingSystem.IsWindows() || Path.GetExtension(configured).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                 Path.GetExtension(configured).Equals(".js", StringComparison.OrdinalIgnoreCase)))
                return configured;
            throw new ToolProblem("cli_missing", "AGENTLY_CLI_PATH 必须指向已安装的官方 CLI 可执行文件。");
        }
        var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        { System.Runtime.InteropServices.Architecture.X64 => "x64", System.Runtime.InteropServices.Architecture.Arm64 => "arm64", _ => "" };
        foreach (var dir in Paths())
        {
            var candidate = Path.Combine(dir, OperatingSystem.IsWindows() ? "agently-cli.exe" : "agently-cli");
            if (File.Exists(candidate)) return candidate;
            if (!OperatingSystem.IsWindows()) continue;
            candidate = Path.Combine(dir, "node_modules", "@tencent-qqmail", "agently-cli", "node_modules",
                "@tencent-qqmail", "agently-cli-win32-" + arch, "bin", "agently-cli.exe");
            if (File.Exists(candidate)) return candidate;
        }
        throw new ToolProblem("cli_missing", "未找到 agently-cli。请先安装官方 CLI，并使用安装脚本配置其路径。");
    }

    private static IEnumerable<string> Paths() => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(p => p.Trim('"')).Where(Path.IsPathFullyQualified);

    public async Task<JsonElement> Call(IReadOnlyList<string> args, CancellationToken cancelled, string? workingDirectory = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancelled);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            using var gate = await AcquireProfileLock(deadline.Token);
            var cli = Resolve();
            using var process = new Process();
            process.StartInfo = Child(cli, workingDirectory ?? root);
            if (Path.GetExtension(cli).Equals(".js", StringComparison.OrdinalIgnoreCase))
            {
                var configuredNode = Environment.GetEnvironmentVariable("AGENTLY_NODE_PATH");
                process.StartInfo.FileName = configuredNode is { Length: > 0 } ? configuredNode :
                    OperatingSystem.IsWindows() ? "node.exe" : "node";
                process.StartInfo.ArgumentList.Add(cli);
            }
            process.StartInfo.Environment["AGENTLY_WORKSPACE"] = Profile;
            if (OperatingSystem.IsWindows())
            {
                var inherited = process.StartInfo.Environment.TryGetValue("NO_PROXY", out var current) ? current : null;
                var user = Environment.GetEnvironmentVariable("NO_PROXY", EnvironmentVariableTarget.User);
                var values = (inherited + "," + user).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                process.StartInfo.Environment["NO_PROXY"] = string.Join(',', values);
            }
            foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
            try { process.Start(); }
            catch (System.ComponentModel.Win32Exception)
            { throw new ToolProblem("cli_missing", "无法启动 agently-cli。请用 doctor 检查当前安装。"); }
            using var kill = deadline.Token.Register(() => Stop(process));
            var stdout = ReadLimited(process.StandardOutput, 4 * 1024 * 1024, deadline.Token);
            var stderr = ReadLimited(process.StandardError, 8192, deadline.Token, truncate: true);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(deadline.Token));
            deadline.Token.ThrowIfCancellationRequested();
            JsonElement envelope;
            try
            {
                using var doc = JsonDocument.Parse(await stdout);
                envelope = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new ToolProblem("cli_response", "agently-cli 返回了无法识别的响应。请运行 doctor 检查授权和网络。");
            }
            if (process.ExitCode != 0 || envelope.Get("ok").ValueKind == JsonValueKind.False)
            {
                var type = envelope.Get("error").Str("type") ?? "";
                var reason = envelope.Get("error").Str("message") ?? "";
                if (process.ExitCode == 3 || type.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                    reason.Contains("not logged in", StringComparison.OrdinalIgnoreCase))
                    throw new ToolProblem("auth_required", "此授权配置无法使用。请用相同 AGENTLY_WORKSPACE 运行 agently-cli auth login。");
                if (process.ExitCode == 7 || type.Contains("rate", StringComparison.OrdinalIgnoreCase))
                    throw new ToolProblem("rate_limit", "邮箱服务限制了请求频率，请稍后重试。");
                if (process.ExitCode == 4 || reason.Contains("EOF", StringComparison.OrdinalIgnoreCase) ||
                    reason.Contains("timeout", StringComparison.OrdinalIgnoreCase))
                    throw new ToolProblem("mail_network", "连接邮箱服务失败。请检查腾讯邮箱域名的网络连接和代理设置。");
                throw new ToolProblem("mail_error", "邮箱服务未完成此操作。请检查邮件是否仍存在，或用 doctor 检查连接。");
            }
            var data = envelope.Get("data");
            return data.ValueKind == JsonValueKind.Undefined ? envelope : data;
        }
        catch (OperationCanceledException) when (!cancelled.IsCancellationRequested)
        { throw new ToolProblem("mail_timeout", "邮箱请求超时，请稍后重试。"); }
    }

    private async Task<FileStream> AcquireProfileLock(CancellationToken cancellationToken)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Profile)));
        var path = Path.Combine(root, "mail-" + key + ".lock");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await Task.Delay(100, cancellationToken); }
        }
    }

    public static ProcessStartInfo Child(string executable, string directory) => new()
    {
        FileName = executable,
        WorkingDirectory = directory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };

    public static async Task<string> ReadLimited(StreamReader stream, int max, CancellationToken cancellationToken, bool truncate = false)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        var overflow = false;
        int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
        {
            var keep = Math.Min(count, max - result.Length);
            result.Append(buffer, 0, keep);
            overflow |= keep < count;
        }
        if (overflow && !truncate) throw new ToolProblem("response_limit", "工具响应超过允许的大小。");
        return result.ToString();
    }

    public static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
