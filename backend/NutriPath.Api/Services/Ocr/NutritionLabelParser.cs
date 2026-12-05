using System.Globalization;
using System.Text.RegularExpressions;

namespace NutriPath.Api.Services.Ocr;

/// <summary>What was read from a nutrition label, per 100 g or 100 mL. Null means not found: unknown, not zero.</summary>
public sealed record LabelReading(
    string? Basis,
    bool BasisFound,
    decimal? Calories, decimal? ProteinGrams, decimal? CarbsGrams, decimal? FatGrams,
    decimal? SaturatedFatGrams, decimal? TransFatGrams, decimal? FiberGrams, decimal? SugarGrams,
    decimal? AddedSugarGrams, decimal? SodiumMilligrams,
    decimal? ServingAmount, string? ServingUnit, string? ServingLabel,
    IReadOnlyList<string> Found, IReadOnlyList<string> Missing, IReadOnlyList<string> Derived, IReadOnlyList<string> Warnings)
{
    /// <summary>Whether calories, protein, carbs and fat (what a custom food needs) were all read.</summary>
    public bool HasCoreValues => Calories is not null && ProteinGrams is not null && CarbsGrams is not null && FatGrams is not null;
}

/// <summary>
/// Reads nutrition-label text (from OCR or pasted by the user) deterministically. It finds the
/// per-100 g/mL column when the label has one, otherwise scales the per-serving column by the stated
/// serving size and says so. It converts only what's defined (kJ to kcal, salt to sodium, g to mg),
/// marks those as derived, and leaves anything it can't read as null. The user reviews every value
/// before the food is saved.
/// </summary>
public static partial class NutritionLabelParser
{
    public const int MaxTextLength = 6000;

    private sealed record Field(string Key, string Label, Regex Pattern, bool Milligrams = false);

    // Most specific first: "saturated fat" must not be read as "fat", "added sugars" not as "sugars".
    private static readonly Field[] Fields =
    [
        new("saturatedFat", "Saturated fat", new(@"\bsaturate[sd]?\b|\bsat\.?\s*fat", RegexOptions.IgnoreCase)),
        new("transFat", "Trans fat", new(@"\btrans\b", RegexOptions.IgnoreCase)),
        new("addedSugar", "Added sugars", new(@"\badded\s+sugars?\b|\bincludes?\s+\S*\s*added", RegexOptions.IgnoreCase)),
        new("sugar", "Sugars", new(@"\bsugars?\b", RegexOptions.IgnoreCase)),
        new("fiber", "Fibre", new(@"\bfib(?:re|er)\b", RegexOptions.IgnoreCase)),
        new("protein", "Protein", new(@"\bprotein", RegexOptions.IgnoreCase)),
        new("carbs", "Carbohydrate", new(@"\bcarbohydrates?\b|\bcarbs?\b|\btotal\s+carb", RegexOptions.IgnoreCase)),
        new("fat", "Fat", new(@"\b(?:total\s+)?fat\b|\blipids?\b", RegexOptions.IgnoreCase)),
        new("sodium", "Sodium", new(@"\bsodium\b", RegexOptions.IgnoreCase), Milligrams: true),
        new("salt", "Salt", new(@"\bsalt\b", RegexOptions.IgnoreCase)),
        new("energy", "Energy", new(@"\benergy\b|\bcalories\b|\bkcal\b|\bkj\b", RegexOptions.IgnoreCase)),
    ];

    private static readonly string[] Core = ["energy", "protein", "carbs", "fat"];

    public static LabelReading Parse(string text)
    {
        var lines = (text ?? "").Replace('\r', '\n').Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Normalize).Where(l => l.Length > 0).ToList();
        var warnings = new List<string>();
        var derived = new List<string>();

        // ---- Columns: which one is per 100 g/mL, which per serving ----
        string? basis = null;
        int? per100Column = null, servingColumn = null;
        foreach (var line in lines)
        {
            var hundred = Per100().Match(line);
            var serving = PerServingWord().Match(line);
            if (hundred.Success)
            {
                basis ??= hundred.Groups["unit"].Value.StartsWith('m') ? "ml" : "g";
                if (serving.Success)
                {
                    per100Column = hundred.Index < serving.Index ? 0 : 1;
                    servingColumn = 1 - per100Column;
                }
                else per100Column ??= 0;
                break;
            }
        }
        if (per100Column is null && lines.Any(l => PerServingWord().IsMatch(l))) servingColumn = 0;

