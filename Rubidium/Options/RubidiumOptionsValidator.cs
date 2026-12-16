using Microsoft.Extensions.Options;

namespace Rubidium.Options;

/// <summary>Fails startup with every configuration problem listed, not just the first one.</summary>
public sealed class RubidiumOptionsValidator(RubidiumConfigParser parser) : IValidateOptions<RubidiumOptions>
{
    public ValidateOptionsResult Validate(string? name, RubidiumOptions options)
    {
        var errors = parser.Parse(options).Errors;
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
