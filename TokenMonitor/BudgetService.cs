using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TokenMonitor;

public enum BudgetDisplay
{
    Money,
    Percent,
}

public sealed record BudgetMeter(string Label, string Title, double Percent, DateTime? ResetAt, bool Limited);

public sealed class BudgetInfo
{
    public double? Spend { get; init; }
    public double? MaxBudget { get; init; }
    public DateTime? ResetAt { get; init; }
    public string? Alias { get; init; }
    public string? Error { get; init; }
    public string? SourceUrl { get; init; }
    public string? Provider { get; init; }

    public BudgetDisplay Display { get; init; } = BudgetDisplay.Money;
    public double? Percent { get; init; }
    public string? Plan { get; init; }
    public IReadOnlyList<BudgetMeter> Meters { get; init; } = Array.Empty<BudgetMeter>();

    public double? Remaining => Display == BudgetDisplay.Money && MaxBudget.HasValue
        ? Math.Max(0, MaxBudget.Value - (Spend ?? 0))
        : null;

    public double Ratio => Display == BudgetDisplay.Percent
        ? Math.Clamp((Percent ?? 0) / 100, 0, 1)
        : MaxBudget is > 0 ? (Spend ?? 0) / MaxBudget.Value : 0;
}

public interface IBudgetProvider
{
    Uri? Endpoint { get; }

    Task<BudgetInfo> GetAsync(CancellationToken token = default);
}

public sealed class BudgetService
{
    static readonly string[] ApiVersionSuffixes = { "/v1", "/v1beta", "/v1alpha", "/openai" };

    readonly AppSettings settings;

    public BudgetService(AppSettings settings) => this.settings = settings;

    public AppSettings Settings => settings;

    public IBudgetProvider CreateProvider() => settings.BudgetSource switch
    {
        BudgetSource.ExternalAPI => new OpenCodeBudgetProvider(settings),
        _ => new LiteLlmBudgetProvider(settings),
    };

    public string? ResolveApiKey() => new LiteLlmBudgetProvider(settings).ResolveApiKey();

    public Task<BudgetInfo> GetLiteLlmAsync(CancellationToken token = default) =>
        new LiteLlmBudgetProvider(settings).GetAsync(token);

    public async Task<BudgetInfo> GetAsync(CancellationToken token = default)
    {
        if (settings.BudgetSource == BudgetSource.Auto)
        {
            var openCode = new OpenCodeBudgetProvider(settings);
            if (openCode.IsAvailable)
            {
                var openCodeResult = await FetchAsync(openCode, token);
                if (openCodeResult.Error is null) return openCodeResult;

                var liteLlmResult = await GetLiteLlmAsync(token);
                if (liteLlmResult.Error is null) return liteLlmResult;

                return new BudgetInfo
                {
                    Error = $"OpenCode: {openCodeResult.Error}; LiteLLM: {liteLlmResult.Error}",
                    SourceUrl = openCodeResult.SourceUrl ?? liteLlmResult.SourceUrl,
                };
            }
        }

        return settings.BudgetSource == BudgetSource.ExternalAPI
            ? await FetchAsync(CreateProvider(), token)
            : await GetLiteLlmAsync(token);
    }

    static async Task<BudgetInfo> FetchAsync(IBudgetProvider provider, CancellationToken token)
    {
        var endpoint = provider.Endpoint;

        if (endpoint is not null && !GlobalRouteHttpClient.CanAccess(endpoint))
        {
            return new BudgetInfo
            {
                Error = "внешние запросы запрещены (OnlyByProxy без прокси)",
                SourceUrl = endpoint.ToString(),
                Provider = provider is OpenCodeBudgetProvider ? "OpenCode" : "LiteLLM",
            };
        }

        return await provider.GetAsync(token);
    }

    public static string KeyInfoUrl(string? baseUrl)
    {
        var text = string.IsNullOrWhiteSpace(baseUrl) ? AppSettings.DefaultLiteLLMBaseUrl : baseUrl.Trim();
        text = text.TrimEnd('/');

        if (text.EndsWith("/key/info", StringComparison.OrdinalIgnoreCase)) return text;

        var trimmed = true;
        while (trimmed)
        {
            trimmed = false;

            foreach (var suffix in ApiVersionSuffixes)
            {
                if (!text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;

                text = text[..^suffix.Length];
                trimmed = true;
                break;
            }
        }

        return text + "/key/info";
    }
}

public sealed class LiteLlmBudgetProvider : IBudgetProvider
{
    static readonly HttpClient Http = GlobalRouteHttpClient.CreateClient(TimeSpan.FromSeconds(10));
    static readonly Regex EnvReferenceRegex = new(@"^\{env:(?<name>[^}]+)\}$", RegexOptions.Compiled);
    static readonly string[] ApiKeyEnvironmentVariables = { "MYDOMAIN_API_KEY", "LITELLM_API_KEY" };

    readonly AppSettings settings;

    public LiteLlmBudgetProvider(AppSettings settings) => this.settings = settings;

    public Uri? Endpoint => ResolveConfig().Endpoint;

