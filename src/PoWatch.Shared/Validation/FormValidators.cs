using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Shared.Validation;

/// <summary>One field-level validation failure.</summary>
public sealed record FieldError(string PropertyName, string ErrorMessage);

/// <summary>Zero-reflection, AOT-safe validator shared by Blazor forms and minimal API endpoints.</summary>
public interface IFormValidator<in T>
{
    IReadOnlyList<FieldError> Validate(T value);
}

/// <summary>
/// The rules every PoWatch form shares with the endpoint it posts to: the browser shows them inline
/// next to the field (Client/Layout/FormValidator), and the API answers a request that
/// breaks them with a 400 ValidationProblem.
/// </summary>
public sealed class RuleDraftRequestValidator : IFormValidator<RuleDraftRequestDto>
{
    public IReadOnlyList<FieldError> Validate(RuleDraftRequestDto value)
    {
        ArgumentNullException.ThrowIfNull(value);
        List<FieldError>? errors = null;
        if (string.IsNullOrWhiteSpace(value.Text))
            (errors ??= []).Add(new(nameof(RuleDraftRequestDto.Text), "Describe the rule first, e.g. a dog at night."));
        else if (value.Text.Trim().Length > RuleDraftRequestDto.MaxLength)
            (errors ??= []).Add(new(nameof(RuleDraftRequestDto.Text), $"Keep it under {RuleDraftRequestDto.MaxLength} characters."));
        return errors ?? (IReadOnlyList<FieldError>)[];
    }
}

public sealed class WatchRuleInputValidator : IFormValidator<WatchRuleInputDto>
{
    public IReadOnlyList<FieldError> Validate(WatchRuleInputDto value)
    {
        ArgumentNullException.ThrowIfNull(value);
        List<FieldError>? errors = null;
        if (value.Class != WatchRuleInputDto.Any && (value.Class is null || !DetectorLabels.Coco.Contains(value.Class)))
            (errors ??= []).Add(new(nameof(WatchRuleInputDto.Class), "Pick what to watch for."));
        if (value.FromHour is < 0 or > 23)
            (errors ??= []).Add(new(nameof(WatchRuleInputDto.FromHour), "Use an hour from 0 to 23."));
        if (value.ToHour is < 0 or > 23)
            (errors ??= []).Add(new(nameof(WatchRuleInputDto.ToHour), "Use an hour from 0 to 23."));
        return errors ?? (IReadOnlyList<FieldError>)[];
    }
}