        // ---- Serving size ----
        decimal? servingAmount = null;
        string? servingUnit = null, servingLabel = null;
        var servingLine = lines.FirstOrDefault(l => ServingSize().IsMatch(l));
        if (servingLine is not null)
        {
            var m = ServingSize().Match(servingLine);
            servingAmount = Number(m.Groups["n"].Value);
            servingUnit = m.Groups["u"].Value.ToLowerInvariant() is "ml" or "l" ? "ml" : "g";
            if (m.Groups["u"].Value.Equals("l", StringComparison.OrdinalIgnoreCase)) servingAmount *= 1000;
            if (m.Groups["u"].Value.Equals("kg", StringComparison.OrdinalIgnoreCase)) servingAmount *= 1000;
            servingLabel = servingLine.Length <= 60 ? servingLine : servingLine[..60];
            basis ??= servingUnit;
        }

        // ---- Values ----
        var values = new Dictionary<string, decimal?>();
        var lessThan = new List<string>();
        foreach (var line in lines)
        {
            if (Per100().IsMatch(line) && !Amounts().IsMatch(Per100().Replace(line, ""))) continue; // a header line
            if (FromFat().IsMatch(line) || ServingSize().IsMatch(line)) continue; // "Calories from fat", the serving size
            var field = Fields.FirstOrDefault(f => f.Pattern.IsMatch(line));
            if (field is null || values.ContainsKey(field.Key)) continue;
            var amounts = Amounts().Matches(line).Select(a => (Value: Number(a.Groups["n"].Value), Unit: a.Groups["u"].Value.ToLowerInvariant(),
                Less: a.Groups["lt"].Success)).Where(a => a.Value is not null).ToList();
            if (field.Key == "energy")
            {
                var kcal = amounts.Where(a => a.Unit is "kcal" or "cal").ToList();
                var kj = amounts.Where(a => a.Unit == "kj").ToList();
                var pick = Pick(kcal);
                if (pick is null && Pick(kj) is { } kjValue)
                {
                    pick = (Math.Round(kjValue.Value!.Value / 4.184m, 1), "kcal", false);
                    derived.Add("Calories were converted from kilojoules (÷ 4.184).");
                }
                // Unitless numbers: "Calories 190" or "Energy (kcal) 378" are kcal; "Energy (kJ) 1580" is kJ.
                if (pick is null && amounts.Count > 0 && amounts.All(a => a.Unit == "") && Pick(amounts) is { } plain)
                {
                    if (KilojouleLine().IsMatch(line) && !KilocalorieLine().IsMatch(line))
                    {
                        pick = (Math.Round(plain.Value!.Value / 4.184m, 1), "kcal", false);
                        derived.Add("Calories were converted from kilojoules (÷ 4.184).");
                    }
                    else pick = plain;
                }
                if (pick is not null) values["energy"] = pick.Value.Value;
                continue;
            }
            var chosen = Pick(amounts.Where(a => a.Unit is "g" or "mg" or "mcg" or "µg" or "").ToList());
            if (chosen is null) continue;
            if (chosen.Value.Less)
            {
                lessThan.Add(field.Label);
                values[field.Key] = null;
                continue;
            }
            var value = chosen.Value.Value!.Value;
            values[field.Key] = field.Milligrams
                ? chosen.Value.Unit switch { "g" => value * 1000, "mcg" or "µg" => value / 1000, _ => value }
                : chosen.Value.Unit switch { "mg" => value / 1000, "mcg" or "µg" => value / 1_000_000, _ => value };
        }

        if (!values.ContainsKey("sodium") && values.GetValueOrDefault("salt") is { } salt)
        {
            values["sodium"] = Math.Round(salt * 400, 0);
            derived.Add("Sodium was calculated from salt (salt × 400 mg per g).");
        }
        if (lessThan.Count > 0)
            warnings.Add($"{string.Join(", ", lessThan)} {(lessThan.Count == 1 ? "is" : "are")} listed as \"less than\" a value, so left blank. Enter a value if you know it.");

        // ---- Per serving only: scale to 100 by the stated serving size ----
        var basisFound = per100Column is not null;
        if (!basisFound)
        {
            if (servingAmount is > 0 && values.Count > 0)
            {
                var factor = 100m / servingAmount.Value;
                foreach (var key in values.Keys.ToList())
                    if (values[key] is { } v) values[key] = Math.Round(v * factor, 2);
                derived.Add($"The label lists values per serving ({servingAmount} {servingUnit}); they were scaled to per 100 {servingUnit}.");
                basis = servingUnit;
            }
            else if (values.Count > 0)
            {
                warnings.Add("The label doesn't say per 100 g, per 100 mL or a serving size, so the amount these values are for is unknown. Check the label.");
                basis = null;
            }
        }

