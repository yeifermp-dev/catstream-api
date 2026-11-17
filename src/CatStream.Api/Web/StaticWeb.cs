using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

namespace CatStream.Api;

public static class StaticWeb
{
    private static readonly Regex HashSegment = new(
        @"(?:^|[._-])[0-9a-fA-F]{8,}(?:[._-]|$)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static void UseCatStreamWeb(this WebApplication app, CatStreamSettings settings)
    {
        if (settings.WebRootMissing)
        {
            app.Logger.LogWarning("CATSTREAM_WEB_ROOT is set but the directory is missing; static files are disabled");
            return;
        }

        if (string.IsNullOrEmpty(settings.WebRoot))
        {
            return;
        }

        var provider = new PhysicalFileProvider(settings.WebRoot)
        {
            UsePollingFileWatcher = true,
        };
        app.Lifetime.ApplicationStopping.Register(provider.Dispose);

        var contentTypes = new FileExtensionContentTypeProvider();
        contentTypes.Mappings[".js"] = "text/javascript";
        contentTypes.Mappings[".mjs"] = "text/javascript";
        contentTypes.Mappings[".css"] = "text/css";
        contentTypes.Mappings[".html"] = "text/html";
        contentTypes.Mappings[".json"] = "application/json";
        contentTypes.Mappings[".wasm"] = "application/wasm";
        contentTypes.Mappings[".svg"] = "image/svg+xml";
        contentTypes.Mappings[".webp"] = "image/webp";
        contentTypes.Mappings[".woff"] = "font/woff";
        contentTypes.Mappings[".woff2"] = "font/woff2";

        var defaults = new DefaultFilesOptions
        {
            FileProvider = provider,
            RequestPath = PathString.Empty,
        };
        defaults.DefaultFileNames.Clear();
        defaults.DefaultFileNames.Add("index.html");

        app.Logger.LogInformation("static web root enabled");
        app.UseWhen(IsShellPath, branch =>
        {
            branch.UseDefaultFiles(defaults);
            branch.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = provider,
                RequestPath = PathString.Empty,
                ContentTypeProvider = contentTypes,
                OnPrepareResponse = context => ApplyCache(context.Context, context.File.Name),
            });
            branch.Use(async (context, next) =>
            {
                if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                {
                    await next();
                    return;
                }

                if (await TryServeRouteAsync(context, provider, contentTypes))
                {
                    return;
                }

                await next();
            });
        });
    }

    private static bool IsShellPath(HttpContext context)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api") || path.Equals("/health") || path.Equals("/health/"))
        {
            return false;
        }

        return true;
    }

    private static async Task<bool> TryServeRouteAsync(HttpContext context, IFileProvider provider, IContentTypeProvider contentTypes)
    {
        var relative = (context.Request.Path.Value ?? "/").Trim('/');
        if (relative.Contains('\\') || relative.Contains('\0'))
        {
            return false;
        }

        IFileInfo? file = null;
        if (relative.Length > 0 && !relative.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            var routeHtml = provider.GetFileInfo(relative + ".html");
            if (routeHtml.Exists && !routeHtml.IsDirectory)
            {
                file = routeHtml;
            }
        }

        if (file is null)
        {
            var index = provider.GetFileInfo("index.html");
            if (index.Exists && !index.IsDirectory)
            {
                file = index;
            }
        }

        if (file?.PhysicalPath is null)
        {
            return false;
        }

        if (!contentTypes.TryGetContentType(file.Name, out var contentType))
        {
            contentType = "text/html";
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = contentType;
        context.Response.ContentLength = file.Length;
        ApplyCache(context, file.Name);
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.SendFileAsync(file.PhysicalPath, context.RequestAborted);
        }

        return true;
    }

    private static void ApplyCache(HttpContext context, string fileName)
    {
        var cache = CacheControlFor(context.Request.Path.Value ?? "", fileName);
        if (cache is not null)
        {
            context.Response.Headers.CacheControl = cache;
        }
    }

    private static string? CacheControlFor(string requestPath, string fileName)
    {
        if (fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            return "no-cache";
        }

        var path = requestPath.Replace('\\', '/');
        if (path.Contains("/_expo/static/", StringComparison.Ordinal) || HashSegment.IsMatch(fileName))
        {
            return "public, max-age=31536000, immutable";
        }

        return null;
    }
}
