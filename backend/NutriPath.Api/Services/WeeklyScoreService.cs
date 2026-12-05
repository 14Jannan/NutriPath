using Microsoft.EntityFrameworkCore;
using NutriPath.Api.Data;
using NutriPath.Api.DTOs;
using NutriPath.Api.Models;
using NutriPath.Api.Services.Nutrition;
using static NutriPath.Api.Services.ScoringRules;

namespace NutriPath.Api.Services;

/// <summary>
/// Deterministic and explainable: every number traces back to a plain
/// formula (see ScoringRules) over real logged data. Identical logs always
/// produce identical scores — the AI explains this result, it never
/// produces it. Weights match the 25/20/20/15/10/10 split from Phase 0.
///
/// Rules "weekly-2026.12-v2": a nutrient that some logged items had no value for is never
/// treated as a known total. Its component is marked low-confidence; when fewer than half of
/// the week's items had a value it is left out and the remaining weights are renormalised.
/// With complete data the overall score is the same as the original formula.
/// </summary>
public class WeeklyScoreService : IWeeklyScoreService
{
    private const decimal SugarLimitGrams = 50;   // WHO guideline: ~10% of a 2000kcal diet
    private const decimal SodiumLimitMg = 2300;   // standard daily sodium ceiling

    // Used only when the user hasn't set goals yet, so the score still
    // means something instead of every target-based component reading 0.
    private const int DefaultCalories = 2000;
    private const int DefaultProtein = 90;
    private const int DefaultFiber = 28;

    /// <summary>Below this share of items with a value, a nutrient component is left out.</summary>
    public const double MinimumCoverage = 0.5;

    public const string GuidanceNote =
        "Targets and limits are general adult guidance, not medical or dietetic advice. " +
        "If you have a health condition, follow the plan from your doctor or dietitian.";

    private static readonly MealType[] MainMeals = { MealType.Breakfast, MealType.Lunch, MealType.Dinner };

    private readonly NutriPathDbContext _db;

    public WeeklyScoreService(NutriPathDbContext db)
    {
        _db = db;
    }

    private sealed record Nutrient(string Key, string Label, string CatalogKey, double Weight, Func<MealItem, decimal> Value);

    private static readonly Nutrient[] Nutrients =
    {
        new("calories", "Calories", NutrientCatalog.Calories, 0.25, i => i.CaloriesSnapshot),
        new("protein", "Protein", NutrientCatalog.Protein, 0.20, i => i.ProteinGramsSnapshot),
        new("fibre", "Fibre", NutrientCatalog.Fiber, 0.20, i => i.FiberGramsSnapshot),
        new("sugar", "Sugar", NutrientCatalog.Sugar, 0.15, i => i.SugarGramsSnapshot),
        new("sodium", "Sodium", NutrientCatalog.Sodium, 0.10, i => i.SodiumMilligramsSnapshot),
    };

    private const double ConsistencyWeight = 0.10;

