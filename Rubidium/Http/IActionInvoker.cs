namespace Rubidium.Http;

public interface IActionInvoker
{
    Task<InvocationResult> InvokeAsync(Uri url, TimeSpan timeout, CancellationToken stopping);
}
