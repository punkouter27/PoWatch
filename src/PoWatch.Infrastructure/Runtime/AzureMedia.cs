using System.ClientModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenAI.Audio;
using PoWatch.Application.Contracts;
using PoWatch.Application.Options;

namespace PoWatch.Infrastructure.Runtime;

/// <summary>
/// The Azure deployment that synthesises speech for the daily briefing.
/// Off until <c>AzureOpenAi:SpeechDeployment</c> is named; callers cache what is made.
/// </summary>
public sealed class AzureMedia(
    IConfiguration configuration,
    IAiUsageStore usage,
    TimeProvider time,
    ILogger<AzureMedia> logger) : ISpeechSynthesizer
{
    private readonly AzureOpenAiOptions _options = configuration.GetSection("AzureOpenAi").Get<AzureOpenAiOptions>() ?? new AzureOpenAiOptions();

    public async Task<byte[]?> SpeakAsync(string text, CancellationToken cancellationToken, string? style = null)
    {
        if (string.IsNullOrWhiteSpace(_options.SpeechDeployment) || !Uri.TryCreate(_options.Endpoint, UriKind.Absolute, out _))
            return null;
        try
        {
            var audio = RecapAi.OpenAiClient(new Uri(new Uri(_options.Endpoint), "openai/v1/"),
                    string.IsNullOrWhiteSpace(_options.ApiKey) ? null : new ApiKeyCredential(_options.ApiKey))
                .GetAudioClient(_options.SpeechDeployment);
            var voice = VoiceFor(style);
            var spoken = await audio.GenerateSpeechAsync(text, voice,
                new SpeechGenerationOptions { ResponseFormat = GeneratedSpeechFormat.Mp3 }, cancellationToken);
            await RecordAsync(_options.SpeechDeployment, cancellationToken);
            return spoken.Value.ToArray();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Azure speech did not answer; the browser voice reads instead.");
            return null;
        }
    }

    private static GeneratedSpeechVoice VoiceFor(string? style) => PoWatch.Shared.Services.RecapStyles.Normalize(style) switch
    {
        PoWatch.Shared.Services.RecapStyles.Nature => GeneratedSpeechVoice.Onyx,
        PoWatch.Shared.Services.RecapStyles.Coach => GeneratedSpeechVoice.Shimmer,
        PoWatch.Shared.Services.RecapStyles.Concise => GeneratedSpeechVoice.Alloy,
        PoWatch.Shared.Services.RecapStyles.Noir => GeneratedSpeechVoice.Echo,
        PoWatch.Shared.Services.RecapStyles.Sports => GeneratedSpeechVoice.Fable,
        _ => GeneratedSpeechVoice.Nova,
    };

    private async Task RecordAsync(string model, CancellationToken cancellationToken)
    {
        try
        {
            await usage.AddAsync(new AiUsage(DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime), model, 1, 1, 0, 0), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AI usage could not be recorded for {Model}.", model);
        }
    }
}
