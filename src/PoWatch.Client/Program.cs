using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using PoWatch.Client;
using PoWatch.Client.Services;
using PoWatch.Shared.Validation;
using Radzen;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

var apiBaseUrl = builder.Configuration["ApiBaseUrl"];
var sessionId = Guid.NewGuid().ToString("N");
builder.Services.AddScoped(_ =>
    new HttpClient(new CorrelationHandler(sessionId) { InnerHandler = new RetryHandler { InnerHandler = new HttpClientHandler() } })
    {
        BaseAddress = new Uri(string.IsNullOrWhiteSpace(apiBaseUrl)
            ? builder.HostEnvironment.BaseAddress
            : apiBaseUrl)
    });
builder.Services.AddScoped<PoWatchApiClient>();
builder.Services.AddSingleton(TimeProvider.System);
// One sensing session per browser tab; every page reads its state.
builder.Services.AddScoped<SensingSession>();
builder.Services.AddScoped<StatsFeed>();
builder.Services.AddScoped<DrawerState>();
builder.Services.AddScoped<LiveHeaderState>();
// Small or large Live panels: one choice per browser tab, switched from the header.
builder.Services.AddScoped<LiveSize>();
builder.Services.AddRadzenComponents();
// Form rules (PoWatch.Shared/Validation), registered by type and injected where a form needs them.
builder.Services.AddScoped<IFormValidator<PoWatch.Shared.Models.WatchRuleInputDto>, WatchRuleInputValidator>();
builder.Services.AddScoped<IFormValidator<PoWatch.Shared.Models.RuleDraftRequestDto>, RuleDraftRequestValidator>();

// BFF auth: server cookie holds the session; client derives state from /auth/me.
builder.Services.AddAuthorizationCore();
builder.Services.AddScoped<BffAuthenticationStateProvider>();
builder.Services.AddScoped<AuthenticationStateProvider>(sp => sp.GetRequiredService<BffAuthenticationStateProvider>());

await builder.Build().RunAsync();
