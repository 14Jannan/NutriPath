namespace NutriPath.Api.DTOs;

/// <param name="LowConfidence">Some logged items had no value for this nutrient, so the average is a lower bound.</param>
/// <param name="Excluded">Too few logged items had a value for this nutrient; it was left out of the overall score.</param>
/// <param name="Coverage">Share (0–100) of the week's logged items that had a value for this nutrient.</param>
public record ScoreComponent(
    string Key, string Label, string Status, int Percent, string Note, string Tone,
    bool LowConfidence = false, bool Excluded = false, int Coverage = 100);

/// <summary>
/// Overall, DailyScores and Components keep their original meaning. The added fields split the
/// overall score into its parts and say which rule set produced it.
/// </summary>
/// <param name="Quality">The nutrient components only (calories, protein, fibre, sugar, sodium), weights renormalised over those with enough data.</param>
/// <param name="Consistency">How regularly the three main meals were logged.</param>
/// <param name="Completeness">Share of logged items with a value for every nutrient the score uses.</param>
/// <param name="RulesVersion">Identifies the scoring rules, so a score can be explained later.</param>
/// <param name="Notes">Plain-language caveats, including that targets are general guidance.</param>
public record WeeklyScoreResponse(
    int Overall, List<int> DailyScores, List<ScoreComponent> Components,
    int? Quality = null, int? Consistency = null, int? Completeness = null,
    string RulesVersion = WeeklyScoreResponse.CurrentRulesVersion, List<string>? Notes = null)
{
    public const string CurrentRulesVersion = "weekly-2026.12-v2";
}
