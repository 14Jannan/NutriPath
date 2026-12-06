using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NutriPath.Api.Services.Llm.Tokens;

/// <summary>Which task a chat question is, what data it needs and which prompt modules apply.</summary>
public sealed record TaskRoute(string Task, ContextScope Scope, PromptModules Modules, string Reason);

/// <summary>
/// Decides a chat question's task with plain rules before anything is sent to a model, so no
/// extra classification call is spent. Rules only narrow what is sent when they are sure; an
/// unrecognised question (including most Tamil and Sinhala ones, which these English rules don't
/// read) gets the broad context it got before. Allergies and dietary preferences are always sent.
/// </summary>
public static partial class AiTaskRouter
{
    private const ContextScope Weekly = ContextScope.Now | ContextScope.MealsLoggedToday | ContextScope.Last7Days |
        ContextScope.LoggingStreak | ContextScope.Targets | ContextScope.TodaySoFar | ContextScope.WeeklyScore | ContextScope.MealCandidates;
    private const ContextScope Recommendation = ContextScope.Now | ContextScope.MealsLoggedToday | ContextScope.TodaysLog |
        ContextScope.Targets | ContextScope.TodaySoFar | ContextScope.RelevantFoods | ContextScope.MealCandidates;
    private const ContextScope Personal = ContextScope.Now | ContextScope.MealsLoggedToday | ContextScope.TodaysLog |
        ContextScope.LoggingStreak | ContextScope.Targets | ContextScope.TodaySoFar | ContextScope.RelevantFoods;
    private const ContextScope General = ContextScope.Now | ContextScope.RelevantFoods;
    private const ContextScope Recipe = ContextScope.Now | ContextScope.Targets | ContextScope.TodaySoFar;

    public static TaskRoute Classify(string question, bool hasRecipeToolResults)
    {
        var text = (question ?? "").Trim().ToLowerInvariant();
        if (hasRecipeToolResults)
            return new(AiTasks.RecipeAnalysis, Recipe, PromptModules.ToolResults, "a saved recipe is named in the question");
        if (WeeklyWords().IsMatch(text))
            return new(AiTasks.WeeklySummary, Weekly, PromptModules.Logs | PromptModules.WeeklyLayout, "asks about the week or progress");
        if (RecommendationWords().IsMatch(text))
            return new(AiTasks.MealRecommendation, Recommendation, PromptModules.Logs, "asks what to eat");
        if (PersonalWords().IsMatch(text))
            return new(AiTasks.PersonalNutrition, Personal, PromptModules.Logs, "asks about the user's own data");
        if (IsMostlyLatin(text) && GeneralWords().IsMatch(text))
            return text.Length <= 80 && DefinitionWords().IsMatch(text)
                ? new(AiTasks.SimpleNutrition, General, PromptModules.None, "short general question")
                : new(AiTasks.GeneralRag, General, PromptModules.None, "general nutrition question");
        // Not sure: send what was always sent. Budgets still apply and trim optional parts first.
        return new(AiTasks.BroadContext, ContextScope.All, PromptModules.All, "not classified: broad context");
    }

    private static bool IsMostlyLatin(string text)
    {
        var letters = text.Where(char.IsLetter).ToList();
        return letters.Count > 0 && letters.Count(c => c < 0x0250) >= letters.Count * 0.9;
    }

    [GeneratedRegex(@"\b(this week|last week|next week|weekly|past (7|seven) days|last (7|seven) days|my week|progress|how am i doing|how have i been doing|streak|my score|weekly score|nutrition score)\b")]
    private static partial Regex WeeklyWords();

    [GeneratedRegex(@"\b(suggest\w*|recommend\w*|what (should|can|could) i (eat|have|cook|make)|what to eat|meal ideas?|ideas? for (breakfast|lunch|dinner|a snack|snacks?)|plan (my|a) (meal|meals|day)|what's good for (breakfast|lunch|dinner))\b")]
    private static partial Regex RecommendationWords();

