using System.Text.Json.Nodes;

namespace NutriPath.Api.Services.Llm;

public static partial class PromptLibrary
{
    public const string ToolPlanning = "tool-planning";

    /// <summary>The read-only tools the planner may choose from (kept in step with <see cref="AiToolbox"/>).</summary>
    public static readonly string[] ToolNames = ["find_saved_recipes", "saved_recipe_nutrition"];

    private static partial IEnumerable<PromptTemplate> ToolTemplates() =>
    [
        new PromptTemplate(ToolPlanning, 1,
            "Chooses which read-only lookups (the user's saved recipes) the assistant needs before answering. The backend runs them as the user and validates every argument.",
            ["identity", "untrusted-input"],
            """
            TASK: decide which of the available tools must be called to answer the user's question with exact
            figures. You do not answer the question.
            - Only call a tool when the question needs data it returns: the user's saved recipes and their
              nutrition. For anything else (general advice, today's log, foods), return no calls.
            - To get a saved recipe's nutrition you need its recipeId: call find_saved_recipes with a word from
              the recipe name first, unless a recipeId is given.
            - "arguments" is a JSON object encoded as a string, matching the tool's argument schema exactly.
              Use null for servings and cookedGrams unless the user asked about a specific amount.
            - At most 3 calls. Never invent ids.
            """,
            new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray("calls"),
                ["properties"] = new JsonObject
                {
                    ["calls"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["maxItems"] = AiToolbox.MaxCalls,
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["additionalProperties"] = false,
                            ["required"] = new JsonArray("tool", "arguments"),
                            ["properties"] = new JsonObject
                            {
                                ["tool"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(ToolNames.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()) },
                                ["arguments"] = new JsonObject { ["type"] = "string", ["maxLength"] = 400 },
                            },
                        },
                    },
                },
            }),
    ];
}
