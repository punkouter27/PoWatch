using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using PoWatch.Api.Security;
using PoWatch.Application.Options;
using Serilog.Context;

namespace PoWatch.Api.Hosting;

/// <summary>The middleware Program.cs runs on every request, each piece in the order it is used there.</summary>
internal static class RequestPipeline
{
    /// <summary>Unhandled exceptions become a ProblemDetails 500; the detail only when ExposeDebugDetailsInUi is on.</summary>
    public static WebApplication UsePoWatchExceptionHandler(this WebApplication app)
    {
        app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
        {
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("GlobalException");
            var flags = context.RequestServices.GetRequiredService<IOptions<FeatureFlagsOptions>>();
            var exception = context.Features.Get<IExceptionHandlerPathFeature>()?.Error;
            if (exception is UnauthorizedAccessException)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            // A body the binder could not read (malformed JSON, wrong shape) is the caller's mistake, not ours: answer with
            // the binder's own status (400) rather than a 500, so a client knows retrying the same bytes will never help.
            if (exception is BadHttpRequestException bad)
            {
                logger.LogWarning("Unreadable request. Path={Path} TraceId={TraceId} Reason={Reason}", context.Request.Path, context.TraceIdentifier, bad.Message);
                context.Response.StatusCode = bad.StatusCode;
                await context.Response.WriteAsJsonAsync(
                    new ProblemDetails { Title = "The request could not be read.", Status = bad.StatusCode, Instance = context.Request.Path },
                    ApiJson.Default.ProblemDetails);
                return;
            }

            logger.LogError(exception, "Unhandled exception. Path={Path} TraceId={TraceId}", context.Request.Path, context.TraceIdentifier);

            var details = new ProblemDetails
            {
                Title = "An error occurred while processing the request.",
                Status = StatusCodes.Status500InternalServerError,
                Detail = flags.Value.ExposeDebugDetailsInUi
                    ? exception?.ToString()
                    : "An internal error occurred. See server logs for details.",
                Instance = context.Request.Path
            };
            details.Extensions["traceId"] = context.TraceIdentifier;

            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(details, ApiJson.Default.ProblemDetails);
        }));
        return app;
    }

    /// <summary>After authentication: every later log line, Serilog or ILogger scope, carries the caller's partition id.</summary>
    public static WebApplication UsePoWatchUserLogScope(this WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            var userId = CurrentUser.Id(ctx.User) ?? "anonymous";
            using (LogContext.PushProperty("UserId", userId))
            using (app.Logger.BeginScope(new Dictionary<string, object> { ["UserId"] = userId }))
            {
                await next(ctx);
            }
        });
        return app;
    }

    /// <summary>
    /// Cross-origin isolation unlocks SharedArrayBuffer, so the vision model's WASM backend runs
    /// multi-threaded on machines without WebGPU. "credentialless" (not require-corp) keeps the Hugging
    /// Face weights and SAS snapshot images loading without CORP headers on their side. App wwwroot/js
    /// and css files are not fingerprinted, so they revalidate on every request after a deployment.
    /// </summary>
    /// <summary>
    /// What the app may load. Scripts come only from this origin (the .NET runtime needs
    /// 'wasm-unsafe-eval'; the model runtimes start blob: workers). 'unsafe-inline' stays for scripts only
    /// because Blazor writes the importmap into index.html at build time, so its hash changes every build.
    /// Model weights come from Hugging Face's and Google's CDNs and snapshots from Azure Blob SAS URLs, so
    /// fetches and images may use any https origin; captions may ask the local Ollama server. Nothing
    /// may frame the app, and plugins, base-URL tricks and cross-site form posts are off. Outside
    /// Production, storage is Azurite over plain http (a random port under Testcontainers), so images and
    /// fetches may also use http there.
    /// </summary>
    internal static string ContentSecurityPolicy(bool production, bool allowLocalOllama = false)
    {
        var remote = production ? "https:" : "https: http:";
        var ollama = !production || allowLocalOllama ? " http://localhost:11434" : string.Empty;
        return "default-src 'self'; " +
            "script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval' blob:; " +
            "worker-src 'self' blob:; " +
            "style-src 'self' 'unsafe-inline'; " +
            $"img-src 'self' data: blob: {remote}; " +
            "media-src 'self' data: blob:; " +
            "font-src 'self' data:; " +
            $"connect-src 'self' {remote} data: blob:{ollama}; " +
            "object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
    }

    public static WebApplication UsePoWatchResponseHeaders(this WebApplication app)
    {
        var allowLocalOllama = bool.TryParse(app.Configuration["Ollama:AllowBrowserConnect"], out var allow) && allow;
        var csp = ContentSecurityPolicy(app.Environment.IsProduction(), allowLocalOllama);
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            headers["Cross-Origin-Embedder-Policy"] = "credentialless";
            // Share pages replace these with their own stricter set (ShareEndpoints.Harden).
            headers.ContentSecurityPolicy = csp;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers["Permissions-Policy"] = "camera=(self), microphone=(self), geolocation=(), payment=(), usb=()";

            if (context.Request.Path.StartsWithSegments("/js") || context.Request.Path.StartsWithSegments("/css"))
                context.Response.Headers["Cache-Control"] = "no-cache, must-revalidate";
            await next();
        });
        return app;
    }
}
