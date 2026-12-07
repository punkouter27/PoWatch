using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PoWatch.Infrastructure.Persistence;

namespace PoWatch.Api.Hosting;

/// <summary>
/// Test-environment-only loopback HTTP server backed by <see cref="InMemoryStorageState.Blobs"/>.
/// Gives snapshot upload/read SAS links a real HTTP origin (with CORS) so E2E API and browser tests
/// exercise full PUT/GET snapshot flows without external containers or emulators.
/// </summary>
internal sealed class InMemoryBlobHost(InMemoryStorageState state) : IHostedService, IInMemoryBlobUriProvider, IAsyncDisposable, IDisposable
{
    private WebApplication? _app;

    public Uri BaseUri { get; private set; } = new("http://127.0.0.1/");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers.AccessControlAllowOrigin = "*";
            ctx.Response.Headers.AccessControlAllowMethods = "GET,PUT,HEAD,OPTIONS";
            ctx.Response.Headers.AccessControlAllowHeaders = "*";
            if (HttpMethods.IsOptions(ctx.Request.Method))
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return;
            }
            await next(ctx);
        });

        app.MapPut("/{**path}", async (string path, HttpRequest request, CancellationToken ct) =>
        {
            using var ms = new MemoryStream();
            await request.Body.CopyToAsync(ms, ct);
            state.Blobs[path] = ms.ToArray();
            return Results.StatusCode(StatusCodes.Status201Created);
        });

        app.MapGet("/{**path}", (string path, HttpResponse response) =>
        {
            if (!state.Blobs.TryGetValue(path, out var bytes))
                return Results.NotFound();
            response.Headers.ContentDisposition = "inline";
            return Results.File(bytes, "image/jpeg");
        });

        await app.StartAsync(cancellationToken);
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?
            .Addresses.FirstOrDefault()
            ?? throw new InvalidOperationException("In-memory blob host did not bind to an address.");

        BaseUri = new Uri(address.EndsWith('/') ? address : address + "/");
        _app = app;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _app, null) is { } app)
        {
            await app.StopAsync(cancellationToken);
            await app.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _app, null) is { } app)
        {
            await app.DisposeAsync();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _app, null) is { } app)
        {
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
