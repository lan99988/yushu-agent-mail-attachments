using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AgentMailAttachments;

internal sealed class UnlockStore : IAsyncDisposable
{
    private const string Prefix = "/unlock/";

    private sealed class Ticket(string messageId, string attachmentId, string[] trail, ArchivePassword[] prior)
    {
        public string MessageId { get; } = messageId;
        public string AttachmentId { get; } = attachmentId;
        public string Key { get; } = trail[^1];
        public ArchivePassword[] Ancestors { get; } = prior.Where(p => Array.IndexOf(trail, p.Key, 0, trail.Length - 1) >= 0).ToArray();
        public DateTimeOffset Expires { get; } = DateTimeOffset.UtcNow.AddMinutes(5);
        public string? Password { get; set; }
    }

    private readonly ConcurrentDictionary<string, Ticket> tickets = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim initialization = new(1, 1);
    private WebApplication? app;
    private Uri? address;

    public async Task<(string Id, string Url)> Create(string messageId, string attachmentId, string[] trail,
        ArchivePassword[] prior, CancellationToken token)
    {
        await initialization.WaitAsync(token);
        try
        {
            Expire();
            if (tickets.Count >= 40) throw new ToolProblem("unlock_limit", "解压密码待输入项已达上限，请先处理已有项目。");
            if (app is null) await Start(token);
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            tickets[id] = new Ticket(messageId, attachmentId, trail, prior);
            return (id, new Uri(address!, Prefix + id).AbsoluteUri);
        }
        finally { initialization.Release(); }
    }

    private async Task Start(CancellationToken token)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Configure(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            options.Listen(IPAddress.Loopback, 0);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 4096;
        });
        var candidate = builder.Build();
        candidate.MapMethods(Prefix + "{id}", ["GET", "POST"], Handle);
        try
        {
            await candidate.StartAsync(token);
            if (!Uri.TryCreate(candidate.Urls.SingleOrDefault(), UriKind.Absolute, out var bound) ||
                bound.Scheme != Uri.UriSchemeHttp || bound.Host != "127.0.0.1")
                throw new ToolProblem("unlock_unavailable", "无法安全启动本机密码输入页。");
            address = bound;
            app = candidate;
        }
        catch (Exception error)
        {
            await candidate.DisposeAsync();
            if (error is IOException or InvalidOperationException)
                throw new ToolProblem("unlock_unavailable", "无法安全启动本机密码输入页。");
            throw;
        }
    }

    public UnlockAttempt Pending(string id, string messageId)
    {
        if (id.Length != 64 || !tickets.TryGetValue(id, out var ticket) || ticket.MessageId != messageId)
            throw Expired();
        lock (ticket)
        {
            if (ticket.Expires <= DateTimeOffset.UtcNow || !tickets.ContainsKey(id)) throw Expired();
            if (ticket.Password is not { } password)
                throw new ToolProblem("password_pending", "请先在本机密码页面提交，再重试附件。");
            return new(ticket.AttachmentId, [.. ticket.Ancestors, new(ticket.Key, password)]);
        }
    }

    public void Consume(string id)
    {
        if (!tickets.TryRemove(id, out var ticket) || ticket.Expires <= DateTimeOffset.UtcNow) throw Expired();
        lock (ticket) ticket.Password = null;
    }

    private static ToolProblem Expired() => new("unlock_expired", "解压密码页面已失效，请重新检查对应附件。");

    public void Expire()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var item in tickets)
            if (item.Value.Expires <= now) tickets.TryRemove(item.Key, out _);
    }

    private async Task<IResult> Handle(HttpContext context, string id)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var origin = context.Request.Headers.Origin.ToString();
        var browserSource = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (address is null || context.Request.Host.Value != address.Authority ||
            (origin.Length > 0 && origin != address.GetLeftPart(UriPartial.Authority)) ||
            browserSource is "cross-site" or "same-site" ||
            context.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (id.Length != 64 || !tickets.TryGetValue(id, out var ticket) || ticket.Expires <= DateTimeOffset.UtcNow)
            return Gone();
        lock (ticket)
            if (ticket.Password is not null) return Received();
        if (HttpMethods.IsGet(context.Request.Method))
            return Page("""
                <form method="post">
                <label>压缩包密码 <input type="password" name="password" maxlength="256" autocomplete="off" required autofocus></label>
                <button type="submit">提交</button>
                </form>
                """);
        if (!context.Request.HasFormContentType)
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var pass = form["password"];
        if (pass.Count != 1 || pass[0] is not { Length: > 0 and <= 256 } value || value.Any(char.IsControl))
            return Page("<p>密码格式无效。请返回后重试。</p>", StatusCodes.Status400BadRequest);
        lock (ticket)
        {
            if (ticket.Expires <= DateTimeOffset.UtcNow || !tickets.ContainsKey(id)) return Gone();
            ticket.Password ??= value;
        }
        return Received();
    }

    private static IResult Gone() => Page("<p>密码页面已失效。请回到 Agent 重新检查附件。</p>", StatusCodes.Status410Gone);
    private static IResult Received() => Page("<p>密码已收到。请回到 Agent 继续读取。</p>");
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
