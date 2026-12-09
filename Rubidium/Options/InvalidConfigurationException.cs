namespace Rubidium.Options;

/// <summary>A setting in appsettings.json has a wrong value. Rubidium exits with <see cref="Hosting.ExitCodes.InvalidConfiguration"/>.</summary>
public sealed class InvalidConfigurationException(string message, Exception? innerException = null)
    : Exception(message, innerException);
