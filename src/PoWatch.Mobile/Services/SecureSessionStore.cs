namespace PoWatch.Mobile.Services;

public sealed class SecureSessionStore
{
    private const string BearerTokenKey = "powatch_bearer_token";
    private readonly ISecureStorage _storage = SecureStorage.Default;

    public async Task<string?> GetBearerTokenAsync()
        => await _storage.GetAsync(BearerTokenKey).ConfigureAwait(false);

    public async Task SetBearerTokenAsync(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            _storage.Remove(BearerTokenKey);
            return;
        }

        await _storage.SetAsync(BearerTokenKey, token.Trim()).ConfigureAwait(false);
    }
}