    public async Task<WeeklyScoreResponse> GetCurrentWeekScoreAsync(Guid userId, DateOnly today)
    {
        var profile = await _db.UserProfiles.FirstOrDefaultAsync(p => p.UserId == userId);
        var targetCalories = profile is { TargetCalories: > 0 } ? profile.TargetCalories : DefaultCalories;
        var targetProtein = profile is { TargetProteinGrams: > 0 } ? profile.TargetProteinGrams : DefaultProtein;
        var targetFiber = profile is { TargetFiberGrams: > 0 } ? profile.TargetFiberGrams : DefaultFiber;

        var last7Days = Enumerable.Range(0, 7).Select(i => today.AddDays(-i)).Reverse().ToList();
        var startDate = last7Days.First();

        // One query for the whole week, grouped in memory by day — far
        // cheaper than 7 separate database round-trips.
        var items = await _db.MealItems
            .Include(i => i.Meal)
            .Where(i => i.Meal!.UserId == userId && i.Meal.Date >= startDate && i.Meal.Date <= today)
            .ToListAsync();

        static bool Unknown(MealItem i, string key) => MealSnapshot.Unknown(i).Contains(key);

        var days = last7Days.Select(date =>
        {
            var dayItems = items.Where(i => i.Meal!.Date == date).ToList();
            return new
            {
                Date = date,
                Items = dayItems,
                // A day counts when something with energy was logged, even if its value is unknown.
                HasData = dayItems.Any(i => i.CaloriesSnapshot > 0 || Unknown(i, NutrientCatalog.Calories)),
                // Out of Breakfast/Lunch/Dinner = 3. Snacks don't count,
                // so this can't exceed 3 and push consistency over 100.
                MainMealsLogged = dayItems
                    .Select(i => i.Meal!.MealType)
                    .Where(t => MainMeals.Contains(t))
                    .Distinct()
                    .Count(),
            };
        }).ToList();

        var daysWithData = days.Where(d => d.HasData).ToList();

        // Nothing logged all week scores 0 — an honest "no data", not a
        // misleadingly average default.
        if (daysWithData.Count == 0)
        {
            return new WeeklyScoreResponse(0, days.Select(_ => 0).ToList(), EmptyComponents(),
                Notes: [GuidanceNote]);
        }

        var weekItems = daysWithData.SelectMany(d => d.Items).ToList();
        var targetNote = profile is { TargetCalories: > 0 } ? "" : " (default — set your goals for a personal target)";
        var components = new List<ScoreComponent>();
        var notes = new List<string>();
        double weighted = 0, weightUsed = 0;

        foreach (var n in Nutrients)
        {
            // Nutrient averages cover only days with data, so a skipped day
            // doesn't read as a day of eating nothing; skipped days are
            // reflected in consistency instead.
            var average = daysWithData.Average(d => (double)d.Items.Sum(n.Value));
            var known = weekItems.Count(i => !Unknown(i, n.CatalogKey));
            var coverage = (double)known / weekItems.Count;
            var coveragePercent = (int)Math.Round(coverage * 100);

            var (score, note) = n.Key switch
            {
                "calories" => (ScoreCloseness(average, targetCalories, tolerance: 0.15),
                    $"Averaged {Math.Round(average)} kcal/day against a {targetCalories} kcal target{targetNote}"),
                "protein" => (ScoreAtLeast(average, targetProtein),
                    $"Averaged {Math.Round(average)}g/day against a {targetProtein}g target{targetNote}"),
                "fibre" => (ScoreAtLeast(average, targetFiber),
                    $"Averaged {Math.Round(average)}g/day against a {targetFiber}g target{targetNote}"),
                "sugar" => (ScorePenaltyAboveLimit(average, (double)SugarLimitGrams),
                    $"Averaged {Math.Round(average)}g/day, limit is {SugarLimitGrams}g"),
                _ => (ScorePenaltyAboveLimit(average, (double)SodiumLimitMg),
                    $"Averaged {Math.Round(average)}mg/day, limit is {SodiumLimitMg}mg"),
            };

            if (coverage < MinimumCoverage)
            {
                components.Add(new ScoreComponent(n.Key, n.Label, "Not enough data", 0,
                    $"Only {known} of {weekItems.Count} logged items listed {n.Label.ToLowerInvariant()}, so it isn't scored this week",
                    "neutral", LowConfidence: true, Excluded: true, Coverage: coveragePercent));
                notes.Add($"{n.Label} was left out of the score: most logged items had no value for it.");
                continue;
            }

            var lowConfidence = known < weekItems.Count;
            if (lowConfidence)
                note += $". {weekItems.Count - known} of {weekItems.Count} items had no value listed, so the real average is at least this";
            components.Add(Component(n.Key, n.Label, score, note) with { LowConfidence = lowConfidence, Coverage = coveragePercent });
            weighted += score * n.Weight;
            weightUsed += n.Weight;
        }

        var consistencyScore = (int)Math.Round(days.Average(d => d.MainMealsLogged / 3.0) * 100);
        components.Add(Component("consistency", "Consistency", consistencyScore,
            $"Logged all 3 main meals on {days.Count(d => d.MainMealsLogged == 3)} of 7 days"));

        // Weights are renormalised over the components that were scored, so leaving one out
        // neither drags the score down nor lifts it.
        var quality = weightUsed > 0 ? (int?)Math.Round(weighted / weightUsed) : null;
        var overall = (int)Math.Round((weighted + consistencyScore * ConsistencyWeight) / (weightUsed + ConsistencyWeight));
        var scoredKeys = Nutrients.Select(n => n.CatalogKey).ToArray();
        var completeness = (int)Math.Round(100.0 * weekItems.Count(i => !scoredKeys.Any(k => Unknown(i, k))) / weekItems.Count);
        if (completeness < 100)
            notes.Add($"{100 - completeness}% of logged items were missing a value the score uses; marked parts of the score are less certain.");
        notes.Add(GuidanceNote);

        var dailyScores = days.Select(d =>
        {
            if (!d.HasData) return 0;
            var dayCal = ScoreCloseness((double)d.Items.Sum(i => i.CaloriesSnapshot), targetCalories, 0.15);
            var dayProtein = ScoreAtLeast((double)d.Items.Sum(i => i.ProteinGramsSnapshot), targetProtein);
            var dayFiber = ScoreAtLeast((double)d.Items.Sum(i => i.FiberGramsSnapshot), targetFiber);
            return (int)Math.Round(dayCal * 0.4 + dayProtein * 0.3 + dayFiber * 0.3);
        }).ToList();

        return new WeeklyScoreResponse(overall, dailyScores, components,
            Quality: quality, Consistency: consistencyScore, Completeness: completeness, Notes: notes);
    }

    private static ScoreComponent Component(string key, string label, int score, string note) =>
        new(key, label, StatusFor(score), score, note, ToneFor(score));

    private static List<ScoreComponent> EmptyComponents() =>
        new (string Key, string Label)[]
        {
            ("calories", "Calories"), ("protein", "Protein"), ("fibre", "Fibre"),
            ("sugar", "Sugar"), ("sodium", "Sodium"), ("consistency", "Consistency"),
        }
        .Select(c => new ScoreComponent(c.Key, c.Label, "No data", 0, "Log some meals this week to see this score", "neutral"))
        .ToList();
}
