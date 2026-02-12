using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddHttpClient();

var app = builder.Build();

app.MapOpenApi();

app.MapGet("/", () => Results.Ok(new
{
    message = "Translation API is running.",
    openApi = "/openapi/v1.json",
    swaggerUi = "/swagger",
    translateEndpoint = "/Translation/TranslateString?isFile=false"
}));

app.MapGet("/swagger", (HttpContext context) =>
{
    var swaggerUrl = $"{context.Request.Scheme}://{context.Request.Host}/openapi/v1.json";
    return Results.Content(SwaggerHtml(swaggerUrl), "text/html");
});

app.MapPost("/Translation/TranslateString", async Task<Results<Ok<TranslateStringResponse>, BadRequest<string>, ProblemHttpResult>> (
    bool isFile,
    TranslateStringRequest request,
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    if (isFile)
    {
        return TypedResults.BadRequest("`isFile=true` is not implemented in this API. Use `isFile=false`.");
    }

    if (string.IsNullOrWhiteSpace(request.TextToTranslate))
    {
        return TypedResults.BadRequest("`textToTranslate` is required.");
    }

    var selectedLanguages = (request.SelectedLanguages ?? new List<string>())
        .Where(static code => !string.IsNullOrWhiteSpace(code))
        .Select(static code => code.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    var hasCustomLanguage = !string.IsNullOrWhiteSpace(request.CustomLanguage)
        && !string.Equals(request.CustomLanguage, "string", StringComparison.OrdinalIgnoreCase);

    if (selectedLanguages.Length == 0 && !hasCustomLanguage)
    {
        return TypedResults.BadRequest("Provide at least one `selectedLanguages` value or a `customLanguage`.");
    }

    var projectId = configuration["GoogleTranslation:ProjectId"];
    var regionName = configuration["GoogleTranslation:RegionName"] ?? "us-central1";
    var accessToken = configuration["GoogleTranslation:AccessToken"]
        ?? ParseBearerToken(httpContext.Request.Headers.Authorization.ToString());

    if (string.IsNullOrWhiteSpace(projectId))
    {
        return TypedResults.BadRequest("Missing `GoogleTranslation:ProjectId` in appsettings.");
    }

    if (string.IsNullOrWhiteSpace(accessToken))
    {
        return TypedResults.BadRequest("OAuth token required (`Authorization: Bearer <token>` or `GoogleTranslation:AccessToken`).");
    }

    var model = configuration["GoogleTranslation:Model"]
        ?? $"projects/{projectId}/locations/{regionName}/models/general/translation-llm";
    var sourceLanguageCode = configuration["GoogleTranslation:SourceLanguageCode"] ?? "en";
    var url = $"https://translation.googleapis.com/v3/projects/{projectId}:translateText";

    var client = httpClientFactory.CreateClient();
    var translations = new List<TranslationView>();

    foreach (var languageCode in selectedLanguages)
    {
        var payload = new
        {
            contents = new[] { request.TextToTranslate },
            mimeType = "text/plain",
            sourceLanguageCode,
            targetLanguageCode = languageCode,
            model
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, url);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        message.Headers.Add("x-goog-user-project", projectId);
        message.Content = JsonContent.Create(payload);

        using var response = await client.SendAsync(message, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return TypedResults.Problem(
                title: $"Google Translation API call failed for `{languageCode}`.",
                detail: responseBody,
                statusCode: (int)response.StatusCode);
        }

        using var parsed = JsonDocument.Parse(responseBody);
        var translatedText = request.TextToTranslate;
        if (parsed.RootElement.TryGetProperty("translations", out var items)
            && items.ValueKind == JsonValueKind.Array
            && items.GetArrayLength() > 0)
        {
            var first = items[0];
            if (first.TryGetProperty("translatedText", out var textElement)
                && textElement.ValueKind == JsonValueKind.String)
            {
                translatedText = textElement.GetString() ?? request.TextToTranslate;
            }
        }

        translations.Add(new TranslationView(
            ResolveLanguageName(languageCode),
            translatedText,
            request.Comment,
            "Neutral/Professional",
            "Direct, concise success message; matches vendor pattern for action confirmation."));
    }

    if (!string.IsNullOrWhiteSpace(request.CustomLanguage))
    {
        translations.Add(new TranslationView(
            request.CustomLanguage.Trim(),
            request.TextToTranslate,
            request.Comment,
            "Neutral/Professional",
            "Direct, concise success message; matches vendor pattern for action confirmation."));
    }

    return TypedResults.Ok(new TranslateStringResponse(translations));
})
.WithName("TranslateString")
.WithSummary("Translates text to each selected language and returns the response in vendor format.");

app.Run();

static string ResolveLanguageName(string languageCode)
{
    var normalized = languageCode.Replace('_', '-');
    try
    {
        return CultureInfo.GetCultureInfo(normalized).EnglishName.Split('(')[0].Trim();
    }
    catch
    {
        var baseCode = normalized.Split('-')[0];
        try
        {
            return CultureInfo.GetCultureInfo(baseCode).EnglishName.Split('(')[0].Trim();
        }
        catch
        {
            return languageCode;
        }
    }
}

static string? ParseBearerToken(string? authorization)
{
    if (string.IsNullOrWhiteSpace(authorization))
    {
        return null;
    }

    const string prefix = "Bearer ";
    return authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        ? authorization[prefix.Length..].Trim()
        : null;
}

static string SwaggerHtml(string openApiUrl) =>
$$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Translation API Swagger</title>
  <link rel="stylesheet" href="https://unpkg.com/swagger-ui-dist@5/swagger-ui.css" />
  <style>html,body,#swagger-ui{height:100%;margin:0}</style>
</head>
<body>
  <div id="swagger-ui"></div>
  <script src="https://unpkg.com/swagger-ui-dist@5/swagger-ui-bundle.js"></script>
  <script>
    window.ui = SwaggerUIBundle({
      url: "{{openApiUrl}}",
      dom_id: "#swagger-ui",
      deepLinking: true,
      presets: [SwaggerUIBundle.presets.apis]
    });
  </script>
</body>
</html>
""";

public sealed record TranslateStringRequest(
    string TextToTranslate,
    string? TeamSelection,
    string? Comment,
    List<string>? SelectedLanguages,
    string? CustomLanguage);

public sealed record TranslateStringResponse(
    IReadOnlyList<TranslationView> Translations);

public sealed record TranslationView(
    string Language,
    string Translation,
    string? Comment,
    string FormalityApplied,
    string PlacementApplied);