    [GeneratedRegex(@"\b(i|i'm|im|i've|ive|me|my|mine|today|tonight|ate|eaten|logged|left|remaining|my target|my goal)\b")]
    private static partial Regex PersonalWords();

    [GeneratedRegex(@"\b(what|why|how|which|is|are|does|do|can|should|explain|define|tell|benefits?|healthy|good|bad|nutrient|nutrition|protein|fib(re|er)|sugar|salt|sodium|fat|carb\w*|vitamin\w*|mineral\w*|calori\w*|iron|calcium|water|diet\w*)\b")]
    private static partial Regex GeneralWords();

    [GeneratedRegex(@"^(what (is|are)|define|meaning of|what does .+ mean|is .+ (healthy|good|bad))\b")]
    private static partial Regex DefinitionWords();

    // ---- Answers the backend can give exactly, without a model ----

    [GeneratedRegex(@"^(how many|how much) (calories|kcal|cals) (have i|did i|i have|i've|i) (eaten|eat|had|have|consumed|taken)( so far)?( today)?\s*\??$")]
    private static partial Regex CaloriesEatenQuestion();

    [GeneratedRegex(@"^(how many|how much) (calories|kcal|cals) (do i have |have i got |are |i have |are there )?(left|remaining)( for today| today)?\s*\??$")]
    private static partial Regex CaloriesLeftQuestion();

    /// <summary>The data a direct answer needs, or null when the question isn't one the backend answers itself.</summary>
    public static ContextScope? DirectScope(string question, string languageCode)
    {
        if (languageCode != Multilingual.Languages.English) return null; // no reviewed Tamil or Sinhala wording
        var text = Normalize(question);
        return CaloriesEatenQuestion().IsMatch(text) || CaloriesLeftQuestion().IsMatch(text)
            ? ContextScope.Targets | ContextScope.TodaySoFar : null;
    }

    /// <summary>
    /// "How many calories have I eaten today?" answered from today's totals as the app shows them.
    /// Null when the data needed isn't there (the model path then answers as before).
    /// </summary>
    public static string? DirectAnswer(string question, string languageCode, string structuredContextJson)
    {
        if (DirectScope(question, languageCode) is null) return null;
        if (JsonNode.Parse(structuredContextJson) is not JsonObject context ||
            context["todaySoFar"] is not JsonObject today || today["caloriesEaten"] is not JsonValue eatenValue)
            return null;
        var eaten = eatenValue.GetValue<decimal>();
        var target = context["dailyTargets"]?["calories"]?.GetValue<decimal>() ?? 0;
        var remaining = today["caloriesRemaining"]?.GetValue<decimal>() ?? target - eaten;
        var text = Normalize(question);

        if (target <= 0)
            return $"You've eaten **{Kcal(eaten)} kcal** today 🍽️. Set a daily calorie target in your profile and I can tell you what's left.";
        if (CaloriesLeftQuestion().IsMatch(text))
            return remaining >= 0
                ? $"You have **{Kcal(remaining)} kcal** left today 🎯 — you've eaten **{Kcal(eaten)} kcal** of your **{Kcal(target)} kcal** target."
                : $"You've gone **{Kcal(-remaining)} kcal** over today's **{Kcal(target)} kcal** target ({Kcal(eaten)} kcal eaten). No stress — tomorrow is a fresh start 💪";
        return remaining >= 0
            ? $"You've eaten **{Kcal(eaten)} kcal** today 🍽️ — **{Kcal(remaining)} kcal** left of your **{Kcal(target)} kcal** target."
            : $"You've eaten **{Kcal(eaten)} kcal** today, which is **{Kcal(-remaining)} kcal** over your **{Kcal(target)} kcal** target.";
    }

    private static string Normalize(string question) =>
        Regex.Replace((question ?? "").Trim().ToLowerInvariant().Replace('’', '\''), @"\s+", " ");

    private static string Kcal(decimal value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}
