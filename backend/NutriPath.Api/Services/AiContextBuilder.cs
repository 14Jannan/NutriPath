using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using NutriPath.Api.Data;
using NutriPath.Api.Models;

namespace NutriPath.Api.Services;

/// <summary>
/// The retrieval half of RAG. Gathers real, current, structured facts
/// about this specific user from the database — never invented, never
/// left for the AI to guess — and packages them as JSON the AI will be
/// instructed to treat as ground truth. Retrieval here is plain SQL, not
/// vector search: every fact is structured, numeric data.
/// </summary>
public class AiContextBuilder : IAiContextBuilder
{
    private readonly NutriPathDbContext _db;
    private readonly INutritionCalculationService _nutritionService;
    private readonly IWeeklyScoreService _weeklyScoreService;

    public AiContextBuilder(
        NutriPathDbContext db,
        INutritionCalculationService nutritionService,
        IWeeklyScoreService weeklyScoreService)
    {
        _db = db;
        _nutritionService = nutritionService;
        _weeklyScoreService = weeklyScoreService;
    }

    public Task<string> BuildContextAsync(Guid userId, string userQuestion, ClientClock clock) =>
        BuildContextAsync(userId, userQuestion, clock, ContextScope.All);

    /// <summary>
    /// The parts of the user's data in <paramref name="scope"/>, always fetched fresh. Parts outside
    /// the scope are neither queried nor sent. Allergies and dietary preferences are always included.
    /// Unknown values stay null (never dropped or turned into 0), so "unknown" is still visible.
    /// </summary>
    public async Task<string> BuildContextAsync(Guid userId, string userQuestion, ClientClock clock, ContextScope scope)
    {
        bool Has(ContextScope part) => (scope & part) != 0;
        var today = clock.Today;
        var profile = await _db.UserProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId);
        var allergies = profile?.Allergies ?? new List<string>();
        var context = new JsonObject();
        void Add(string name, object? value) => context[name] = JsonSerializer.SerializeToNode(value);