    public async Task<BudgetInfo> GetAsync(CancellationToken token = default)
    {
        var (endpoint, configKey) = ResolveConfig();
        if (endpoint is null)
            return Fail("в конфиге OpenCode не найден корректный baseURL для LiteLLM");
        if (!GlobalRouteHttpClient.CanAccess(endpoint))
            return Fail("внешний доступ запрещён (OnlyByProxy без прокси)", endpoint);

        var apiKey = ResolveApiKey(configKey);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return Fail("не найден API-ключ", endpoint);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var response = await Http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
                return Fail($"HTTP {(int)response.StatusCode}", endpoint);

            var body = await response.Content.ReadAsStringAsync(token);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("info", out var info)
                || info.ValueKind != JsonValueKind.Object)
                return Fail("неожиданный ответ", endpoint);

            double? Number(string name)
            {
                if (!info.TryGetProperty(name, out var value)) return null;
                return value.ValueKind switch
                {
                    JsonValueKind.Number => value.GetDouble(),
                    JsonValueKind.String when double.TryParse(value.GetString(), out var parsed) => parsed,
                    _ => null,
                };
            }

            string? Text(string name) =>
                info.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

            DateTime? reset = null;
            var resetText = Text("budget_reset_at");
            if (resetText is not null && DateTimeOffset.TryParse(resetText, out var parsedReset))
            {
                reset = parsedReset.ToLocalTime().DateTime;
            }
            if (Number("spend") is not { } spend || !double.IsFinite(spend))
                return Fail("в ответе нет корректного значения расхода", endpoint);

            return new BudgetInfo
            {
                Spend = spend,
                MaxBudget = Number("max_budget"),
                ResetAt = reset,
                Alias = Text("key_alias"),
                SourceUrl = endpoint.ToString(),
                Provider = "LiteLLM",
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Fail("время ожидания ответа истекло", endpoint);
        }
        catch (HttpRequestException)
        {
            return Fail("не удалось подключиться", endpoint);
        }
        catch (JsonException)
        {
            return Fail("некорректный JSON в ответе", endpoint);
        }
        catch (Exception error) when (error is IOException or FormatException or InvalidOperationException)
        {
            return Fail("не удалось обработать запрос бюджета", endpoint);
        }
    }

    static BudgetInfo Fail(string message, Uri? endpoint = null) => new()
    {
        Error = endpoint is null ? $"LiteLLM: {message}" : $"LiteLLM ({endpoint.AbsoluteUri}): {message}",
        SourceUrl = endpoint?.AbsoluteUri,
        Provider = "LiteLLM",
    };

    public string? ResolveApiKey() => ResolveApiKey(ResolveConfig().Key);

    string? ResolveApiKey(string? configKey)
    {
        var configured = Expand(settings.LiteLLMApiKey);
        if (!string.IsNullOrWhiteSpace(configured)) return configured;

        foreach (var name in ApiKeyEnvironmentVariables)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }

        return Expand(configKey);
    }

    (Uri? Endpoint, string? Key) ResolveConfig()
    {
        var configured = string.Equals(settings.LiteLLMBaseUrl?.Trim().TrimEnd('/'),
            AppSettings.DefaultLiteLLMBaseUrl, StringComparison.OrdinalIgnoreCase)
            ? null : ParseEndpoint(settings.LiteLLMBaseUrl);
        (Uri? Endpoint, string? Key) candidate = default;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(settings.OpenCode.ConfigPath), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            foreach (var section in new[] { ("providers", "settings"), ("provider", "options") })
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty(section.Item1, out var providers)
                    || providers.ValueKind != JsonValueKind.Object) continue;
                foreach (var provider in providers.EnumerateObject())
                {
                    if (provider.Value.ValueKind != JsonValueKind.Object
                        || !provider.Value.TryGetProperty(section.Item2, out var options)
                        || options.ValueKind != JsonValueKind.Object) continue;
                    var endpoint = ParseEndpoint(Expand(Text(options, "baseURL")));
                    if (endpoint is null) continue;
                    var key = Text(options, "apiKey");
                    if (provider.Name.Equals("litellm", StringComparison.OrdinalIgnoreCase))
                        return (endpoint, key);
                    if (endpoint.Equals(configured)
                        || endpoint.AbsolutePath.Split('/').Contains("litellm", StringComparer.OrdinalIgnoreCase)
                        || (Text(provider.Value, "name")?.Contains("LiteLLM", StringComparison.OrdinalIgnoreCase) ?? false))
                        candidate = candidate.Endpoint is null ? (endpoint, key) : candidate;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
        }

        return candidate.Endpoint is null ? (configured, null) : candidate;
    }

    static string? Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static Uri? ParseEndpoint(string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host)
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return null;

        return new Uri(BudgetService.KeyInfoUrl(uri.AbsoluteUri));
    }

    static string? Expand(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var match = EnvReferenceRegex.Match(value.Trim());
        if (!match.Success) return value.Trim();

        var expanded = Environment.GetEnvironmentVariable(match.Groups["name"].Value);
        return string.IsNullOrWhiteSpace(expanded) ? null : expanded.Trim();
    }
}
