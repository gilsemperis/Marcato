using System;
using System.Linq;
using System.Threading.Tasks;
using Marcato.PetriNet;
using Marcato.WorkflowNet;

namespace WeekendPlanner;

// ── Fork branches: one real forecast call per city ───────────────────────────
//
// These activities run concurrently (AND-split / fork). Each writes only the
// token keys it owns — "<city>.score", "<city>.highC", … — so the merged token
// at the and-join carries every city's forecast without one branch clobbering
// another (the engine merges parallel branches last-write-wins).

public sealed class FetchForecastActivity : Activity
{
    private readonly string _city;
    private readonly OpenMeteoClient _client;

    public FetchForecastActivity(string city, OpenMeteoClient client)
    {
        _city = city;
        _client = client;
        Id = $"forecast-{city.ToLowerInvariant().Replace(' ', '-')}";
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);

        Log(context, $"-> calling Open-Meteo for {_city} ...");
        try
        {
            var f = await _client.GetForecastAsync(_city);
            var score = WeekendPlannerWorkflow.Score(f.AvgHighC, f.AvgRainPct);

            result.SetValue($"{_city}.highC", f.AvgHighC);
            result.SetValue($"{_city}.rainPct", f.AvgRainPct);
            result.SetValue($"{_city}.score", score);
            result.SetValue($"{_city}.country", f.Country);
            result.SetValue($"{_city}.ok", true);

            Log(context, $"<- {_city}: {f.AvgHighC:F1}C high, {f.AvgRainPct}% rain -> score {score:F1}");
        }
        catch (Exception ex)
        {
            // A demo should survive a flaky network: record the miss and score it out of
            // contention rather than failing (and compensating) the whole workflow.
            result.SetValue($"{_city}.score", double.MinValue);
            result.SetValue($"{_city}.ok", false);
            Log(context, $"x  {_city}: forecast unavailable ({ex.GetType().Name}: {ex.Message})");
        }

        return result;
    }
}

// ── Join: rank the gathered forecasts and pick a front-runner ─────────────────

public sealed class RankDestinationsActivity : Activity
{
    private readonly string[] _cities;

    public RankDestinationsActivity(string[] cities)
    {
        _cities = cities;
        Id = "rank-destinations";
    }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);

        var ranked = _cities
            .Select(c => new
            {
                City = c,
                Ok = GetBool(incomingToken, $"{c}.ok"),
                Score = GetDouble(incomingToken, $"{c}.score", double.MinValue),
                HighC = GetDouble(incomingToken, $"{c}.highC", double.NaN),
                Rain = GetInt(incomingToken, $"{c}.rainPct", 0),
            })
            .OrderByDescending(x => x.Score)
            .ToList();

        Log(context, "Ranking (best first):");
        var rank = 1;
        foreach (var x in ranked)
        {
            Log(context, x.Ok
                ? $"   {rank}. {x.City,-12} score {x.Score,5:F1}  ({x.HighC:F1}C, {x.Rain}% rain)"
                : $"   {rank}. {x.City,-12} (no forecast)");
            rank++;
        }

        var best = ranked.First();
        result.SetValue("recommendedCity", best.City);
        result.SetValue("recommendedScore", best.Score);
        result.SetValue("recommendedHighC", best.HighC);
        result.SetValue("recommendedRain", best.Rain);
        return Task.FromResult(result);
    }

    private static double GetDouble(IToken t, string key, double fallback)
        => t.Data.TryGetValue(key, out var v) && v is double d ? d : fallback;

    private static int GetInt(IToken t, string key, int fallback)
        => t.Data.TryGetValue(key, out var v) && v is int i ? i : fallback;

    private static bool GetBool(IToken t, string key)
        => t.Data.TryGetValue(key, out var v) && v is true;
}

// ── Decision branches ─────────────────────────────────────────────────────────

public sealed class RecommendTripActivity : Activity
{
    public RecommendTripActivity() { Id = "recommend-trip"; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);
        var city = (string)incomingToken.Data["recommendedCity"];
        var highC = (double)incomingToken.Data["recommendedHighC"];
        var rain = (int)incomingToken.Data["recommendedRain"];

        Log(context, $"GO: pack your bags — this weekend is a winner for {city}!");
        Log(context, $"    Expect ~{highC:F0}C highs and a {rain}% chance of rain.");

        result.SetValue("decision", "go");
        return Task.FromResult(result);
    }
}

public sealed class SuggestStayHomeActivity : Activity
{
    public SuggestStayHomeActivity() { Id = "suggest-stay-home"; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);
        var city = (string)incomingToken.Data["recommendedCity"];
        var score = (double)incomingToken.Data["recommendedScore"];

        if (score <= double.MinValue / 2)
            Log(context, "STAY: no forecasts came back — sit tight and try again later.");
        else
            Log(context, $"STAY: even the best option ({city}) looks grim. Stay home this weekend.");

        result.SetValue("decision", "stay");
        return Task.FromResult(result);
    }
}
