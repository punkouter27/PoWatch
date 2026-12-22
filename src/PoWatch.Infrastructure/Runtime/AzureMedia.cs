using System.ClientModel;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenAI.Audio;
using PoWatch.Application.Contracts;
using PoWatch.Application.Options;

namespace PoWatch.Infrastructure.Runtime;

/// <summary>
/// The Azure deployments that make media: a voice for the daily briefing and an image model for the weekly
/// postcard. Each is off until its deployment is named; the callers keep what is made, so it is made once.
/// </summary>
public sealed class AzureMedia(
    IConfiguration configuration,
    HttpClient http,
    IAiUsageStore usage,
    TimeProvider time,
    ILogger<AzureMedia> logger) : ISpeechSynthesizer, IPostcardArtist
{
    private static readonly DefaultAzureCredential Credential = new();
    private readonly AzureOpenAiOptions _options = configuration.GetSection("AzureOpenAi").Get<AzureOpenAiOptions>() ?? new AzureOpenAiOptions();

    public bool Available => Ready(_options.ImageDeployment);

    public async Task<byte[]?> SpeakAsync(string text, CancellationToken cancellationToken)
    {
        if (!Ready(_options.SpeechDeployment)) return null;
        try
        {
            var audio = RecapAi.OpenAiClient(new Uri(new Uri(_options.Endpoint), "openai/v1/"),
                    string.IsNullOrWhiteSpace(_options.ApiKey) ? null : new ApiKeyCredential(_options.ApiKey))
                .GetAudioClient(_options.SpeechDeployment);
            var spoken = await audio.GenerateSpeechAsync(text, GeneratedSpeechVoice.Nova,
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

    public async Task<byte[]?> PaintAsync(string prompt, CancellationToken cancellationToken)
    {
        if (!Available) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri(new Uri(_options.Endpoint), $"openai/deployments/{Uri.EscapeDataString(_options.ImageDeployment)}/images/generations?api-version=2025-04-01-preview"));
            if (string.IsNullOrWhiteSpace(_options.ApiKey))
            {
                var token = await Credential.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), cancellationToken);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            }
            else
            {
                request.Headers.Add("api-key", _options.ApiKey);
            }

            using var body = new MemoryStream();
            using (var json = new Utf8JsonWriter(body))
            {
                json.WriteStartObject();
                json.WriteString("prompt", prompt);
                json.WriteNumber("n", 1);
                json.WriteString("size", "1024x1024");
                json.WriteString("output_format", "png");
                json.WriteEndObject();
            }
            request.Content = new StringContent(Encoding.UTF8.GetString(body.ToArray()), Encoding.UTF8, "application/json");

            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var reply = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
            var image = reply.RootElement.GetProperty("data")[0].GetProperty("b64_json").GetBytesFromBase64();
            await RecordAsync(_options.ImageDeployment, cancellationToken);
            return image;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Azure image generation did not answer.");
            return null;
        }
    }

    private bool Ready(string deployment) =>
        !string.IsNullOrWhiteSpace(deployment) && Uri.TryCreate(_options.Endpoint, UriKind.Absolute, out _);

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
