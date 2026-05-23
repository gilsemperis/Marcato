using System;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Resume policy for a recovery point. When a failure inside the scope is rolled back, this
/// decides whether to resume the scope body (and after how long a delay) or escalate to the
/// enclosing scope.
///
/// Phase 2 shipped the retry <em>count</em> as a bare <c>maxRetries</c>; this type adds the policy
/// expressiveness — per-attempt backoff and a predicate that classifies a failure as retryable
/// (e.g. a transient error) or not (escalate immediately even with attempts remaining).
///
/// <para>Route-to-alternate-exit is deliberately not a policy here: it would reintroduce the
/// inline <c>.Body(…).OnError(…)</c> failure path the design rejected (the failure path is
/// implicit — compensate + rollback — not authored inline). Forward routing to an alternate path
/// on a non-error condition remains the job of reset-arc cancellation.</para>
/// </summary>
public sealed class RecoveryPolicy
{
    private readonly Func<int, TimeSpan>? _backoff;
    private readonly Func<WorkflowError, bool>? _isRetryable;

    private RecoveryPolicy(int maxAttempts, Func<int, TimeSpan>? backoff, Func<WorkflowError, bool>? isRetryable)
    {
        if (maxAttempts < 0)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "maxAttempts cannot be negative");
        MaxAttempts = maxAttempts;
        _backoff = backoff;
        _isRetryable = isRetryable;
    }

    /// <summary>Maximum rollback-and-resume attempts before the scope escalates.</summary>
    public int MaxAttempts { get; }

    /// <summary>
    /// Roll back, then escalate immediately — never resume. The default for a recovery point.
    /// </summary>
    public static readonly RecoveryPolicy EscalateImmediately = new(0, null, null);

    /// <summary>
    /// Resume up to <paramref name="maxAttempts"/> times. <paramref name="backoff"/> maps the
    /// 1-based attempt number to the delay to wait before that attempt (default: no delay).
    /// <paramref name="isRetryable"/> classifies a failure; returning false escalates immediately
    /// even with attempts remaining (default: every failure is retryable).
    /// </summary>
    public static RecoveryPolicy Retry(
        int maxAttempts,
        Func<int, TimeSpan>? backoff = null,
        Func<WorkflowError, bool>? isRetryable = null)
        => new(maxAttempts, backoff, isRetryable);

    /// <summary>Resume up to <paramref name="maxAttempts"/> times with a fixed delay before each attempt.</summary>
    public static RecoveryPolicy FixedDelay(int maxAttempts, TimeSpan delay)
        => new(maxAttempts, _ => delay, null);

    /// <summary>
    /// Resume up to <paramref name="maxAttempts"/> times with exponential backoff: the delay before
    /// attempt <c>n</c> is <paramref name="baseDelay"/> × 2^(n-1).
    /// </summary>
    public static RecoveryPolicy ExponentialBackoff(int maxAttempts, TimeSpan baseDelay)
        => new(maxAttempts, attempt => TimeSpan.FromTicks(baseDelay.Ticks * (1L << (attempt - 1))), null);

    /// <summary>True if a resume should be attempted for the given 1-based attempt number and failure.</summary>
    internal bool ShouldResume(int attemptNumber, WorkflowError error)
        => attemptNumber <= MaxAttempts && (_isRetryable?.Invoke(error) ?? true);

    /// <summary>Delay to wait before the given 1-based attempt (never negative; zero if none configured).</summary>
    internal TimeSpan BackoffFor(int attemptNumber)
    {
        var delay = _backoff?.Invoke(attemptNumber) ?? TimeSpan.Zero;
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }
}
