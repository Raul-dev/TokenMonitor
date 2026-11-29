using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TokenMonitor;

/// <summary>Лимиты подписки ChatGPT/Codex для активного OAuth-аккаунта OpenAI в OpenCode.</summary>
public sealed class ChatGptBudgetProvider : IBudgetProvider
{
    public const string SettingsUsageUrl = "https://chatgpt.com/settings/usage";
    static readonly Uri UsageUrl = new("https://chatgpt.com/backend-api/wham/usage");
    static readonly HttpClient Http = GlobalRouteHttpClient.CreateClient(TimeSpan.FromSeconds(10));

    public Uri Endpoint => UsageUrl;

    public async Task<BudgetInfo> GetAsync(CancellationToken token = default)
    {
        var credential = ReadCredential();
        if (credential is null)
            return Fail("в OpenCode нет активного входа OpenAI через ChatGPT (нужен OAuth, не API-ключ)");
        if (credential.Method == "chatgpt-token-sharing")
            return Fail("Вход ChatGPT активен. Нажмите «считать лимиты», чтобы загрузить их со страницы Usage.");
        if (!GlobalRouteHttpClient.CanAccess(UsageUrl))
            return Fail("внешние запросы запрещены (OnlyByProxy без прокси)");
        if (credential.Expires > 0 && credential.Expires <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            return Fail("токен ChatGPT истёк: запустите OpenCode, чтобы обновить вход");

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Access);
            request.Headers.UserAgent.ParseAdd("TokenMonitor/1.0");
            if (!string.IsNullOrWhiteSpace(credential.AccountId))
                request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", credential.AccountId);

            using var response = await Http.SendAsync(request, token);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return Fail("вход ChatGPT недействителен: обновите его в OpenCode");
            if (response.StatusCode == HttpStatusCode.Forbidden)
                return Fail("ChatGPT отказал в доступе (403): проверьте активный OAuth-вход и тариф аккаунта");
            if (!response.IsSuccessStatusCode)
                return Fail($"ChatGPT ответил {(int)response.StatusCode}");

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            var root = document.RootElement;
            if (!root.TryGetProperty("rate_limit", out var limits) || limits.ValueKind != JsonValueKind.Object)
                return Fail("ChatGPT не вернул лимиты Codex");

            var meters = new List<BudgetMeter>();
            AddWindow(limits, "primary_window", meters);
            AddWindow(limits, "secondary_window", meters);
            var primary = meters.FirstOrDefault(m => m.Label == "нед") ?? meters.FirstOrDefault();
            if (primary is null) return Fail("ChatGPT не вернул процент лимита Codex");

            return new BudgetInfo
            {
                Display = BudgetDisplay.Percent,
                Percent = primary.Percent,
                ResetAt = primary.ResetAt,
                Meters = meters,
                Plan = root.TryGetProperty("plan_type", out var plan) && plan.ValueKind == JsonValueKind.String
                    ? "ChatGPT " + plan.GetString()
                    : "ChatGPT",
                Provider = "ChatGPT Codex",
                SourceUrl = UsageUrl.ToString(),
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Fail("не удалось получить лимиты ChatGPT");
        }
    }

    static void AddWindow(JsonElement limits, string name, List<BudgetMeter> meters)
    {
        if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object
            || !window.TryGetProperty("used_percent", out var used) || used.ValueKind != JsonValueKind.Number)
            return;

        var seconds = window.TryGetProperty("limit_window_seconds", out var duration)
            && duration.ValueKind == JsonValueKind.Number
            && duration.TryGetInt64(out var value) ? value : 0;
        var label = seconds >= 6 * 24 * 3600 ? "нед" : seconds >= 4 * 3600 && seconds <= 6 * 3600 ? "5ч" : "лим";
        var title = label switch { "нед" => "неделя", "5ч" => "5 часов", _ => "лимит" };
        DateTime? reset = null;
        if (window.TryGetProperty("reset_at", out var resetAt)
            && resetAt.ValueKind == JsonValueKind.Number && resetAt.TryGetInt64(out var unix))
        {
            try { reset = DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime; }
            catch (ArgumentOutOfRangeException) { }
        }
        meters.Add(new BudgetMeter(label, title, Math.Clamp(used.GetDouble(), 0, 100), reset, false));
    }

    static ChatGptCredential? ReadCredential()
    {
        var dataDir = Environment.GetEnvironmentVariable("OPENCODE_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            dataDir = Path.Combine(
                string.IsNullOrWhiteSpace(dataHome)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share")
                    : dataHome,
                "opencode");
        }
        var dbPath = Environment.GetEnvironmentVariable("OPENCODE_DB");
        if (string.IsNullOrWhiteSpace(dbPath)) dbPath = Path.Combine(dataDir, "opencode.db");
        if (!File.Exists(dbPath)) return null;

        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 5,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM credential WHERE integration_id = 'openai' AND active = 1 ORDER BY time_updated DESC LIMIT 1";
            var json = command.ExecuteScalar() as string;
            if (json is null) return null;
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "oauth"
                || !root.TryGetProperty("access", out var access) || access.ValueKind != JsonValueKind.String)
                return null;
            var method = root.TryGetProperty("methodID", out var methodId) && methodId.ValueKind == JsonValueKind.String
                ? methodId.GetString() : null;
            if (method is not null && method is not ("chatgpt-browser" or "chatgpt-headless" or "chatgpt-token-sharing"))
                return null;
            var accountId = root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
                && metadata.TryGetProperty("accountID", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString() : null;
            var expires = root.TryGetProperty("expires", out var expiry) && expiry.ValueKind == JsonValueKind.Number
                ? expiry.GetInt64() : 0;
            return new ChatGptCredential(access.GetString()!, accountId, expires, method);
        }
        catch (Exception)
        {
            return null;
        }
    }

    static BudgetInfo Fail(string message) => new()
    {
        Error = message,
        Provider = "ChatGPT Codex",
        SourceUrl = UsageUrl.ToString(),
    };

    sealed record ChatGptCredential(string Access, string? AccountId, long Expires, string? Method);
}
