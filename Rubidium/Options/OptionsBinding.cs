using Rubidium.Hosting;

namespace Rubidium.Options;

/// <summary>
/// Binds configuration strictly (<c>ErrorOnUnknownConfiguration = true</c>) and translates type-conversion or
/// unknown-property errors from <see cref="ConfigurationBinder"/> into <see cref="InvalidConfigurationException"/>,
/// so Rubidium exits with <see cref="ExitCodes.InvalidConfiguration"/> (13) instead of <see cref="ExitCodes.Error"/>.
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
            throw new InvalidConfigurationException(
                $"{ex.Message} {ex.InnerException?.Message}".TrimEnd(), ex);
        }
    }
}
