using System.Buffers;
using System.ComponentModel;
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
    [GeneratedRegex(@"^msg_[a-zA-Z0-9_-]{1,240}\z", RegexOptions.CultureInvariant)]
    public static partial Regex MessageId();
    [GeneratedRegex(@"^att_[a-zA-Z0-9_-]{1,240}\z", RegexOptions.CultureInvariant)]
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
    public static string? Str(this JsonElement element, string name)
    {
        if (element.Get(name) is not { ValueKind: JsonValueKind.String } value) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { throw MailCli.InvalidResponse(); }
    }
    public static bool IsTrue(this JsonElement element, string name) => element.Get(name).ValueKind == JsonValueKind.True;
    public static IEnumerable<JsonElement> Items(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];
    public static long? Number(this JsonElement element, string name)
    {
        var v = element.Get(name);
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var numeric)) return numeric;
        return long.TryParse(element.Str(name), out var text) ? text : null;
    }
}

internal sealed class MailCli(string root)
{
    private const int ResponseLimit = 4 * 1024 * 1024;
    private const int BufferSize = 8192;
    private static readonly Encoding[] ResponseEncodings =
    [
        new UTF8Encoding(true, true), new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true)
    ];
    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };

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
            (ReadOnlyMemory<byte> Bytes, Encoding Encoding) response = default;
            var exit = await RunBounded(CliStart(args, workingDirectory ?? root), deadline.Token,
                readOutput: async (stream, token) => response = await ReadResponse(stream, token));
            return ParseResponse(response, exit);
        }
        catch (OperationCanceledException) when (!cancelled.IsCancellationRequested)
        { throw new ToolProblem("mail_timeout", "邮箱请求超时，请稍后重试。"); }
        catch (DecoderFallbackException) { throw InvalidResponse(); }
        catch (Win32Exception) { throw new ToolProblem("cli_missing", "无法启动 agently-cli。请用 doctor 检查当前安装。"); }
    }

    private ProcessStartInfo CliStart(IReadOnlyList<string> args, string directory)
    {
        var cli = Resolve();
        var start = Child(cli, directory);
        if (Path.GetExtension(cli).Equals(".js", StringComparison.OrdinalIgnoreCase))
        {
            var node = Environment.GetEnvironmentVariable("AGENTLY_NODE_PATH");
            start.FileName = node is { Length: > 0 } ? node : OperatingSystem.IsWindows() ? "node.exe" : "node";
            start.ArgumentList.Add(cli);
        }
        start.Environment["AGENTLY_WORKSPACE"] = Profile;
        if (OperatingSystem.IsWindows())
        {
            start.Environment.TryGetValue("NO_PROXY", out var inherited);
            var user = Environment.GetEnvironmentVariable("NO_PROXY", EnvironmentVariableTarget.User);
            var values = (inherited + "," + user)
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            start.Environment["NO_PROXY"] = string.Join(',', values);
        }
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private static async Task<(ReadOnlyMemory<byte> Bytes, Encoding Encoding)> ReadResponse(
        Stream stream, CancellationToken cancellationToken)
    {
        var output = new ArrayBufferWriter<byte>(BufferSize);
        var block = output.GetMemory(BufferSize)[..BufferSize];
        var read = await stream.ReadAtLeastAsync(block, 4, throwOnEndOfStream: false, cancellationToken);
        var bom = ResponseEncodings.FirstOrDefault(e => block.Span[..read].StartsWith(e.Preamble));
        var skip = bom?.Preamble.Length ?? 0;
        var encoding = bom ?? ResponseEncodings[0];
        var decoder = encoding.GetDecoder();
        // Retain the original bytes, but enforce the existing UTF-16 character budget while reading.
        var chars = new char[encoding.GetMaxCharCount(BufferSize)];
        var offset = skip;
        for (var length = 0; ; )
        {
            length += decoder.GetChars(block.Span[offset..read], chars, flush: read == 0);
            if (length > ResponseLimit) throw ResponseTooLarge();
            if (read == 0) return (output.WrittenMemory[skip..], encoding);
            output.Advance(read);
            block = output.GetMemory(BufferSize)[..BufferSize];
            read = await stream.ReadAsync(block, cancellationToken);
            offset = 0;
        }
    }

    private static JsonElement ParseResponse((ReadOnlyMemory<byte> Bytes, Encoding Encoding) response, int exit)
    {
        try
        {
            var root = response.Encoding.CodePage == Encoding.UTF8.CodePage
                ? JsonElement.Parse(response.Bytes.Span, StrictJson)
                : JsonElement.Parse(response.Encoding.GetString(response.Bytes.Span), StrictJson);
            var ok = root.Get("ok").ValueKind;
            if (root.ValueKind != JsonValueKind.Object || ok is not
                (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                throw ExitProblem(exit) ?? InvalidResponse();
            if (exit != 0 || ok == JsonValueKind.False)
                throw ExitProblem(exit, root.Get("error")) ?? new ToolProblem("mail_error",
                    "邮箱服务未完成此操作。请检查邮件是否仍存在，或用 doctor 检查连接。");
            var data = root.Get("data");
            return data.ValueKind switch
            {
                JsonValueKind.Object => data,
                JsonValueKind.Undefined => root,
                _ => throw InvalidResponse()
            };
        }
        catch (JsonException) { throw ExitProblem(exit) ?? InvalidResponse(); }
    }

    private static ToolProblem? ExitProblem(int exit, JsonElement error = default)
    {
        var type = error.Str("type") ?? "";
        var reason = error.Str("message") ?? "";
        var ignoreCase = StringComparison.OrdinalIgnoreCase;
        return exit switch
        {
            _ when exit == 3 || type.Contains("auth", ignoreCase) || reason.Contains("not logged in", ignoreCase)
                => new("auth_required", "此授权配置无法使用。请用相同 AGENTLY_WORKSPACE 运行 agently-cli auth login。"),
            _ when exit == 7 || type.Contains("rate", ignoreCase)
                => new("rate_limit", "邮箱服务限制了请求频率，请稍后重试。"),
            _ when exit == 4 || reason.Contains("EOF", ignoreCase) || reason.Contains("timeout", ignoreCase)
                => new("mail_network", "连接邮箱服务失败。请检查腾讯邮箱域名的网络连接和代理设置。"),
            _ => null
        };
    }

    internal static ToolProblem InvalidResponse() =>
        new("cli_response", "agently-cli 返回了无法识别的响应。请运行 doctor 检查授权和网络。");

    private static ToolProblem ResponseTooLarge() => new("response_limit", "工具响应超过允许的大小。");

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

    public static async Task<int> RunBounded(ProcessStartInfo start, CancellationToken cancellationToken,
        string? input = null, Func<Stream, CancellationToken, Task>? readOutput = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        start.RedirectStandardInput = true;
        using var process = Process.Start(start) ?? throw new Win32Exception("The process did not start.");
        using var stdout = process.StandardOutput;
        using var stderr = process.StandardError;
        var tasks = new[]
        {
            process.WaitForExitAsync(),
            SendInput(),
            ReadOutput(),
            stderr.BaseStream.CopyToAsync(Stream.Null, BufferSize, cancellationToken)
        };
        try
        {
            await foreach (var task in Task.WhenEach(tasks).WithCancellation(cancellationToken))
                await task;
            cancellationToken.ThrowIfCancellationRequested();
            return process.ExitCode;
        }
        finally
        {
            if (tasks.Any(task => !task.IsCompletedSuccessfully))
            {
                Stop(process);
                await Observe(tasks).WaitAsync(TimeSpan.FromSeconds(1))
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        async Task SendInput()
        {
            using var stdin = process.StandardInput;
            if (input is not null) await stdin.WriteLineAsync(input.AsMemory(), cancellationToken);
        }

        async Task ReadOutput() => await (readOutput?.Invoke(stdout.BaseStream, cancellationToken) ??
            stdout.BaseStream.CopyToAsync(Stream.Null, BufferSize, cancellationToken));

        static async Task Observe(Task[] tasks) =>
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
        catch (AggregateException) { }
    }
}
