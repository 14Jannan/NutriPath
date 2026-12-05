using System.Text.Json.Nodes;
using NutriPath.Api.Services.Nutrition;

namespace NutriPath.Api.Services.Llm;

public static partial class PromptLibrary
{
    public const string RecipeExtraction = "recipe-extraction";

    /// <summary>Units the extractor may return; anything else must be null plus a clarification.</summary>
    public static readonly string[] RecipeUnits = ["g", "kg", "ml", "l", "tsp", "tbsp", "cup", "piece", "slice", "serving"];

    private static partial IEnumerable<PromptTemplate> RecipeTemplates() =>
    [
        new PromptTemplate(RecipeExtraction, 1,
            "Turns a recipe the user describes in their own words into a structured ingredient list. The backend matches foods and calculates nutrition; the user confirms before anything is saved.",
            ["identity", "no-invented-numbers", "untrusted-input", "allergy-safety", "language"],
            """
            TASK: extract the recipe the user describes into ingredients. You are a parser, not a nutritionist.
            - One entry per ingredient, in the order given. "name" is the ingredient as the user called it
              (in their language). "searchTerm" is a short, generic English name to search a food database
              (e.g. "red lentils, raw", "coconut milk", "chicken breast, raw"); no brands unless stated.
            - "originalText" is the exact fragment of the user's text the ingredient came from.
            - quantity and unit: copy what the user said. Number words ("two", "இரண்டு", "දෙක", "half")
              become digits. Never guess an amount the user did not give: set quantity null and add a
              clarification asking for it. Salt, spices "to taste" also get quantity null and a clarification.
            - unit must be one of: g, kg, ml, l, tsp, tbsp, cup, piece, slice, serving. Map grams, kilos,
              millilitres, litres, teaspoons, tablespoons and cups to these. Whole items ("2 onions", "3 eggs",
              "1 big onion") use "piece". If the unit is something else ("handful", "pinch", "glass", "packet",
              "sundu", "pidi"), set unit null, keep the user's words in originalText and ask what it weighs.
            - state: "raw" if the user said it was weighed raw or uncooked, "cooked" if weighed after cooking,
              otherwise "unknown". Do not infer it from the cooking method.
            - servings: how many servings the user says it makes, else null with a clarification.
              finalCookedWeightGrams: only if the user gives the weight of the finished dish (in g or kg; convert
              kg to g by multiplying by 1000), else null.
            - status: "ok" when every ingredient has a quantity and unit and servings is known;
              "needs_clarification" when anything is missing or ambiguous; "not_a_recipe" when the text is not
              a recipe or meal description (then ingredients is empty).
            - clarifications: short questions to the user, each naming the ingredient (ingredientIndex is its
              0-based position, or null for the whole recipe). At most 10.
            - Do not output calories or any nutrient. Do not add ingredients the user did not mention, except
              "notes" may mention that cooking oil or water seems to be missing.
            """,
            RecipeExtractionSchema()),
    ];

    private static JsonObject RecipeExtractionSchema()
    {
        JsonArray Types(params string[] t) => new(t.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        JsonArray Names(params string[] n) => new(n.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());

        var units = new JsonArray(RecipeUnits.Select(u => (JsonNode)JsonValue.Create(u)!).Append(null).ToArray());
        var ingredient = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = Names("name", "searchTerm", "quantity", "unit", "state", "originalText"),
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 120 },
                ["searchTerm"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 80 },
                ["quantity"] = new JsonObject { ["type"] = Types("number", "null"), ["minimum"] = 0, ["maximum"] = (double)MeasurementConversion.MaxAmount },
                ["unit"] = new JsonObject { ["type"] = Types("string", "null"), ["enum"] = units },
                ["state"] = new JsonObject { ["type"] = "string", ["enum"] = Names("raw", "cooked", "unknown") },
                ["originalText"] = new JsonObject { ["type"] = "string", ["maxLength"] = 200 },
            },
        };
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = Names("status", "recipeName", "servings", "finalCookedWeightGrams", "ingredients", "clarifications", "notes"),
            ["properties"] = new JsonObject
            {
                ["status"] = new JsonObject { ["type"] = "string", ["enum"] = Names("ok", "needs_clarification", "not_a_recipe") },
                ["recipeName"] = new JsonObject { ["type"] = Types("string", "null"), ["maxLength"] = 120 },
                ["servings"] = new JsonObject { ["type"] = Types("number", "null"), ["minimum"] = 0, ["maximum"] = RecipeCalculator.MaxServings },
                ["finalCookedWeightGrams"] = new JsonObject { ["type"] = Types("number", "null"), ["minimum"] = 0, ["maximum"] = (double)MeasurementConversion.MaxAmount },
                ["ingredients"] = new JsonObject { ["type"] = "array", ["maxItems"] = RecipeCalculator.MaxIngredients, ["items"] = ingredient },
                ["clarifications"] = new JsonObject
                {
                    ["type"] = "array",
                    ["maxItems"] = 10,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["required"] = Names("question", "ingredientIndex"),
                        ["properties"] = new JsonObject
                        {
                            ["question"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 300 },
                            ["ingredientIndex"] = new JsonObject { ["type"] = Types("integer", "null"), ["minimum"] = 0 },
                        },
                    },
                },
                ["notes"] = new JsonObject { ["type"] = "array", ["maxItems"] = 5, ["items"] = new JsonObject { ["type"] = "string", ["maxLength"] = 300 } },
            },
        };
    }
}
