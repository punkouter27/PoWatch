using Microsoft.Extensions.Options;
using PoWatch.Application.Options;
using PoWatch.Infrastructure.Runtime;

namespace PoWatch.Unit;

public sealed class DiagnosticsMaskingTests
{
    [Fact]
    public void MaskMiddle_HidesSensitiveMiddleCharacters_And_CaptureSnapshot_MasksAzureAndInMemoryStorage()
    {
        // MaskMiddle_HidesSensitiveMiddleCharacters
        {
            var masked = MaskingUtility.MaskMiddle("DEV-LOCAL-KEY-12345");

            Assert.Equal("DEV...345", masked);
            Assert.DoesNotContain("LOCAL-KEY", masked, StringComparison.OrdinalIgnoreCase);
        }
        // CaptureSnapshot_UsesMaskedValues_ForAzureTableStorage
        {
            var provider = new LocalDiagnosticsProvider(
                Options.Create(new AzureStorageOptions
                {
                    ServiceUri = "https://powatchsa2.table.core.windows.net/"
                }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalDiagnosticsProvider>.Instance);

            var snapshot = provider.CaptureSnapshot();

            Assert.Equal("Azure-Configured", snapshot.StorageConnectionStatus);
            Assert.Contains("...", snapshot.MaskedEndpoint);
            Assert.Contains("...", snapshot.MaskedApiKey);
            Assert.DoesNotContain("powatchsa2", snapshot.MaskedEndpoint, StringComparison.OrdinalIgnoreCase);
        }
        // CaptureSnapshot_UsesMaskedValues_ForInMemoryTestStorage
        {
            var provider = new LocalDiagnosticsProvider(
                Options.Create(new AzureStorageOptions
                {
                    UseInMemory = true
                }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalDiagnosticsProvider>.Instance);

            var snapshot = provider.CaptureSnapshot();

            Assert.Equal("InMemory-Test", snapshot.StorageConnectionStatus);
            Assert.Contains("...", snapshot.MaskedEndpoint);
            Assert.Contains("...", snapshot.MaskedApiKey);
        }
    }

}
