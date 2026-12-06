using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Diagnostics;

namespace DbAccessManager.Security;

public static class RequestPipelineExtensions
{
    private const string AntiforgeryLogCategory = "DbAccessManager.Antiforgery";

    /// <summary>
    /// Restricts StatusCodePages re-execution to GET/HEAD 404 responses on non-API, non-infrastructure routes.
    /// Prevents POST form submissions (including failed antiforgery 400 responses) from being re-executed
    /// into /not-found, where FormFeature throws InvalidOperationException on invalid antiforgery state.
    /// </summary>
    public static IApplicationBuilder UseStatusCodePagesGuard(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            await next();

            var statusCodeFeature = context.Features.Get<IStatusCodePagesFeature>();
            if (statusCodeFeature is not { Enabled: true }) return;

            var isGetOrHead = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
            var isApiOrInfra = context.Request.Path.StartsWithSegments("/api")
                || context.Request.Path.StartsWithSegments("/_blazor")
                || context.Request.Path.StartsWithSegments("/_framework")
                || context.Request.Path.StartsWithSegments("/health");

            if (!isGetOrHead || isApiOrInfra || context.Response.StatusCode != StatusCodes.Status404NotFound)
            {
                statusCodeFeature.Enabled = false;
            }
        });
    }

    /// <summary>
    /// Logs invalid antiforgery validation attempts with full request context and returns a safe response
    /// before downstream endpoints or Razor form binding inspect the form.
    /// </summary>
    public static IApplicationBuilder UseAntiforgeryFailureHandling(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            var afFeature = context.Features.Get<IAntiforgeryValidationFeature>();
            if (afFeature is not { IsValid: false })
            {
                await next();
                return;
            }

            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(AntiforgeryLogCategory);
            var fullPath = $"{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";
            var endpointName = context.GetEndpoint()?.DisplayName ?? "unknown";
            var userName = context.User.Identity?.Name ?? "anonymous";
            var remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var referer = context.Request.Headers.Referer.ToString();
            var contentType = context.Request.ContentType ?? "none";
            var hasAntiforgeryCookie = context.Request.Cookies.Keys.Any(k => k.StartsWith(".AspNetCore.Antiforgery", StringComparison.Ordinal));
            var reason = afFeature.Error?.Message ?? "Antiforgery validation failed.";

            logger.LogWarning(
                "Antiforgery validation failed for {Method} {Path} (Endpoint: {Endpoint}, User: {User}, RemoteIp: {RemoteIp}, Referer: {Referer}, ContentType: {ContentType}, HasAntiforgeryCookie: {HasCookie}, CorrelationId: {CorrelationId}): {Reason}",
                context.Request.Method,
                fullPath,
                endpointName,
                userName,
                remoteIp,
                string.IsNullOrEmpty(referer) ? "none" : referer,
                contentType,
                hasAntiforgeryCookie,
                context.TraceIdentifier,
                reason);

            if (context.Response.HasStarted) return;

            var accept = context.Request.Headers.Accept.ToString();
            var isHtmlRequest = accept.Contains("text/html", StringComparison.OrdinalIgnoreCase)
                || !accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);

            if (isHtmlRequest)
            {
                if (context.Request.Path.Equals("/Account/Login", StringComparison.OrdinalIgnoreCase))
                {
                    var returnUrl = context.Request.Query["ReturnUrl"].FirstOrDefault() ?? context.Request.Query["returnUrl"].FirstOrDefault();
                    var error = Uri.EscapeDataString("Your session security token expired or did not match. Please try signing in again.");
                    var target = $"{context.Request.PathBase}/Account/Login?error={error}";
                    if (!string.IsNullOrWhiteSpace(returnUrl))
                    {
                        target += $"&returnUrl={Uri.EscapeDataString(returnUrl)}";
                    }
                    RedirectSeeOther(context, target);
                    return;
                }

                if (context.Request.Path.Equals("/Account/Setup", StringComparison.OrdinalIgnoreCase))
                {
                    RedirectSeeOther(context, $"{context.Request.PathBase}/Account/Setup");
                    return;
                }

                if (context.Request.Path.Equals("/Account/Logout", StringComparison.OrdinalIgnoreCase) &&
                    context.User.Identity?.IsAuthenticated != true)
                {
                    RedirectSeeOther(context, "/Account/Login");
                    return;
                }
            }

            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            if (accept.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                await Results.Problem(
                    title: "Invalid or expired security token.",
                    detail: "Please refresh the page and try again.",
                    statusCode: StatusCodes.Status400BadRequest).ExecuteAsync(context);
            }
            else
            {
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync("Invalid or expired security token. Please refresh the page and try again.");
            }
        });
    }

    private static void RedirectSeeOther(HttpContext context, string location)
    {
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = location;
    }
}
