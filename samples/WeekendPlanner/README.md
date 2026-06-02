# Weekend Getaway Planner — Marcato Sample

The **orchestration / maximum-parallelism** sample: a short-lived workflow that fans out
independent API calls, waits for all of them, then routes on the aggregated result. There is no
human in the loop and nothing to persist — if a call fails you just re-run the whole thing — so
this sample leans on the *compute* primitives (`Fork` + `Decision`) rather than the messaging /
durability primitives that [ExpenseFlow](../ExpenseFlow) showcases.

It calls the free, **key-less [Open-Meteo](https://open-meteo.com) API** for real, so the parallel
fan-out does genuine overlapping network I/O — not a simulation.

## What it does

For each candidate city the workflow geocodes the name and pulls a 3-day forecast, blends the
average high temperature and rain probability into a desirability score, ranks the cities, and
recommends the trip — or suggests staying home if even the best option is poor.

```mermaid
flowchart TD
    Start([Start]) --> Fork{AND-split}

    Fork -->|branch| C1["🌤 FetchForecast: Lisbon\nLisbon.score, Lisbon.highC, …"]
    Fork -->|branch| C2["🌤 FetchForecast: Palermo\nPalermo.score, …"]
    Fork -->|branch| C3["🌤 FetchForecast: Athens\nAthens.score, …"]

    C1 --> Join{AND-join}
    C2 --> Join
    C3 --> Join

    Join --> Rank["📊 RankDestinations\n→ recommendedCity, recommendedScore"]
    Rank --> Decide{XOR-split\ngo-or-stay}

    Decide -->|recommendedScore ≥ 12| Go["✈️ RecommendTrip"]
    Decide -->|else| Stay["🏠 SuggestStayHome"]

    Go --> End([End])
    Stay --> End
```

The whole topology is the [`Build` method](WeekendPlannerWorkflow.cs) — a `Fork` whose branch count
is **data-driven** (one branch per candidate city), an and-join, and one `Decision`.

## Why a Petri net

- **Parallelism for free.** The engine fires all enabled transitions in one step
  (`Task.WhenAll`), so the per-city forecast calls overlap. Run it and watch the timestamps: the
  three `-> calling Open-Meteo` lines land within a few milliseconds of each other, and the whole
  scenario finishes in roughly *one* round-trip instead of three.
- **The join is automatic.** A hand-written state machine tracking "which forecasts are back yet"
  needs 2ⁿ intermediate states for n cities. Here the and-join just waits for all branches —
  add a city and nothing else changes.
- **Disjoint keys, clean merge.** Each branch writes only its own `"<city>.*"` token keys, so the
  and-join merges all forecasts into one token with no collisions.

## Running it

```bash
dotnet run --project samples/WeekendPlanner
```

Requires internet access (it calls Open-Meteo). The sample runs two shortlists:

- **Mediterranean** (Lisbon, Palermo, Athens) — warm in the northern summer → **GO**.
- **Patagonian** (Ushuaia, Bariloche, Punta Arenas) — deep in the southern winter → **STAY**.

Both decisions are computed from the live forecast, so the exact scores change day to day; the
branch each shortlist takes is stable across the seasons because the two hemispheres are always
opposite. (The city names are deliberately unambiguous — names like "Queenstown" geocode to the
wrong hemisphere.)
