namespace NutriPath.Api.DTOs;

/// <summary>
/// A food with nutrients per <see cref="ServingSizeGrams"/> of its <see cref="Basis"/> unit
/// ("g" or "ml"). Fibre, sugar, sodium and the extra nutrients are null when the source didn't
/// report them: unknown, not zero.
/// </summary>
public record FoodSearchResultDto(
    Guid Id,
    string Name,
    decimal ServingSizeGrams,
    decimal Calories,
    decimal ProteinGrams,
    decimal CarbsGrams,
    decimal FatGrams,
    decimal? FiberGrams,
    decimal? SugarGrams,
    decimal? SodiumMilligrams,
    string SourceName,
    // True for a food the current user added themselves.
    bool IsCustom = false,
    // "g" when nutrients are per gram, "ml" when per millilitre.
    string Basis = "g",
    // Legacy, SourceReported, UserEntered, Estimated or Verified.
    string NutrientStatus = "Legacy",
    decimal? SaturatedFatGrams = null,
    decimal? TransFatGrams = null,
    decimal? AddedSugarGrams = null,
    string? SourceUrl = null,
    string? Allergens = null);

/// <summary>A food-specific portion ("1 medium onion = 110 g") usable when logging or in recipes.</summary>
public record FoodPortionDto(Guid Id, string Unit, string Label, decimal Amount, string BasisUnit, string Source, bool IsMine);

/// <summary>A portion weight the user measured themselves, private to them.</summary>
public record CreateFoodPortionRequest(string Unit, string Label, decimal Amount);

/// <summary>
/// A food the user adds themselves, with nutrients per 100 g (or per 100 mL when Basis is "ml"),
/// as on most package labels. Everything after fat is optional: leave a value out when the label
/// doesn't give it, and it is stored as unknown rather than zero.
/// </summary>
public record CreateFoodRequest(
    string Name,
    decimal Calories,
    decimal ProteinGrams,
    decimal CarbsGrams,
    decimal FatGrams,
    decimal? FiberGrams = null,
    decimal? SugarGrams = null,
    decimal? SodiumMilligrams = null,
    string? Basis = null,
    decimal? SaturatedFatGrams = null,
    decimal? TransFatGrams = null,
    decimal? AddedSugarGrams = null,
    // The product's own serving, e.g. 30 (g) labelled "1 bar", when the label gives one.
    decimal? ServingAmount = null,
    string? ServingLabel = null,
    string? Allergens = null);
