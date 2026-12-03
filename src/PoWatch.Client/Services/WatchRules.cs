using System.Text.Json;
using Microsoft.JSInterop;
using PoWatch.Shared.Services;

namespace PoWatch.Client.Services;

/// <summary>The user's watch rules, kept in this browser (they describe this camera, not the account).</summary>
public static class WatchRules
{
    public const string Any = WatchRule.Any;
    public const int Max = 8;
    private const string Key = "powatch:rules";

    public static async Task<List<WatchRule>> LoadAsync(IJSRuntime js)
    {
        try
        {
            var json = await js.TryInvokeAsync<string>("localStorage.getItem", Key);
            return string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize(json, PoWatchJsonContext.Default.ListWatchRule) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static Task SaveAsync(IJSRuntime js, List<WatchRule> rules) =>
        js.TryInvokeVoidAsync("localStorage.setItem", Key, JsonSerializer.Serialize(rules, PoWatchJsonContext.Default.ListWatchRule));
}
