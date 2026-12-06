using System.Globalization;
using Microsoft.ML.Tokenizers;

namespace NutriPath.Api.Services.Llm.Tokens;

/// <summary>How the tokens of a model's input are counted before a request is sent.</summary>
public enum TokenCountingStrategy
{
    /// <summary>
    /// Conservative script-aware estimate. Used where no compatible tokenizer is available offline
    /// (Gemini, Llama). Never a fixed characters-per-token ratio: Tamil and Sinhala are counted
    /// with their own, much higher, per-character rates.
    /// </summary>
    ConservativeEstimate,
    /// <summary>The o200k BPE vocabulary used by OpenAI gpt-oss models (exact up to message framing).</summary>
    O200k,
}

/// <summary>Counts tokens in text for one model family.</summary>
public interface ITokenCounter
{
    TokenCountingStrategy Strategy { get; }
    /// <summary>True when the count comes from the model's own vocabulary rather than an estimate.</summary>
    bool Exact { get; }
    int Count(string? text);
}

/// <summary>Per-character rates for the conservative estimator. Bound from "AI:TokenBudget:Estimator".</summary>
public sealed class TokenEstimatorSettings
{
    // Measured on 2026-12-06 with the o200k tokenizer over the repo's English, Tamil and Sinhala
    // evaluation questions and app strings: English 0.21-0.22 tokens per character (worst single
    // string 0.31), Tamil and Sinhala typed in English letters 0.32-0.34 (worst 0.40), Tamil script
    // 0.35-0.38 (worst 0.60), Sinhala script 0.55-0.57 (worst 0.77). Other tokenizers (Llama,
    // Gemini) were not measured, so the defaults sit above every measured worst case: models whose
    // vocabulary covers these scripts poorly can need about one token per character or more.

    /// <summary>Latin letters, digits, spaces and punctuation (including JSON syntax and romanised Tamil/Sinhala).</summary>
    public double LatinTokensPerChar { get; set; } = 0.42;
    /// <summary>Tamil script (U+0B80-U+0BFF).</summary>
    public double TamilTokensPerChar { get; set; } = 1.0;
    /// <summary>Sinhala script (U+0D80-U+0DFF).</summary>
    public double SinhalaTokensPerChar { get; set; } = 1.2;
    /// <summary>Any other non-Latin character, including emoji (often 2-3 tokens each).</summary>
    public double OtherTokensPerChar { get; set; } = 1.5;
}

/// <summary>
/// A deliberately pessimistic estimate: it should count more tokens than the model actually uses,
/// so a request planned with it fits. Estimated and provider-reported input tokens are both
/// recorded, so the margin can be checked and the rates tuned from real traffic.
/// </summary>
public sealed class ConservativeTokenEstimator(TokenEstimatorSettings? settings = null) : ITokenCounter
{
    private readonly TokenEstimatorSettings _settings = settings ?? new TokenEstimatorSettings();

    public TokenCountingStrategy Strategy => TokenCountingStrategy.ConservativeEstimate;
    public bool Exact => false;

    public int Count(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double latin = 0, tamil = 0, sinhala = 0, other = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch < 0x0250) latin++;
            else if (ch is >= '஀' and <= '௿') tamil++;
            else if (ch is >= '඀' and <= '෿') sinhala++;
            else if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                other += 2; // an emoji or other astral character: one character, often several tokens
                i++;
            }
            else if (ch is '‌' or '‍') sinhala++; // zero-width joiners inside Sinhala/Tamil words
            else other++;
        }
        var tokens = latin * _settings.LatinTokensPerChar + tamil * _settings.TamilTokensPerChar +
                     sinhala * _settings.SinhalaTokensPerChar + other * _settings.OtherTokensPerChar;
        return (int)Math.Ceiling(tokens);
    }
}

/// <summary>Exact counts with the o200k vocabulary (gpt-oss). Loaded once; thread-safe.</summary>
public sealed class O200kTokenCounter : ITokenCounter
{
    private static readonly Lazy<Tokenizer> Tokenizer = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    public TokenCountingStrategy Strategy => TokenCountingStrategy.O200k;
    public bool Exact => true;
    public int Count(string? text) => string.IsNullOrEmpty(text) ? 0 : Tokenizer.Value.CountTokens(text);
}

public static class TokenCounters
{
    private static readonly O200kTokenCounter O200k = new();

    /// <summary>The counter for a model; an unknown model always gets the conservative estimate.</summary>
    public static ITokenCounter For(ModelCapabilities capabilities, TokenEstimatorSettings? estimator = null) =>
        capabilities.TokenCounting == TokenCountingStrategy.O200k ? O200k : new ConservativeTokenEstimator(estimator);

    /// <summary>"12,345" for logs and admin text.</summary>
    public static string Format(int tokens) => tokens.ToString("N0", CultureInfo.InvariantCulture);
}
