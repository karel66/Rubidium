namespace Rubidium.Hosting;

public interface IServiceFailure
{
    int ExitCode { get; }

    void SetExitCode(int exitCode);

    void StopService(int exitCode);
}
