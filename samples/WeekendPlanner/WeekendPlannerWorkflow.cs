using Marcato.WorkflowNet;

namespace WeekendPlanner;

/// <summary>
/// "Where should we go this weekend?" — the orchestration / max-parallelism showcase.
///
/// Unlike the human-workflow samples (ExpenseFlow), nothing here waits on a person and there is
/// nothing to make durable: the workflow is a short-lived orchestration of independent API calls.
/// If any call fails the whole thing can simply be re-run, so the interesting primitives are the
/// compute ones:
///
///   • <b>Fork</b> — fan out one real Open-Meteo forecast call per candidate city. The engine
///     fires all branches in the same step (maximal concurrent firing), so the HTTP round-trips
///     overlap instead of running back-to-back. Each branch writes only its own <c>"&lt;city&gt;.*"</c>
///     keys, so the and-join merges every forecast into one token with no collisions.
///   • <b>Decision</b> — once the forecasts are ranked, route on the front-runner's score: go on
///     the trip, or recommend staying home.
///
/// The branch count is data-driven: pass three cities and you get a three-way fork, pass five and
/// you get a five-way fork — with no change to the join logic. A hand-written state machine would
/// need 2^n "which forecasts are back yet" states for the same join.
/// </summary>
public static class WeekendPlannerWorkflow
{
    public const string WorkflowName = "weekend-getaway";

    /// <summary>A destination is worth the trip when its blended score clears this bar.</summary>
    public const double GoodWeatherThreshold = 12.0;

    /// <summary>
    /// Blended desirability: warmth is good, rain is bad. Tuned so a mild, dry city
    /// (~18 °C, 10 % rain) scores ~17 and a cold, wet one (~8 °C, 80 % rain) scores ~0.
    /// </summary>
    public static double Score(double avgHighC, int avgRainPct) => avgHighC - avgRainPct / 10.0;

    public static WorkflowNet Build(string[] candidateCities, OpenMeteoClient client) =>
        new ActivityWorkflowBuilder(WorkflowName)

            // Fan out: one real Open-Meteo call per candidate, all in flight at once.
            .Fork(gather =>
            {
                foreach (var city in candidateCities)
                    gather.Branch(b => b.Activity(new FetchForecastActivity(city, client)));
            })

            // Join point — every forecast is in. Rank them and pick a front-runner.
            .Activity(new RankDestinationsActivity(candidateCities))

            // Decide: is the best option actually worth the trip?
            .Decision("go-or-stay", d => d
                .Then(
                    data => (double)data["recommendedScore"] >= GoodWeatherThreshold,
                    go => go.Activity(new RecommendTripActivity()))
                .Else(
                    stay => stay.Activity(new SuggestStayHomeActivity())))

            .Build();
}
