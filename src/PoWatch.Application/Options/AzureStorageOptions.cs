using System.ComponentModel.DataAnnotations;

namespace PoWatch.Application.Options;

public sealed class AzureStorageOptions
{
    private static readonly string[] ForbiddenEmulatorMarkers =
    [
        "UseDevelopmentStorage",
        "devstoreaccount1",
        "azurite",
        "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq",
        "127.0.0.1:10000",
        "127.0.0.1:10001",
        "127.0.0.1:10002",
        "localhost:10000",
        "localhost:10001",
        "localhost:10002",
        "[::1]:10000",
        "[::1]:10001",
        "[::1]:10002",
    ];

    [NoStorageEmulator]
    public string ConnectionString { get; set; } = string.Empty;

    [NoStorageEmulator]
    public string ServiceUri { get; set; } = string.Empty;

    /// <summary>Returns true when a connection string or service URI points to Azurite or the local storage emulator.</summary>
    public static bool IsForbiddenEmulator(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && ForbiddenEmulatorMarkers.Any(marker => value.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>Rejects Azurite / local storage emulator endpoints; real Azure Storage is required locally and in Azure.</summary>
    public static void EnsureNotEmulator(string? connectionString, string? serviceUri)
    {
        if (IsForbiddenEmulator(connectionString) || IsForbiddenEmulator(serviceUri))
        {
            throw new InvalidOperationException(
                "Local storage emulators (Azurite / UseDevelopmentStorage) are forbidden. Configure real Azure Storage via AzureStorage:ServiceUri or AzureStorage:ConnectionString, or use AzureStorage:UseInMemory in the Test environment.");
        }
    }

    /// <summary>Test environment only: use in-memory stores instead of Azure Storage (never permitted in Development or Production).</summary>
    public bool UseInMemory { get; set; }

    // Azure table/container names must be 3 to 63 chars. These carry defaults, so
    // validation only trips when an operator overrides them to something invalid — fail-fast at boot.
    [Required, StringLength(63, MinimumLength = 3)]
    public string SessionsTable { get; set; } = "PoWatchSessions";

    [Required, StringLength(63, MinimumLength = 3)]
    public string TicksTable { get; set; } = "PoWatchTicks";

    [Required, StringLength(63, MinimumLength = 3)]
    public string SceneEventsTable { get; set; } = "PoWatchSceneEvents";

    [Required, StringLength(63, MinimumLength = 3)]
    public string IngestLedgerTable { get; set; } = "PoWatchIngestLedger";

    [Required, StringLength(63, MinimumLength = 3)]
    public string RollupsTable { get; set; } = "PoWatchRollups";

    [Required, StringLength(63, MinimumLength = 3)]
    public string RegularsTable { get; set; } = "PoWatchRegulars";

    /// <summary>Retention, weather place and weekly-email choices, one row per user.</summary>
    [Required, StringLength(63, MinimumLength = 3)]
    public string ProfilesTable { get; set; } = "PoWatchProfiles";

    /// <summary>Shared recap links, keyed by token.</summary>
    [Required, StringLength(63, MinimumLength = 3)]
    public string SharesTable { get; set; } = "PoWatchShares";

    /// <summary>Each session's ten-minute chapters and its finished story.</summary>
    [Required, StringLength(63, MinimumLength = 3)]
    public string StoriesTable { get; set; } = "PoWatchStories";

    /// <summary>
    /// Every table the app keeps: created at startup, and purged when a user deletes their data (shares
    /// are keyed by token, so the purge also deletes them by owner).
    /// </summary>
    public string[] AllTables() => [SessionsTable, TicksTable, SceneEventsTable, IngestLedgerTable, RollupsTable, RegularsTable, ProfilesTable, SharesTable, StoriesTable];

    /// <summary>Highlight snapshots, at {user}/{yyyyMMdd}/{id}.jpg.</summary>
    [Required, StringLength(63, MinimumLength = 3)]
    public string SnapshotsContainer { get; set; } = "snapshots";

    // Blob container holding the persisted Data Protection keyring (BFF cookie encryption keys).
    [Required, StringLength(63, MinimumLength = 3)]
    public string DataProtectionKeysContainer { get; set; } = "dataprotection-keys";
}

/// <summary>Fails options validation at startup if AzureStorage points at Azurite or the local storage emulator.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class NoStorageEmulatorAttribute : ValidationAttribute
{
    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext) =>
        value is string text && AzureStorageOptions.IsForbiddenEmulator(text)
            ? new ValidationResult(
                $"{validationContext.MemberName} cannot use Azurite or local storage emulator endpoints. Configure real Azure Storage instead.")
            : ValidationResult.Success;
}
