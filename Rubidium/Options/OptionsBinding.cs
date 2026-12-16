using Microsoft.Extensions.Options;

namespace Rubidium.Options;

/// <summary>
/// Binds configuration strictly (<c>ErrorOnUnknownConfiguration = true</c>) and translates type-conversion or
/// unknown-property errors from <see cref="ConfigurationBinder"/> into <see cref="OptionsValidationException"/>, so they
/// are reported with the other configuration errors and Rubidium exits with 13 (invalid configuration), not 1064.
/// </summary>
public static class OptionsBinding
{
    public static void Bind(IConfiguration configuration, object instance)
    {
        try
        {
            configuration.Bind(instance, binder => binder.ErrorOnUnknownConfiguration = true);
        }
        catch (InvalidOperationException ex)
        {
            throw new OptionsValidationException((configuration as IConfigurationSection)?.Path ?? "", instance.GetType(),
                [$"{ex.Message} {ex.InnerException?.Message}".TrimEnd()]);
        }
    }
}