        // The user's own clock, so the AI knows the date, day and time
        // of day where they are (not the server's UTC).
        if (Has(ContextScope.Now))
            Add("now", new
            {
                date = today.ToString("dddd, d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture),
                dayOfWeek = today.DayOfWeek.ToString(),
                localTime = clock.LocalNow?.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown",
                partOfDay = clock.LocalNow is { } local ? PartOfDay(local.Hour) : "unknown",
                utcOffset = clock.LocalNow?.ToString("zzz") ?? "unknown",
            });

        // Which meals are already logged today, so "what should I eat now?"
        // can suggest the meal that's actually next.
        if (Has(ContextScope.MealsLoggedToday))
        {
            var mealsLoggedToday = await _db.Meals
                .Where(m => m.UserId == userId && m.Date == today && m.Items.Any())
                .Select(m => m.MealType)
                .ToListAsync();
            Add("mealsLoggedToday", mealsLoggedToday.Select(t => t.ToString()).OrderBy(t => t).ToList());
        }

        // The actual log for the last 7 days (today included), so the AI can
        // talk about what was eaten, not just the totals. Snapshots, like
        // every other total, so past days never change.
        var weekStart = today.AddDays(-6);
        if (Has(ContextScope.TodaysLog | ContextScope.Last7Days))
        {
            var from = Has(ContextScope.Last7Days) ? weekStart : today;
            var weekItems = await _db.MealItems
                .Where(i => i.Meal!.UserId == userId && i.Meal.Date >= from && i.Meal.Date <= today)
                .Select(i => new
                {
                    i.Meal!.Date,
                    i.Meal.MealType,
                    Food = i.NameSnapshot ?? (i.Food != null ? i.Food.Name : "Unknown"),
                    i.QuantityGrams,
                    i.QuantityUnit,
                    i.CaloriesSnapshot,
                    i.ProteinGramsSnapshot,
                    i.FiberGramsSnapshot,
                })
                .ToListAsync();

            if (Has(ContextScope.TodaysLog))
                Add("todaysLog", weekItems
                    .Where(i => i.Date == today)
                    .GroupBy(i => i.MealType)
                    .OrderBy(g => g.Key)
                    .Select(g => new
                    {
                        meal = g.Key.ToString(),
                        foods = g.Select(i => new
                        {
                            name = i.Food,
                            amount = Math.Round(i.QuantityGrams),
                            unit = i.QuantityUnit,
                            calories = Math.Round(i.CaloriesSnapshot),
                            proteinGrams = Math.Round(i.ProteinGramsSnapshot, 1),
                        }),
                    }));

            // Oldest first, one entry per day, including days with nothing logged.
            if (Has(ContextScope.Last7Days))
                Add("last7Days", Enumerable.Range(0, 7).Select(offset =>
                {
                    var date = weekStart.AddDays(offset);
                    var items = weekItems.Where(i => i.Date == date).ToList();
                    return new
                    {
                        date = date.ToString("ddd d MMM", System.Globalization.CultureInfo.InvariantCulture),
                        calories = Math.Round(items.Sum(i => i.CaloriesSnapshot)),
                        proteinGrams = Math.Round(items.Sum(i => i.ProteinGramsSnapshot), 1),
                        fiberGrams = Math.Round(items.Sum(i => i.FiberGramsSnapshot), 1),
                        mealsLogged = items.Select(i => i.MealType).Distinct().Order().Select(t => t.ToString()),
                        // The most-eaten foods that day, to make the summary concrete.
                        topFoods = items.GroupBy(i => i.Food)
                            .OrderByDescending(g => g.Sum(i => i.CaloriesSnapshot))
                            .Take(3)
                            .Select(g => g.Key),
                    };
                }));
        }

        if (Has(ContextScope.LoggingStreak))
        {
            // A year back is plenty for "best streak".
            var loggedDays = await _db.Meals
                .Where(m => m.UserId == userId && m.Date > today.AddDays(-366) && m.Date <= today && m.Items.Any())
                .Select(m => m.Date)
                .Distinct()
                .ToListAsync();
            var streak = LoggingStreak.Calculate(loggedDays, today);
            Add("loggingStreak", new
            {
                howToRead = "Consecutive days with at least one meal logged. If loggedToday is false, the " +
                            "streak is still alive but ends tonight unless something is logged today.",
                currentDays = streak.CurrentDays,
                bestDays = streak.BestDays,
                loggedToday = streak.LoggedToday,
            });
        }

        // Safety information: always sent, whatever the task.
        if (Has(ContextScope.Targets)) Add("userGoal", profile?.Goal.ToString() ?? "Not set");
        Add("allergies", allergies);
        Add("dietaryPreferences", profile?.DietaryPreferences ?? new List<string>());

        if (Has(ContextScope.Targets))
            Add("dailyTargets", new
            {
                calories = profile?.TargetCalories ?? 0,
                proteinGrams = profile?.TargetProteinGrams ?? 0,
                fiberGrams = profile?.TargetFiberGrams ?? 0,
            });

        // Current totals, straight from the database on every request, so an outdated number in
        // an earlier message never wins.
        decimal remainingCalories = 0;
        if (Has(ContextScope.TodaySoFar | ContextScope.MealCandidates))
        {
            var dailyTotals = await _nutritionService.GetDailyTotalsAsync(userId, today);
            remainingCalories = (profile?.TargetCalories ?? 0) - dailyTotals.Calories;
            if (Has(ContextScope.TodaySoFar))
                Add("todaySoFar", new
                {
                    caloriesEaten = dailyTotals.Calories,
                    caloriesRemaining = remainingCalories,
                    proteinGrams = dailyTotals.Protein,
                    fiberGrams = dailyTotals.Fiber,
                    // Pre-computed so the model quotes them instead of doing arithmetic.
                    proteinRemainingGrams = Math.Max(0, (profile?.TargetProteinGrams ?? 0) - dailyTotals.Protein),
                    fiberRemainingGrams = Math.Max(0, (profile?.TargetFiberGrams ?? 0) - dailyTotals.Fiber),
                    // Some logged foods don't report these nutrients, so today's figure for them is only
                    // the known part. Say so instead of presenting it as a complete total.
                    incompleteNutrients = dailyTotals.IncompleteNutrients ?? [],
                });
        }

        if (Has(ContextScope.WeeklyScore))
        {
            var weeklyScore = await _weeklyScoreService.GetCurrentWeekScoreAsync(userId, today);
            Add("weeklyScore", new
            {
                // Without this, the model has misread "Sugar: 100" as "too
                // much sugar" when it actually means no penalty at all.
                howToRead = "All scores are 0-100 where HIGHER IS BETTER. For Sugar and Sodium, 100 means " +
                            "the average stayed within the healthy limit; lower means it went over. For the " +
                            "others, 100 means the daily target was met. Consistency is the share of breakfast, " +
                            "lunch and dinner logged over the last 7 days. An overall score of 0 with every " +
                            "component 'No data' means nothing was logged this week. A component marked " +
                            "lowConfidence had items with no value for that nutrient (its average is a lower " +
                            "bound); one marked excluded had too little data and is not part of the overall.",
                overall = weeklyScore.Overall,
                quality = weeklyScore.Quality,
                consistency = weeklyScore.Consistency,
                completenessPercent = weeklyScore.Completeness,
                rulesVersion = weeklyScore.RulesVersion,
                components = weeklyScore.Components.Select(c => new { c.Label, c.Percent, c.Status, c.Note, c.LowConfidence, c.Excluded }),
            });
        }

        // Simple keyword-based retrieval: search the real Foods table for
        // words from the question, so the AI can reference actual catalog
        // items with real nutrition values instead of inventing a dish.
        if (Has(ContextScope.RelevantFoods))
        {
            var candidateFoods = await FindRelevantFoodsAsync(userId, userQuestion);
            Add("relevantFoodsFromDatabase", candidateFoods.Select(f => new
            {
                f.Name,
                f.Calories,
                f.ProteinGrams,
                f.FiberGrams,
                servingSizeGrams = f.ServingSizeGrams,
            }));
        }

        // Chosen by plain business rules (FindMealCandidatesAsync), not
        // by the AI: same remaining budget and allergies always give
        // the same list. The AI only picks among these and phrases it.
        if (Has(ContextScope.MealCandidates))
        {
            var mealCandidates = await FindMealCandidatesAsync(userId, remainingCalories, allergies);
            Add("mealSuggestionCandidates", mealCandidates.Select(f => new
            {
                f.Name,
                f.Calories,
                f.ProteinGrams,
                f.FiberGrams,
                servingSizeGrams = f.ServingSizeGrams,
            }));
        }

        return context.ToJsonString(CompactJson);
    }

