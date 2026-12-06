namespace NutriPath.Api.Services;

public interface IAiContextBuilder
{
    Task<string> BuildContextAsync(Guid userId, string userQuestion, ClientClock clock);

    /// <summary>
    /// Only the parts of the user's data a task needs. Builders that don't support scoping return
    /// everything, which is always safe (just larger).
    /// </summary>
    Task<string> BuildContextAsync(Guid userId, string userQuestion, ClientClock clock, ContextScope scope) =>
        BuildContextAsync(userId, userQuestion, clock);
}

/// <summary>
/// Parts of the structured context. Allergies and dietary preferences are not optional: they are
/// sent for every task, because any answer may name a food.
/// </summary>
[Flags]
public enum ContextScope
{
    None = 0,
    /// <summary>The user's local date, day, time and part of day.</summary>
    Now = 1,
    /// <summary>Which meals are logged today.</summary>
    MealsLoggedToday = 2,
    /// <summary>Today's logged foods.</summary>
    TodaysLog = 4,
    /// <summary>One compact row per day for the last 7 days.</summary>
    Last7Days = 8,
    LoggingStreak = 16,
    /// <summary>Goal and daily targets.</summary>
    Targets = 32,
    /// <summary>Today's totals and what's left (current values from the database).</summary>
    TodaySoFar = 64,
    WeeklyScore = 128,
    /// <summary>Catalogue foods named in the question.</summary>
    RelevantFoods = 256,
    /// <summary>Foods that fit the remaining calories and the user's allergies.</summary>
    MealCandidates = 512,
    All = Now | MealsLoggedToday | TodaysLog | Last7Days | LoggingStreak | Targets | TodaySoFar | WeeklyScore | RelevantFoods | MealCandidates,
}
