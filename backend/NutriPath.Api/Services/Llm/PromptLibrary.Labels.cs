namespace NutriPath.Api.Services.Llm;

public static partial class PromptLibrary
{
    // Nutrition-label reading is done by an OCR provider plus a deterministic parser (see Services/Ocr),
    // not by a language model, so there is no label prompt yet.
    private static partial IEnumerable<PromptTemplate> LabelTemplates() => [];
}
