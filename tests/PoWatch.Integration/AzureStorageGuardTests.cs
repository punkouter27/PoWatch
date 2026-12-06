using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PoWatch.Application.Options;
using PoWatch.Infrastructure.Persistence;

namespace PoWatch.Integration;

/// <summary>
/// Positive guard tests ensuring Azurite and local storage emulator endpoints are always refused
/// at both startup options validation and storage client construction.
/// </summary>
public sealed class AzureStorageGuardTests(TestWebApplicationFactory factory)
    : IClassFixture<TestWebApplicationFactory>
{
    [Fact]
    public void Azurite_and_local_emulator_storage_strings_are_refused_while_real_azure_storage_is_accepted()
    {
        var validator = factory.Services.GetRequiredService<IValidateOptions<AzureStorageOptions>>();

        string[] forbiddenConnectionStrings =
        [
            "UseDevelopmentStorage=true",
            "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq==;TableEndpoint=http://127.0.0.1:10002/devstoreaccount1;",
            "TableEndpoint=http://azurite:10002/account;",
        ];

        foreach (var bad in forbiddenConnectionStrings)
        {
            var opts = new AzureStorageOptions { ConnectionString = bad };
            Assert.True(validator.Validate(Options.DefaultName, opts).Failed, $"Expected validator to refuse '{bad}'.");
            Assert.Throws<InvalidOperationException>(() => new AzureStorageClients(Options.Create(opts)));
        }

        string[] forbiddenServiceUris =
        [
            "http://127.0.0.1:10002/devstoreaccount1",
            "http://localhost:10002/devstoreaccount1",
            "http://azurite:10002/devstoreaccount1",
        ];

        foreach (var badUri in forbiddenServiceUris)
        {
            var opts = new AzureStorageOptions { ServiceUri = badUri };
            Assert.True(validator.Validate(Options.DefaultName, opts).Failed, $"Expected validator to refuse '{badUri}'.");
            Assert.Throws<InvalidOperationException>(() => new AzureStorageClients(Options.Create(opts)));
        }

        var realAzure = new AzureStorageOptions { ServiceUri = "https://powatchsa2.table.core.windows.net/" };
        Assert.True(validator.Validate(Options.DefaultName, realAzure).Succeeded);
    }
}
