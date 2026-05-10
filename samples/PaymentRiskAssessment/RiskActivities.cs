using System;
using System.Linq;
using System.Threading.Tasks;
using VibeWorkflow.PetriNet;
using VibeWorkflow.WorkflowNet;

namespace PaymentRiskAssessment;

// ── Phase 1: Four parallel risk checks ───────────────────────────────────────
//
// These activities execute concurrently (AND-split / fork). Each sets only the
// token keys it owns so the merged token at the join carries all four signals.

public class FraudDetectionActivity : Activity
{
    private readonly IFraudDetectionService _service;

    public FraudDetectionActivity(IFraudDetectionService service)
    {
        _service = service;
        Id = "fraud-detection";
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var txnId      = incomingToken.Data["transactionId"].ToString()!;
        var userId     = incomingToken.Data["userId"].ToString()!;
        var amount     = Convert.ToDecimal(incomingToken.Data["amount"]);
        var merchantId = incomingToken.Data["merchantId"].ToString()!;

        Log(context, $"Calling fraud-detection API — txn: {txnId}, user: {userId}, amount: ${amount:F2}");

        var result = await _service.CheckAsync(txnId, userId, amount, merchantId);

        var flags = result.Flags.Length > 0 ? string.Join(", ", result.Flags) : "none";
        Log(context, $"Score: {result.Score}/100   flags: [{flags}]");

        var output = CopyData(incomingToken);
        output.SetValue("fraudScore", result.Score);
        output.SetValue("fraudFlags", result.Flags);
        return output;
    }
}

public class BehavioralAnalyticsActivity : Activity
{
    private readonly IBehavioralAnalyticsService _service;

    public BehavioralAnalyticsActivity(IBehavioralAnalyticsService service)
    {
        _service = service;
        Id = "behavioral-analytics";
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var userId   = incomingToken.Data["userId"].ToString()!;
        var deviceId = incomingToken.Data["deviceId"].ToString()!;
        var ip       = incomingToken.Data["ipAddress"].ToString()!;
        var amount   = Convert.ToDecimal(incomingToken.Data["amount"]);

        Log(context, $"Calling behavioral-analytics API — user: {userId}, device: {deviceId}");

        var result = await _service.AnalyzeAsync(userId, deviceId, ip, amount);

        var flags = result.Flags.Length > 0 ? string.Join(", ", result.Flags) : "none";
        Log(context, $"Anomaly score: {result.AnomalyScore}/100   flags: [{flags}]");

        var output = CopyData(incomingToken);
        output.SetValue("anomalyScore", result.AnomalyScore);
        output.SetValue("anomalyFlags", result.Flags);
        return output;
    }
}

public class DeviceFingerprintActivity : Activity
{
    private readonly IDeviceFingerprintService _service;

    public DeviceFingerprintActivity(IDeviceFingerprintService service)
    {
        _service = service;
        Id = "device-fingerprint";
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var deviceId = incomingToken.Data["deviceId"].ToString()!;
        var userId   = incomingToken.Data["userId"].ToString()!;

        Log(context, $"Calling device-fingerprint API — device: {deviceId}");

        var result = await _service.CheckAsync(deviceId, userId);

        Log(context, $"Trust level: {result.TrustLevel}   device risk score: {result.RiskScore}/100");

        var output = CopyData(incomingToken);
        output.SetValue("deviceTrust",     result.TrustLevel);
        output.SetValue("deviceRiskScore", result.RiskScore);
        return output;
    }
}

public class GeolocationActivity : Activity
{
    private readonly IGeolocationService _service;

    public GeolocationActivity(IGeolocationService service)
    {
        _service = service;
        Id = "geolocation";
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var ip     = incomingToken.Data["ipAddress"].ToString()!;
        var userId = incomingToken.Data["userId"].ToString()!;

        Log(context, $"Calling geolocation API — IP: {ip}");

        var result = await _service.CheckAsync(ip, userId);

        var velocityNote = result.VelocityFlag
            ? "  VELOCITY FLAG: prior transaction in different country <3 h ago"
            : "";
        Log(context, $"Location risk: {result.RiskLevel} ({result.Country})   score: {result.RiskScore}/100{velocityNote}");

        var output = CopyData(incomingToken);
        output.SetValue("locationRisk",      result.RiskLevel);
        output.SetValue("locationRiskScore", result.RiskScore);
        output.SetValue("velocityFlag",      result.VelocityFlag);
        output.SetValue("geoCountry",        result.Country);
        return output;
    }
}

// ── Phase 2: Aggregate all risk signals into one composite score ──────────────

public class AggregateRiskScoreActivity : Activity
{
    public AggregateRiskScoreActivity() { Id = "aggregate-risk"; }

    // Weighted composite: fraud 40%, behavioral 30%, device 20%, location 10%
    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var fraudScore    = GetInt(incomingToken, "fraudScore");
        var anomalyScore  = GetInt(incomingToken, "anomalyScore");
        var deviceScore   = GetInt(incomingToken, "deviceRiskScore");
        var locationScore = GetInt(incomingToken, "locationRiskScore");

        var composite = (int)Math.Round(
            fraudScore    * 0.40 +
            anomalyScore  * 0.30 +
            deviceScore   * 0.20 +
            locationScore * 0.10);

        var level = composite > 70 ? "High" : composite > 40 ? "Medium" : "Low";

        var fraudFlags   = GetFlags(incomingToken, "fraudFlags");
        var anomalyFlags = GetFlags(incomingToken, "anomalyFlags");
        var velocityFlag = incomingToken.Data.TryGetValue("velocityFlag", out var vf) && vf is true;
        var allFlags     = fraudFlags.Concat(anomalyFlags)
                           .Concat(velocityFlag ? ["velocity-anomaly"] : [])
                           .ToArray();

        var summary = $"fraud={fraudScore} behavioral={anomalyScore} device={deviceScore} location={locationScore}";
        Log(context, $"Composite risk score: {composite}/100  [{summary}]");
        Log(context, $"Risk level: {level.ToUpper()} — routing to {level.ToUpper()} RISK path");

        if (allFlags.Length > 0)
            Log(context, $"Active risk flags: {string.Join(", ", allFlags)}");

        var output = CopyData(incomingToken);
        output.SetValue("compositeRiskScore", composite);
        output.SetValue("riskLevel",          level);
        output.SetValue("allRiskFlags",        allFlags);
        return Task.FromResult(output);
    }

    private static int GetInt(IToken token, string key) =>
        token.Data.TryGetValue(key, out var v) && v is int i ? i : 0;

    private static string[] GetFlags(IToken token, string key) =>
        token.Data.TryGetValue(key, out var v) && v is string[] arr ? arr : [];
}
