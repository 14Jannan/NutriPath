using System.Net.Http.Json;
using System.Text.Json;

namespace NutriPath.Api.Services.Ocr;

/// <summary>Reads the text in a photo of a nutrition label.</summary>
public interface IOcrProvider
{
    /// <summary>Shown to administrators and returned with each scan.</summary>
    string Name { get; }

    /// <summary>False until the deployment configures it; no image is sent anywhere until then.</summary>
    bool IsConfigured { get; }

    /// <summary>The text found, top to bottom. Throws <see cref="HttpRequestException"/> when the provider fails.</summary>
    Task<string> ReadTextAsync(byte[] image, string contentType, CancellationToken cancellationToken);
}

/// <summary>
/// The configured provider, or none. "Ocr:Provider" selects it ("none" by default, or "google-vision").
/// Label photos contain no personal data by design, but they are still only sent to a provider an
/// administrator configured explicitly, are never stored, and only text comes back.
/// </summary>
public sealed class OcrProviderResolver(IEnumerable<IOcrProvider> providers, IConfiguration configuration)
{
    public IOcrProvider? Active
    {
        get
        {
            var name = configuration["Ocr:Provider"]?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(name) || name == "none") return null;
            var provider = providers.FirstOrDefault(p => p.Name == name);
            return provider is { IsConfigured: true } ? provider : null;
        }
    }
}

/// <summary>
/// Google Cloud Vision TEXT_DETECTION (images:annotate). Needs "Ocr:GoogleVision:ApiKey" from secret
/// configuration. Externally dependent: covered by tests with a fake HTTP handler, not against the live API.
/// </summary>
public sealed class GoogleVisionOcrProvider(HttpClient http, IConfiguration configuration) : IOcrProvider
{
    public const string ProviderName = "google-vision";
    private const string Endpoint = "https://vision.googleapis.com/v1/images:annotate";

    public string Name => ProviderName;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(configuration["Ocr:GoogleVision:ApiKey"]);

    public async Task<string> ReadTextAsync(byte[] image, string contentType, CancellationToken cancellationToken)
    {
        var body = new
        {
            requests = new[]
            {
                new
                {
                    image = new { content = Convert.ToBase64String(image) },
                    features = new[] { new { type = "TEXT_DETECTION" } },
                    imageContext = new { languageHints = new[] { "en", "si", "ta" } },
                },
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = JsonContent.Create(body) };
        // Sent as a header so the key never appears in a URL or request log.
        request.Headers.Add("x-goog-api-key", configuration["Ocr:GoogleVision:ApiKey"]);
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var first = json.GetProperty("responses")[0];
        if (first.TryGetProperty("error", out var error))
            throw new HttpRequestException("The text-recognition provider returned an error: " + error.GetProperty("message").GetString());
        return first.TryGetProperty("fullTextAnnotation", out var full) ? full.GetProperty("text").GetString() ?? "" : "";
    }
}
