using Azure;
using Azure.Communication.Email;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using PoWatch.Application.Contracts;

namespace PoWatch.Infrastructure.Runtime;

/// <summary>
/// Azure Communication Services Email, off until <c>Email:Endpoint</c> and <c>Email:Sender</c> are set; signs
/// in with the app's Entra identity, so there is no secret to keep.
/// </summary>
public sealed class AzureEmailSender(IConfiguration configuration) : IEmailSender
{
    private readonly string? _endpoint = configuration["Email:Endpoint"];
    private readonly string? _sender = configuration["Email:Sender"];
    private EmailClient? _client;

    public bool Available => Uri.TryCreate(_endpoint, UriKind.Absolute, out _) && !string.IsNullOrWhiteSpace(_sender);

    public async Task SendAsync(string to, string subject, string plainText, byte[]? pngAttachment, CancellationToken cancellationToken)
    {
        if (!Available) throw new InvalidOperationException("Email is not configured.");
        _client ??= new EmailClient(new Uri(_endpoint!), new DefaultAzureCredential());
        var message = new EmailMessage(_sender!, to, new EmailContent(subject) { PlainText = plainText });
        if (pngAttachment is not null)
            message.Attachments.Add(new EmailAttachment("powatch-postcard.png", "image/png", BinaryData.FromBytes(pngAttachment)));
        await _client.SendAsync(WaitUntil.Started, message, cancellationToken);
    }
}
