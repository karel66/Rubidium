using System.ServiceProcess;

namespace Rubidium.Hosting;

/// <summary>
/// Error exit code for failures after startup. The code has to be on the Windows service lifetime before the host
/// reports Stopped to the SCM, which happens inside the host's own stop; setting it afterwards is too late. So
/// components call this as soon as they hit the error, and Program returns <see cref="ExitCode"/> at the end.
/// </summary>
public sealed class ServiceFailure(IHostLifetime lifetime, IHostApplicationLifetime applicationLifetime) : IServiceFailure
{
    private int _exitCode;

    /// <summary>0, or the code of the first failure.</summary>
    public int ExitCode => Volatile.Read(ref _exitCode);

    /// <summary>Records <paramref name="exitCode"/> for the SCM and the process. The first non-zero failure wins.</summary>
    public void SetExitCode(int exitCode)
    {
        if (exitCode == ExitCodes.Success)
            return;
        Interlocked.CompareExchange(ref _exitCode, exitCode, ExitCodes.Success);
        if (lifetime is ServiceBase service)
            service.ExitCode = ExitCode;
    }

    /// <summary>Records <paramref name="exitCode"/> and stops the service gracefully.</summary>
    public void StopService(int exitCode)
    {
        SetExitCode(exitCode);
        applicationLifetime.StopApplication();
    }
}
