using Microsoft.AspNetCore.StaticFiles;

namespace FixPortal.Ci.Backend.Api.Hosting;

/// <summary>
/// Serves the published board from the web root, which only the container image fills. Without
/// those files every page is a 404 and the API is unaffected.
/// </summary>
internal static class BoardUi
{
    // Kept the same as nginx.conf.template in fixportal-ci-frontend, which serves this board when
    // it runs on its own. login.microsoftonline.com is where the browser redeems its sign-in.
    private const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; "
        + "connect-src 'self' https://login.microsoftonline.com; font-src 'self'; object-src 'none'; "
        + "base-uri 'none'; frame-ancestors 'none'";

    internal static void MapBoardUi(this WebApplication app)
    {
        var files = new StaticFileOptions { OnPrepareResponse = SetHeaders };
        _ = app.UseStaticFiles(files);

        // Skips paths that look like a file name, so a missing asset is a 404 and not a page.
        _ = app.MapFallbackToFile("index.html", files);
    }

    private static void SetHeaders(StaticFileResponseContext file)
    {
        var headers = file.Context.Response.Headers;

        // Only names under /assets carry a content hash. Everything else keeps its name across
        // releases, so the browser must ask each time.
        headers.CacheControl = file.Context.Request.Path.StartsWithSegments("/assets")
            ? "public, max-age=31536000, immutable"
            : "no-cache";
        headers["X-Robots-Tag"] = "noindex, nofollow";
        // The board sets inline styles, so style-src must allow them. Scripts stay 'self' only.
#pragma warning disable S7039
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
#pragma warning restore S7039
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
    }
}
