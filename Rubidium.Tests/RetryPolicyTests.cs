using System.Net;
using Rubidium.Http;
using Rubidium.Scheduling;
using Rubidium.Tests.Support;

namespace Rubidium.Tests;

public class RetryPolicyTests
{
    private static readonly DateTimeOffset Now = Harness.Start;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly InvocationResult Failure = new(false, null, TimeSpan.Zero, "x");

    /// <summary>The latest next run that still leaves room for a retry: the wait, the timeout and the margin.</summary>
    private static readonly DateTimeOffset LastNextWithRoom = Now + TimeSpan.FromMinutes(1) + Timeout + TimeSpan.FromSeconds(5);

    [Fact]
    public void Success_is_not_retried() =>
        Assert.Null(RetryPolicy.RetryAt(new InvocationResult(true, HttpStatusCode.OK, TimeSpan.Zero, null), Now, null, Timeout));

    [Fact]
    public void A_timeout_is_not_retried() =>
        Assert.Null(RetryPolicy.RetryAt(Failure with { TimedOut = true }, Now, null, Timeout));

    [Fact]
    public void A_failure_without_a_next_run_is_retried() =>
        Assert.Equal(Now + TimeSpan.FromMinutes(1), RetryPolicy.RetryAt(Failure, Now, null, Timeout));

    [Fact]
    public void A_retry_leaving_exactly_the_margin_is_made() =>
        Assert.Equal(Now + TimeSpan.FromMinutes(1), RetryPolicy.RetryAt(Failure, Now, LastNextWithRoom, Timeout));

    [Fact]
    public void A_retry_leaving_less_than_the_margin_is_not_made() =>
        Assert.Null(RetryPolicy.RetryAt(Failure, Now, LastNextWithRoom - TimeSpan.FromTicks(1), Timeout));

    [Fact]
    public void An_unexpected_error_is_retried() =>
        Assert.Equal(Now + TimeSpan.FromMinutes(1), RetryPolicy.RetryAt(null, Now, null, Timeout));
}