    // Tamil and Sinhala food names stay readable (and cheaper in tokens) instead of \uXXXX escapes.
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
    };

    private static string PartOfDay(int hour) => hour switch
    {
        < 5 => "night",
        < 11 => "morning (breakfast time)",
        < 15 => "midday (lunch time)",
        < 18 => "afternoon (snack time)",
        < 22 => "evening (dinner time)",
        _ => "night",
    };

    private async Task<List<Food>> FindMealCandidatesAsync(Guid userId, decimal remainingCalories, List<string> allergies)
    {
        if (remainingCalories <= 0) return new List<Food>();

        // A food fits if one serving is within the remaining calorie budget.
        // Ranked by protein per calorie — a simple, explainable "better for
        // you" ordering. A wider page is fetched first because the allergy
        // filter below runs in memory.
        var candidates = await _db.Foods
            .Where(Food.VisibleTo(userId)) // never another user's private foods
            .Where(f => f.Calories > 0 && f.Calories <= remainingCalories)
            .OrderByDescending(f => f.ProteinGrams / f.Calories)
            .ThenBy(f => f.Name)
            .Take(50)
            .ToListAsync();

        // Checks the structured Allergens tags where a food has them, and
        // falls back to matching the name for untagged (e.g. USDA) foods —
        // a best effort, not a guarantee.
        return candidates
            .Where(f => !allergies.Any(a => MentionsAllergen(f, a)))
            .Take(5)
            .ToList();
    }

    // Uses the same synonym groups as packaged-food allergy checks ("Eggs" also finds "albumin",
    // "Dairy" also finds "whey" or "ghee") over the name, allergen tags and ingredient list.
    private static bool MentionsAllergen(Food food, string allergy) =>
        AllergenMatcher.Mentions(allergy, food.Name, food.Allergens, food.IngredientsText);

    private async Task<List<Food>> FindRelevantFoodsAsync(Guid userId, string question)
    {
        // Naive but useful keyword extraction: strip punctuation ("rice?"
        // -> "rice") and keep words longer than 3 characters to skip
        // "the", "and", "for", etc.
        var keywords = question
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim().Trim('?', '!', '.', ',', ';', ':', '"', '\''))
            .Where(w => w.Length > 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3);

        var results = new List<Food>();
        // ILIKE is PostgreSQL's; other providers (the in-memory test database) get the same
        // case-insensitive "contains" evaluated in memory.
        var postgres = _db.Database.IsNpgsql();
        foreach (var keyword in keywords)
        {
            var visible = _db.Foods.Where(Food.VisibleTo(userId));
            var matches = postgres
                ? await visible
                    .Where(f => EF.Functions.ILike(f.Name, SearchPatterns.Contains(keyword), SearchPatterns.EscapeCharacter))
                    .Take(3)
                    .ToListAsync()
                : (await visible.ToListAsync()).Where(f => f.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)).Take(3).ToList();
            results.AddRange(matches);
        }

        return results.DistinctBy(f => f.Id).Take(5).ToList();
    }
}
