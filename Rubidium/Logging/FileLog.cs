using Serilog.Core;

namespace Rubidium.Logging;

/// <summary>
/// The log file, for the few places that must write to it or flush it outside the normal logging pipeline: a host
/// that failed to build (so no host owns the file) and a crashing process. Keeps Serilog inside this module.
/// </summary>
public sealed class FileLog(Logger logger) : IDisposable
{
    public void Fatal(Exception? ex, string message) => logger.Fatal(ex, message);

    /// <summary>Flushes the last lines and closes the file. Safe to call more than once.</summary>
    public void Dispose() => logger.Dispose();
}
