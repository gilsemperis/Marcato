using System;
using System.Threading.Tasks;

namespace PaymentRiskAssessment;

// ── Risk level used to configure simulated service behaviour ────────────────

public enum RiskLevel { Low, Medium, High }

// ── Result types ─────────────────────────────────────────────────────────────

public record FraudResult(int Score, string[] Flags);
public record BehavioralResult(int AnomalyScore, string[] Flags);
public record DeviceResult(string TrustLevel, int RiskScore);
public record GeolocationResult(string RiskLevel, int RiskScore, bool VelocityFlag, string Country);
public record MfaChallenge(string ChallengeId, string Channel, string MaskedDestination);
public record PaymentResult(bool Approved, string AuthorizationCode, string Message);

// ── Service interfaces ────────────────────────────────────────────────────────

public interface IFraudDetectionService
{
    Task<FraudResult> CheckAsync(string transactionId, string userId, decimal amount, string merchantId);
}

public interface IBehavioralAnalyticsService
{
    Task<BehavioralResult> AnalyzeAsync(string userId, string deviceId, string ipAddress, decimal amount);
}

public interface IDeviceFingerprintService
{
    Task<DeviceResult> CheckAsync(string deviceId, string userId);
}

public interface IGeolocationService
{
    Task<GeolocationResult> CheckAsync(string ipAddress, string userId);
}

public interface IMfaService
{
    Task<MfaChallenge> InitiateChallengeAsync(string userId, string transactionId);
    // Returns "Pending", "Approved", or "Denied". pollAttempt is 1-based.
    Task<string> PollResponseAsync(string challengeId, int pollAttempt);
}

public interface IPaymentGateway
{
    Task<PaymentResult> ExecuteAsync(string transactionId, decimal amount, string merchantId);
}

public interface INotificationService
{
    Task SendAsync(string userId, string subject, string body);
}

public interface IRiskModelService
{
    Task UpdateAsync(string transactionId, int compositeScore, string outcome, bool stepUpUsed);
}

// ── Simulated implementations ─────────────────────────────────────────────────
//
// Each service adds a realistic-feeling delay and returns deterministic results
// based on the configured RiskLevel. In a real system each of these would be
// a separate microservice call.

public sealed class SimulatedFraudDetectionService(RiskLevel level) : IFraudDetectionService
{
    private static readonly (int Score, string[] Flags)[] _profiles =
    [
        (12, []),
        (55, ["high-value-for-merchant"]),
        (86, ["high-value-for-user", "cross-border-merchant", "unusual-hour"])
    ];

    public async Task<FraudResult> CheckAsync(
        string transactionId, string userId, decimal amount, string merchantId)
    {
        await Task.Delay(80);   // simulate network round-trip
        var (score, flags) = _profiles[(int)level];
        return new FraudResult(score, flags);
    }
}

public sealed class SimulatedBehavioralAnalyticsService(RiskLevel level) : IBehavioralAnalyticsService
{
    private static readonly (int Score, string[] Flags)[] _profiles =
    [
        (8, []),
        (48, ["amount-above-30-day-avg"]),
        (74, ["new-device", "off-hours", "amount-3x-avg"])
    ];

    public async Task<BehavioralResult> AnalyzeAsync(
        string userId, string deviceId, string ipAddress, decimal amount)
    {
        await Task.Delay(60);
        var (score, flags) = _profiles[(int)level];
        return new BehavioralResult(score, flags);
    }
}

public sealed class SimulatedDeviceFingerprintService(RiskLevel level) : IDeviceFingerprintService
{
    private static readonly (string Trust, int Score)[] _profiles =
    [
        ("Trusted",    5),
        ("Unknown",   45),
        ("Suspicious", 68)
    ];

    public async Task<DeviceResult> CheckAsync(string deviceId, string userId)
    {
        await Task.Delay(40);
        var (trust, score) = _profiles[(int)level];
        return new DeviceResult(trust, score);
    }
}

public sealed class SimulatedGeolocationService(RiskLevel level) : IGeolocationService
{
    private static readonly (string Risk, int Score, bool Velocity, string Country)[] _profiles =
    [
        ("Low",    10, false, "US"),
        ("Medium", 50, false, "US"),
        ("High",   80, true,  "RO")  // velocity flag: last txn in different country 3 h ago
    ];

    public async Task<GeolocationResult> CheckAsync(string ipAddress, string userId)
    {
        await Task.Delay(30);
        var (risk, score, velocity, country) = _profiles[(int)level];
        return new GeolocationResult(risk, score, velocity, country);
    }
}

public sealed class SimulatedMfaService(int approveOnAttempt = -1) : IMfaService
{
    // approveOnAttempt: 1-based poll number on which to approve (-1 = never approve)

    public async Task<MfaChallenge> InitiateChallengeAsync(string userId, string transactionId)
    {
        await Task.Delay(20);
        return new MfaChallenge(
            ChallengeId:      $"MFA-{Guid.NewGuid().ToString("N")[..8].ToUpper()}",
            Channel:          "SMS",
            MaskedDestination: "+1-555-***-7834");
    }

    public async Task<string> PollResponseAsync(string challengeId, int pollAttempt)
    {
        await Task.Delay(50);
        if (approveOnAttempt > 0 && pollAttempt >= approveOnAttempt)
            return "Approved";
        return "Pending";
    }
}

public sealed class SimulatedPaymentGateway : IPaymentGateway
{
    public async Task<PaymentResult> ExecuteAsync(
        string transactionId, decimal amount, string merchantId)
    {
        await Task.Delay(100);  // payment networks are slow
        var authCode = $"AUTH-{Guid.NewGuid().ToString("N")[..6].ToUpper()}";
        return new PaymentResult(true, authCode, "Approved");
    }
}

public sealed class SimulatedNotificationService : INotificationService
{
    public async Task SendAsync(string userId, string subject, string body)
    {
        await Task.Delay(15);
        // In production: push notification + email
    }
}

public sealed class SimulatedRiskModelService : IRiskModelService
{
    public async Task UpdateAsync(
        string transactionId, int compositeScore, string outcome, bool stepUpUsed)
    {
        await Task.Delay(20);
        // In production: feed result back into ML model for continuous improvement
    }
}
