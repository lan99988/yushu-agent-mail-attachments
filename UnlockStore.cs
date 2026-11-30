using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AgentMailAttachments;

internal sealed class UnlockStore : IAsyncDisposable
{
    private sealed class Ticket(string messageId, string attachmentId, string archivePath)
    {
        public string MessageId { get; } = messageId;
        public string AttachmentId { get; } = attachmentId;
        public string ArchivePath { get; } = archivePath;
        public DateTimeOffset Expires { get; } = DateTimeOffset.UtcNow.AddMinutes(5);
        public string? Password { get; set; }
    }

    private readonly ConcurrentDictionary<string, Ticket> tickets = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim initialization = new(1, 1);
    private WebApplication? app;
    private string? address;
    private const string Prefix = "/unlock/";

    public async Task<(string Id, string Url)> Create(string messageId, string attachmentId, string archivePath, CancellationToken token)
    {
        Expire();
        if (tickets.Count >= 40) throw new ToolProblem("unlock_limit", "解压密码待输入项已达上限，请先处理已有项目。");
        await initialization.WaitAsync(token);
        try
        {
            if (app is null)
            {
                var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
                { Args = [], ContentRootPath = AppContext.BaseDirectory });
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(options =>
                {
                    options.Configure(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
                    options.Listen(System.Net.IPAddress.Loopback, 0);
                    options.AddServerHeader = false;
                    options.Limits.MaxRequestBodySize = 4096;
                });
                var candidate = builder.Build();
                candidate.MapMethods(Prefix + "{id}", ["GET", "POST"], Handle);
                try { await candidate.StartAsync(token); }
                catch { await candidate.DisposeAsync(); throw; }
                var bound = candidate.Urls.SingleOrDefault();
                if (!Uri.TryCreate(bound, UriKind.Absolute, out var loopback) ||
                    loopback.Scheme != "http" || loopback.Host != "127.0.0.1")
                {
                    await candidate.DisposeAsync();
                    throw new ToolProblem("unlock_unavailable", "无法安全启动本机密码输入页。");
                }
                address = bound;
                app = candidate;
            }
        }
        finally { initialization.Release(); }
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        tickets[id] = new Ticket(messageId, attachmentId, archivePath);
        return (id, address + Prefix + id);
    }

    public ManualPassword Take(string id, string messageId)
    {
        if (id.Length != 64 || !tickets.TryGetValue(id, out var ticket) || ticket.MessageId != messageId ||
            ticket.Expires < DateTimeOffset.UtcNow)
            throw new ToolProblem("unlock_expired", "解压密码页面已失效，请重新检查对应附件。");
        lock (ticket)
        {
            if (ticket.Password is null)
                throw new ToolProblem("password_pending", "请先在本机密码页面提交，再重试附件。");
            if (!tickets.TryRemove(id, out _))
                throw new ToolProblem("unlock_expired", "这个密码已使用，请重新检查对应附件。");
            var result = new ManualPassword(ticket.AttachmentId, ticket.ArchivePath, ticket.Password);
            ticket.Password = null;
            return result;
        }
    }

    public void Expire()
    {
        foreach (var item in tickets)
            if (item.Value.Expires < DateTimeOffset.UtcNow) tickets.TryRemove(item.Key, out _);
    }

    private IResult Handle(HttpContext context, string id)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var origin = context.Request.Headers.Origin.ToString();
        var browserSource = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (address is null || context.Request.Host.Value != new Uri(address).Authority ||
            (origin.Length > 0 && origin != address) || browserSource is "cross-site" or "same-site" ||
            context.Connection.RemoteIpAddress is not { } ip || !System.Net.IPAddress.IsLoopback(ip))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (id.Length != 64 || !tickets.TryGetValue(id, out var ticket) || ticket.Expires < DateTimeOffset.UtcNow)
            return Page("<p>密码页面已失效。请回到 Agent 重新检查附件。</p>", StatusCodes.Status410Gone);
        lock (ticket)
            if (ticket.Password is not null) return Page("<p>密码已收到。请回到 Agent 继续读取。</p>");
        if (HttpMethods.IsGet(context.Request.Method))
            return Page("""
                <form method="post">
                <label>压缩包密码 <input type="password" name="password" maxlength="256" autocomplete="off" required autofocus></label>
                <button type="submit">提交</button>
                </form>
                """);
        return new PasswordSubmitResult(ticket);
    }

    private sealed class PasswordSubmitResult(Ticket ticket) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            IResult reply;
            if (!context.Request.HasFormContentType)
                reply = Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            else
            {
                var form = await context.Request.ReadFormAsync(context.RequestAborted);
                var pass = form["password"];
                if (pass.Count != 1 || pass[0] is not { Length: > 0 and <= 256 } value ||
                    value.Any(char.IsControl))
                    reply = Page("<p>密码格式无效。请返回后重试。</p>", StatusCodes.Status400BadRequest);
                else
                {
                    lock (ticket) { ticket.Password ??= value; }
                    reply = Page("<p>密码已收到。请回到 Agent 继续读取。</p>");
                }
            }
            await reply.ExecuteAsync(context);
        }
    }

    private static IResult Page(string contents, int status = 200) => Results.Content(
        "<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\"><title>附件解压密码</title>" +
        "<main><h1>附件解压密码</h1>" + contents + "</main></html>", "text/html; charset=utf-8", statusCode: status);

    public async ValueTask DisposeAsync()
    {
        tickets.Clear();
        if (app is not null) await app.DisposeAsync();
        initialization.Dispose();
    }
}
