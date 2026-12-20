using Microsoft.AspNetCore.Rewrite;
using Microsoft.Extensions.FileProviders;

namespace MediCare.Utilities;

internal static class ApplicationPaths
{
    private const string FrontendName = "MediCare-Frontend";
    private static string PublishedFrontend => Path.Combine(AppContext.BaseDirectory, FrontendName);

    public static string DefaultContentRoot()
    {
        var current = Directory.GetCurrentDirectory();
        var repository = StoragePaths.FindRepositoryRoot(current);
        if (repository == current)
            return repository;

        return File.Exists(Path.Combine(PublishedFrontend, "index.html")) &&
               !File.Exists(Path.Combine(current, "appsettings.json"))
            ? AppContext.BaseDirectory
            : current;
    }

    public static void UseFrontend(WebApplication app)
    {
        var repository = StoragePaths.FindRepositoryRoot(app.Environment.ContentRootPath) ??
                         StoragePaths.FindRepositoryRoot(AppContext.BaseDirectory);
        var root = File.Exists(Path.Combine(PublishedFrontend, "index.html"))
            ? PublishedFrontend
            : repository == null
                ? Path.Combine(app.Environment.ContentRootPath, FrontendName)
                : Path.Combine(repository, "frontend", FrontendName);

        if (!File.Exists(Path.Combine(root, "index.html")))
            return;

        var legacyPagesRoot = Path.Combine(root, "pages");
        var pages = Directory.Exists(legacyPagesRoot)
            ? Directory.EnumerateFiles(legacyPagesRoot, "*.html", SearchOption.AllDirectories)
                .ToDictionary(file => "/" + Path.GetFileName(file), file => PublicPath(root, file),
                    StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scripts = Directory.EnumerateFiles(Path.Combine(root, "js", "pages"), "*.js", SearchOption.AllDirectories)
            .ToDictionary(file => "/js/pages/" + Path.GetFileName(file), file => PublicPath(root, file),
                StringComparer.OrdinalIgnoreCase);
        scripts.Add("/js/core/config.js", "/js/config/config.js");
        scripts.Add("/js/core/utils.js", "/js/utils/utils.js");
        scripts.Add("/css/app.css", "/css/layouts/app.css");

        var aliases = new RewriteOptions().Add(context =>
        {
            var request = context.HttpContext.Request;
            if ((!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) ||
                request.Path.Value is not { } path)
                return;

            if (pages.TryGetValue(path, out var page))
            {
                request.Path = page;
                return;
            }

            if (scripts.TryGetValue(path, out var asset))
            {
                if (string.Equals(path, asset, StringComparison.OrdinalIgnoreCase))
                    return;

                // Modules resolve relative imports using the final response URL.
                context.HttpContext.Response.Redirect(
                    request.PathBase.Add(asset).ToUriComponent() + request.QueryString,
                    permanent: true, preserveMethod: true);
                context.Result = RuleResult.EndResponse;
            }
        });

        app.UseRewriter(aliases);
        var provider = new PhysicalFileProvider(root);
        app.Lifetime.ApplicationStopped.Register(provider.Dispose);
        app.UseFileServer(new FileServerOptions { FileProvider = provider, EnableDefaultFiles = true });
    }

    private static string PublicPath(string root, string file) =>
        "/" + Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
}
