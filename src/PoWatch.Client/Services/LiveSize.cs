using Microsoft.JSInterop;

namespace PoWatch.Client.Services;

/// <summary>
/// How big Live's panels are. Small is the compact dashboard: tighter type and spacing, and the secondary
/// text (the note under a number, the rolling summary, the sparkline lettering) left out, so the numbers,
/// names and charts are what is on screen. Large is the page as designed. The header's size button
/// switches between them and this browser remembers which one it is on.
/// </summary>
public sealed class LiveSize(IJSRuntime js)
{
    public const string Key = "powatch:live-size";

    private const string Small = "small";
    private const string Large = "large";

    /// <summary>Small until this browser has chosen otherwise.</summary>
    public bool IsSmall { get; private set; } = true;

    public event Action? Changed;

    /// <summary>Live's compact rules; null for the full page.</summary>
    public string? CssClass => IsSmall ? "dash--sm" : null;

    /// <summary>Applies what this browser remembered; small when it never chose.</summary>
    public async Task LoadAsync() => IsSmall = await js.TryInvokeAsync<string>("localStorage.getItem", Key) != Large;

    public async Task ToggleAsync()
    {
        IsSmall = !IsSmall;
        Changed?.Invoke();
        await js.TryInvokeVoidAsync("localStorage.setItem", Key, IsSmall ? Small : Large);
    }

    /// <summary>Back to the default (small) for Settings' reset.</summary>
    public async Task ResetAsync()
    {
        if (IsSmall) return;
        IsSmall = true;
        Changed?.Invoke();
        await js.TryInvokeVoidAsync("localStorage.setItem", Key, Small);
    }
}
