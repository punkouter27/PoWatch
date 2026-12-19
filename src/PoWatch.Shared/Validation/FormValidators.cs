namespace PoWatch.Shared.Validation;

/// <summary>One field-level validation failure.</summary>
public sealed record FieldError(string PropertyName, string ErrorMessage);

/// <summary>Zero-reflection, AOT-safe validator for minimal API endpoints.</summary>
public interface IFormValidator<in T>
{
    IReadOnlyList<FieldError> Validate(T value);
}
