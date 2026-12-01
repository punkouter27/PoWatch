using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using PoWatch.Shared.Validation;

namespace PoWatch.Client.Layout;

/// <summary>
/// Wires a zero-reflection <see cref="IFormValidator{T}"/> into Blazor's
/// <see cref="EditContext"/> so inline field errors render automatically in
/// EditForm / RadzenTemplateForm without third-party validation libraries.
/// </summary>
public sealed class FormValidator<TModel> : ComponentBase, IDisposable where TModel : class
{
    private ValidationMessageStore? _messages;
    private EditContext? _subscribed;

    [CascadingParameter] private EditContext? CurrentEditContext { get; set; }

    [Parameter, EditorRequired] public IFormValidator<TModel> Validator { get; set; } = default!;

    protected override void OnInitialized()
    {
        if (CurrentEditContext is null)
            return;

        _subscribed = CurrentEditContext;
        _messages = new ValidationMessageStore(_subscribed);
        _subscribed.OnValidationRequested += OnValidationRequested;
        _subscribed.OnFieldChanged += OnFieldChanged;
    }

    private void OnValidationRequested(object? sender, ValidationRequestedEventArgs e)
    {
        if (_subscribed is null || _messages is null || _subscribed.Model is not TModel model)
            return;

        _messages.Clear();
        foreach (var failure in Validator.Validate(model))
            _messages.Add(_subscribed.Field(failure.PropertyName), failure.ErrorMessage);

        _subscribed.NotifyValidationStateChanged();
    }

    private void OnFieldChanged(object? sender, FieldChangedEventArgs e)
    {
        if (_subscribed is null || _messages is null || _subscribed.Model is not TModel model)
            return;

        _messages.Clear(e.FieldIdentifier);
        foreach (var failure in Validator.Validate(model))
        {
            if (string.Equals(failure.PropertyName, e.FieldIdentifier.FieldName, StringComparison.Ordinal))
                _messages.Add(e.FieldIdentifier, failure.ErrorMessage);
        }

        _subscribed.NotifyValidationStateChanged();
    }

    public void Dispose()
    {
        if (_subscribed is null)
            return;

        _subscribed.OnValidationRequested -= OnValidationRequested;
        _subscribed.OnFieldChanged -= OnFieldChanged;
    }
}
