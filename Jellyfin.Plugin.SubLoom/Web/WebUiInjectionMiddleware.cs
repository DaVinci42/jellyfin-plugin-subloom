using System.Text;
using Jellyfin.Plugin.SubLoom.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SubLoom.Web;

public sealed class SubLoomWebUiStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<WebUiInjectionMiddleware>();
            next(app);
        };
    }
}

public sealed class WebUiInjectionMiddleware
{
    internal const string ScriptMarker = "data-subloom-ui";

    private readonly RequestDelegate _next;

    public WebUiInjectionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is { EnableWebUiIntegration: false } || !IsIndexHtmlRequest(context.Request))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        context.Request.Headers.Remove("Accept-Encoding");
        context.Request.Headers.Remove("If-None-Match");
        context.Request.Headers.Remove("If-Modified-Since");

        var originalBody = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await _next(context).ConfigureAwait(false);
            buffer.Position = 0;

            var isHtml = context.Response.StatusCode == StatusCodes.Status200OK &&
                         context.Response.ContentType is not null &&
                         context.Response.ContentType.Contains("text/html", StringComparison.OrdinalIgnoreCase);

            if (!isHtml)
            {
                await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
                return;
            }

            using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            var html = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            var scriptPath = ResolveScriptPath(context.Request);
            var injected = InjectScriptTag(html, scriptPath);
            var outputBytes = Encoding.UTF8.GetBytes(injected);

            context.Response.Headers.Remove("Content-Length");
            context.Response.ContentLength = outputBytes.Length;
            await originalBody.WriteAsync(outputBytes, context.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    internal static bool IsIndexHtmlRequest(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method))
        {
            return false;
        }

        var path = request.Path.Value ?? string.Empty;
        return path.Equals("/", StringComparison.Ordinal) ||
               path.Equals("/index.html", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/web", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("/web/", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ResolveScriptPath(HttpRequest request)
    {
        var pathBase = request.PathBase.HasValue ? request.PathBase.Value!.TrimEnd('/') : string.Empty;
        return $"{pathBase}/SubLoom/client.js";
    }

    public static string InjectScriptTag(string html, string scriptSrc)
    {
        if (string.IsNullOrEmpty(html) || html.Contains(ScriptMarker, StringComparison.Ordinal))
        {
            return html;
        }

        var tag = $"<script defer src=\"{scriptSrc}\" {ScriptMarker}=\"1\"></script>";
        var idx = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return idx >= 0
            ? html.Insert(idx, tag)
            : html + tag;
    }
}
