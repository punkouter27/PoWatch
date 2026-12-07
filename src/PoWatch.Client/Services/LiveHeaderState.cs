namespace PoWatch.Client.Services;

/// <summary>
/// Shares the Live page's session label and camera-start error with the top nav bar.
/// </summary>
public sealed class LiveHeaderState
{
    public bool IsLiveActive { get; private set; }
    public string WindowLabel { get; private set; } = string.Empty;
    public string? StartError { get; private set; }

    public event Action? Changed;

    public void Update(string windowLabel)
    {
        IsLiveActive = true;
        WindowLabel = windowLabel;
        Changed?.Invoke();
    }

    public void UpdateWindowLabel(string windowLabel)
    {
        if (!IsLiveActive || WindowLabel == windowLabel) return;
        WindowLabel = windowLabel;
        Changed?.Invoke();
    }

    public void SetStartError(string? error)
    {
        if (StartError == error) return;
        StartError = error;
        Changed?.Invoke();
    }

    public void Clear()
    {
        if (!IsLiveActive) return;
        IsLiveActive = false;
        WindowLabel = string.Empty;
        Changed?.Invoke();
    }
}
