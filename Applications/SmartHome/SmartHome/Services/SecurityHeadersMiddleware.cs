namespace Atomic.SmartHome.Services;

public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    private const string StrictCsp =
        "default-src 'self'; " +
        "base-uri 'self'; " +
        "frame-ancestors 'self'; " +
        "form-action 'self'; " +
        "object-src 'none'; " +
        "script-src 'self'; " +
        "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
        "font-src 'self' https://fonts.gstatic.com; " +
        "img-src 'self' data: https://image.tmdb.org; " +
        "media-src 'self' blob:; " +
        "connect-src 'self'; " +
        "frame-src 'none'";

    public async Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var response = context.Response;

            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";

            if (IsHtml(response.ContentType))
            {
                response.Headers.ContentSecurityPolicy = StrictCsp;
                response.Headers.XFrameOptions = "SAMEORIGIN";
            }

            return Task.CompletedTask;
        });

        await next(context);
    }

    private static bool IsHtml(string? contentType)
    {
        var mediaType = contentType?.Split(';')[0];
        return string.Equals(mediaType?.Trim(), "text/html", StringComparison.OrdinalIgnoreCase);
    }
}