        // ---- Sanity checks: impossible values are dropped, not guessed ----
        foreach (var key in new[] { "protein", "carbs", "fat", "saturatedFat", "transFat", "fiber", "sugar", "addedSugar", "salt" })
            if (values.GetValueOrDefault(key) is > 100m)
            {
                values[key] = null;
                warnings.Add($"{Fields.First(f => f.Key == key).Label} was over 100 g per 100, which is impossible, so it was left blank.");
            }
        if (values.GetValueOrDefault("energy") is > 900m)
        {
            values["energy"] = null;
            warnings.Add("Calories were over 900 kcal per 100, which is impossible, so they were left blank.");
        }
        if (values.GetValueOrDefault("saturatedFat") is { } sat && values.GetValueOrDefault("fat") is { } fat && sat > fat)
            warnings.Add("Saturated fat is more than total fat: check both values.");
        if (values.GetValueOrDefault("sugar") is { } sugar && values.GetValueOrDefault("carbs") is { } carbs && sugar > carbs)
            warnings.Add("Sugars are more than total carbohydrate: check both values.");
        if (values.GetValueOrDefault("energy") is { } kcalValue && values.GetValueOrDefault("protein") is { } p &&
            values.GetValueOrDefault("carbs") is { } c && values.GetValueOrDefault("fat") is { } f)
        {
            var fromMacros = p * 4 + c * 4 + f * 9;
            if (fromMacros > 0 && Math.Abs(fromMacros - kcalValue) > Math.Max(40, kcalValue * 0.25m))
                warnings.Add("Calories don't match protein, carbs and fat (which give about " + Math.Round(fromMacros) + " kcal). One value may have been misread.");
        }

        var found = Fields.Where(f => values.GetValueOrDefault(f.Key) is not null).Select(f => f.Label).ToList();
        var missing = Core.Where(k => values.GetValueOrDefault(k) is null).Select(k => Fields.First(f => f.Key == k).Label).ToList();
        return new LabelReading(basis, basisFound,
            values.GetValueOrDefault("energy"), values.GetValueOrDefault("protein"), values.GetValueOrDefault("carbs"), values.GetValueOrDefault("fat"),
            values.GetValueOrDefault("saturatedFat"), values.GetValueOrDefault("transFat"), values.GetValueOrDefault("fiber"), values.GetValueOrDefault("sugar"),
            values.GetValueOrDefault("addedSugar"), values.GetValueOrDefault("sodium"),
            servingAmount, servingUnit, servingLabel, found, missing, derived, warnings);

        (decimal? Value, string Unit, bool Less)? Pick(List<(decimal? Value, string Unit, bool Less)> amounts)
        {
            if (amounts.Count == 0) return null;
            var column = per100Column ?? servingColumn ?? 0;
            // A label with both columns lists per 100 and per serving on each line; a line with one number has only one column.
            return amounts.Count > column ? amounts[column] : amounts[0];
        }
    }

    private static string Normalize(string line) =>
        WhitespaceRun().Replace(line.Replace('|', ' ').Replace('\t', ' '), " ").Trim();

    private static decimal? Number(string text) =>
        decimal.TryParse(text.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : null;

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();

    [GeneratedRegex(@"\bfrom\s+fat\b", RegexOptions.IgnoreCase)]
    private static partial Regex FromFat();

    [GeneratedRegex(@"\bkj\b", RegexOptions.IgnoreCase)]
    private static partial Regex KilojouleLine();

    [GeneratedRegex(@"kcal|calories", RegexOptions.IgnoreCase)]
    private static partial Regex KilocalorieLine();

    [GeneratedRegex(@"(?:per|/)\s*100\s*(?<unit>g|ml|mL|gm)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Per100();

    [GeneratedRegex(@"\bper\s+(?:serving|portion|serve|pack)|\bserving\b(?!\s+size)|\bportion\b|%\s*(?:DV|RI|GDA)", RegexOptions.IgnoreCase)]
    private static partial Regex PerServingWord();

    // "Serving size 30 g", "Serving size: 2 biscuits (25 g)", "Serving size 1 cup (240ml)".
    [GeneratedRegex(@"(?:serving|portion)\s+size\s*[:\-]?.*?(?<n>\d+(?:[.,]\d+)?)\s*(?<u>g|ml|kg|l)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ServingSize();

    // A number with an optional "<" and unit. Percentages (% DV) are not amounts.
    [GeneratedRegex(@"(?<lt><\s*)?(?<n>\d+(?:[.,]\d+)?)\s*(?<u>kcal|kj|cal|mg|mcg|µg|g)?\b(?!\s*%)", RegexOptions.IgnoreCase)]
    private static partial Regex Amounts();
}
