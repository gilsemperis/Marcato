using VibeWorkflow.WorkflowNet;

namespace PaymentRiskAssessment;

/// <summary>
/// Payment risk assessment workflow definition.
///
/// This is the entire concurrency and routing model in one place — no state
/// variables, no manual "which services have responded" tracking, no nested
/// callbacks. The Petri net engine handles all synchronization automatically.
///
/// Execution model (current engine fires one transition per step):
///   The fork branches execute sequentially within each engine step.
///   Replacing StepInstance with a concurrent variant that fires all enabled
///   transitions in parallel via Task.WhenAll would give true I/O concurrency
///   with no changes to this workflow definition.
/// </summary>
public class PaymentRiskWorkflow(
    IFraudDetectionService     fraudService,
    IBehavioralAnalyticsService analyticsService,
    IDeviceFingerprintService  fingerprintService,
    IGeolocationService        geoService,
    IMfaService                mfaService,
    IPaymentGateway            paymentGateway,
    INotificationService       notificationService,
    IRiskModelService          riskModelService)
{
    public WorkflowNet Build() =>
        new ActivityWorkflowBuilder("payment-risk-assessment")

            // ── Phase 1: Parallel risk assessment ──────────────────────────────
            // Fire all four checks. Each branch owns its output keys; the join
            // merges them into a single token for the aggregate step.
            .Fork(fork => fork
                .Branch(b => b.Activity(new FraudDetectionActivity(fraudService)))
                .Branch(b => b.Activity(new BehavioralAnalyticsActivity(analyticsService)))
                .Branch(b => b.Activity(new DeviceFingerprintActivity(fingerprintService)))
                .Branch(b => b.Activity(new GeolocationActivity(geoService)))
            )

            // ── Phase 2: Aggregate all risk signals ────────────────────────────
            .Activity(new AggregateRiskScoreActivity())

            // ── Phase 3: Route by composite risk level ─────────────────────────
            .Decision("risk-routing", d => d

                // HIGH RISK (> 70): require step-up MFA before executing
                .Then(
                    ctx => ctx.TryGetValue("riskLevel", out var r) && r as string == "High",
                    highRisk => highRisk

                        // Send MFA challenge (SMS / push / TOTP)
                        .Activity(new InitiateMfaChallengeActivity(mfaService))

                        // Poll until the user responds or we exhaust 3 attempts.
                        // A state machine equivalent needs one state per (attempt × status)
                        // combination: Pending×1, Pending×2, Pending×3, Approved, Denied —
                        // and transitions between each. Here it is one Repeat.
                        .Repeat("await-mfa", r => r
                            .While(
                                ctx => ctx.TryGetValue("mfaStatus",       out var s) && s as string == "Pending"
                                    && ctx.TryGetValue("mfaPollAttempts", out var a) && a is int n && n < 3,
                                body => body.Activity(new PollMfaResponseActivity(mfaService))
                            )
                        )

                        // Approved → execute; Denied or timed out → decline
                        .Decision("mfa-outcome", d2 => d2
                            .Then(
                                ctx => ctx.TryGetValue("mfaStatus", out var s) && s as string == "Approved",
                                approved => approved.Activity(new ExecuteTransactionActivity(paymentGateway))
                            )
                            .Else(declined => declined
                                .Activity(new DeclineTransactionActivity())
                            )
                        )
                )

                // MEDIUM RISK (40–70): approve but flag for async human review
                .Then(
                    ctx => ctx.TryGetValue("riskLevel", out var r) && r as string == "Medium",
                    mediumRisk => mediumRisk
                        .Activity(new ExecuteTransactionActivity(paymentGateway))
                        .Activity(new QueueAsyncReviewActivity())
                )

                // LOW RISK (≤ 40): fast path — straight to the gateway
                .Else(lowRisk => lowRisk
                    .Activity(new ExecuteTransactionActivity(paymentGateway))
                )
            )

            // ── Phase 4: Post-transaction housekeeping (parallel) ──────────────
            // Runs regardless of which path executed above.
            // The final fork receives the merged token carrying the outcome fields.
            .Fork(fork => fork
                .Branch(b => b.Activity(new UpdateRiskModelActivity(riskModelService)))
                .Branch(b => b.Activity(new SendNotificationActivity(notificationService)))
            )

            .Build();
}
