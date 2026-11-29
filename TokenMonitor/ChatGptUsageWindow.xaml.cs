using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using TokenMonitor.DataProviders;

namespace TokenMonitor;

public partial class ChatGptUsageWindow : Window
{
    const string ReadVisibleText =
        """
        (() => {
            if (location.origin !== "https://chatgpt.com") return null;
            const usageRoute = /(?:^|\/)settings\/usage\/?(?:$|[?#&])/.test(location.pathname + location.hash)
                || /^#settings\/usage(?:$|[?&])/.test(location.hash);
            const usageHeading = [...document.querySelectorAll("h1, h2, [role=heading]")].some(
                heading => heading.getClientRects().length > 0
                    && /^(usage|использование)$/i.test(heading.innerText.trim()));
            return usageRoute || usageHeading ? document.body?.innerText : null;
        })()
        """;

    static readonly Uri UsagePage = new(ChatGptBudgetProvider.SettingsUsageUrl);
    static readonly Regex WindowHeading = new(
        @"(?<short>5[-‑–]hour\s+limit|пятичасовой\s+лимит|5[-‑– ]часовой\s+лимит|лимит\s+на\s+5\s+часов)|(?<weekly>weekly\s+limit|недельный\s+лимит|лимит\s+на\s+неделю)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Percent = new(
        @"(?:(?<left>\b(?:остал(?:ось|ся)|остаток|remaining))|(?<used>\b(?:использовано|израсходовано|used)))?\s*[:—–-]?\s*(?<percent>[0-9]+(?:[.,][0-9]+)?)\s*%(?:\s*(?:(?<left>left|remaining|остал(?:ось|ся))|(?<used>used|использовано|израсходовано))\b)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Countdown = new(
        @"(?:resets\s+in|\bчерез)\s*:?\s*"
        + @"(?:(?<days>[0-9]{1,2})\s*(?:d|д(?:ень|ня|ней|н)?)(?!\p{L})\.?\s*)?"
        + @"(?:(?<hours>[0-9]{1,2})\s*(?:h|ч(?:ас(?:а|ов)?)?)(?!\p{L})\.?\s*)?"
        + @"(?:(?<minutes>[0-9]{1,2})\s*(?:m|м(?:ин(?:ут(?:а|ы)?)?)?)(?!\p{L}))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public BudgetUiModel? Budget { get; private set; }

    public ChatGptUsageWindow()
    {
        InitializeComponent();
        Loaded += InitializeBrowser;
        Closed += (_, _) => UsageBrowser.Dispose();
    }

    async void InitializeBrowser(object sender, RoutedEventArgs e)
    {
        try
        {
            var profile = Path.Combine(SettingsStore.SettingsDir, "ChatGPT-WebView2");
            CoreWebView2EnvironmentOptions? options = null;
            var proxy = GlobalRouteHttpClient.ProxyAddress;
            if (GlobalRouteHttpClient.ProxySettings.Enabled)
            {
                if (proxy is null)
                {
                    UsageStatus.Text = "Встроенный браузер не запущен: настроенный прокси недоступен.";
                    return;
                }
                if (proxy.Scheme == "socks5" && GlobalRouteHttpClient.ProxySettings.Credentials is not null)
                {
                    UsageStatus.Text = "Встроенный браузер не поддерживает SOCKS5 с паролем. Для него нужен HTTP(S)-прокси.";
                    return;
                }
                if (HasBrowserArgumentOverrides())
                {
                    UsageStatus.Text = "Встроенный браузер не запущен: внешние параметры WebView2 могут переопределить прокси.";
                    return;
                }

                options = new CoreWebView2EnvironmentOptions(
                    $"--proxy-server={proxy.GetLeftPart(UriPartial.Authority)} --proxy-bypass-list=<-loopback> "
                    + "--disable-quic --disable-background-networking --force-webrtc-ip-handling-policy=disable_non_proxied_udp");
            }
            else if (!GlobalRouteHttpClient.CanAccess(UsagePage))
            {
                UsageStatus.Text = "Встроенный браузер не запущен: внешний доступ требует прокси.";
                return;
            }

            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile, options: options);
            if (!IsLoaded) return;
            await UsageBrowser.EnsureCoreWebView2Async(environment);
            if (!IsLoaded) return;
            if (proxy is not null)
            {
                UsageBrowser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                var credentials = GlobalRouteHttpClient.ProxySettings.Credentials;
                UsageBrowser.CoreWebView2.BasicAuthenticationRequested += (_, args) =>
                {
                    if (credentials is null || !Uri.TryCreate(args.Uri, UriKind.Absolute, out var address)
                        || address.IdnHost != proxy.IdnHost || address.Port != proxy.Port || address.Scheme != proxy.Scheme)
                        return;
                    args.Response.UserName = credentials.UserName;
                    args.Response.Password = credentials.Password;
                };
                UsageBrowser.CoreWebView2.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
                UsageBrowser.CoreWebView2.NewWindowRequested += (_, args) =>
                {
                    args.Handled = true;
                    if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) && target.Scheme is "https" or "http")
                        UsageBrowser.CoreWebView2.Navigate(target.AbsoluteUri);
                };
            }
            OpenUsageButton.IsEnabled = ReadLimitsButton.IsEnabled = true;
            UsageBrowser.Source = UsagePage;
        }
        catch (Exception) when (!IsLoaded)
        {
        }
        catch (Exception)
        {
            UsageStatus.Text = "Не удалось запустить встроенный браузер. Проверьте установку Microsoft Edge WebView2 Runtime.";
        }
    }

    static bool HasBrowserArgumentOverrides()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")))
            return true;

        const string path = @"SOFTWARE\Policies\Microsoft\Edge\WebView2\AdditionalBrowserArguments";
        using var user = Registry.CurrentUser.OpenSubKey(path);
        using var machine = Registry.LocalMachine.OpenSubKey(path);
        return user?.ValueCount > 0 || machine?.ValueCount > 0;
    }

    void OpenUsage_Click(object sender, RoutedEventArgs e) => UsageBrowser.CoreWebView2.Navigate(UsagePage.AbsoluteUri);

    async void ReadLimits_Click(object sender, RoutedEventArgs e)
    {
        ReadLimitsButton.IsEnabled = false;
        try
        {
            var result = await UsageBrowser.ExecuteScriptAsync(ReadVisibleText);
            if (!IsLoaded) return;
            var text = JsonSerializer.Deserialize<string>(result);
            Budget = text is null ? null : ParseBudget(text, DateTimeOffset.Now);
            if (Budget is not null)
            {
                DialogResult = true;
                return;
            }

            UsageStatus.Text = text switch
            {
                null => "Откройте страницу «Использование» на chatgpt.com и повторите считывание.",
                _ when !WindowHeading.IsMatch(text) => "Заголовки лимитов не найдены. Откройте «Использование» → «Обзор».",
                _ => "Заголовки лимитов найдены, но проценты не распознаны. Дождитесь загрузки карточек лимитов и повторите считывание.",
            };
        }
        catch (Exception)
        {
            if (IsLoaded) UsageStatus.Text = "Не удалось считать страницу. Откройте Usage снова и повторите попытку.";
        }
        finally
        {
            if (IsLoaded) ReadLimitsButton.IsEnabled = true;
        }
    }

    internal static BudgetUiModel? ParseBudget(string text, DateTimeOffset capturedAt)
    {
        var headings = WindowHeading.Matches(text);
        var meters = new List<(string Label, double Left, DateTimeOffset? Reset)>();
        for (var index = 0; index < headings.Count; index++)
        {
            var heading = headings[index];
            var start = heading.Index + heading.Length;
            var end = index + 1 < headings.Count ? headings[index + 1].Index : text.Length;
            var row = text[start..Math.Min(end, start + 160)];
            var percentages = Percent.Matches(row);
            var remaining = percentages.FirstOrDefault(match => match.Groups["left"].Success)
                ?? percentages.FirstOrDefault(match => match.Groups["used"].Success)
                ?? (percentages.Count == 1 ? percentages[0] : null);
            if (remaining is null || !double.TryParse(remaining.Groups["percent"].Value.Replace(',', '.'),
                    NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var left)
                || left is < 0 or > 100)
                continue;
            if (remaining.Groups["used"].Success && !remaining.Groups["left"].Success) left = 100 - left;

            var label = heading.Groups["short"].Success ? "5ч" : "нед";
            if (meters.Any(meter => meter.Label == label)) continue;
            var countdown = Countdown.Match(row);
            var reset = countdown.Groups["days"].Success || countdown.Groups["hours"].Success || countdown.Groups["minutes"].Success
                ? capturedAt.AddDays(Unit("days")).AddHours(Unit("hours")).AddMinutes(Unit("minutes"))
                : (DateTimeOffset?)null;
            meters.Add((label, left, reset));

            int Unit(string name) => int.TryParse(countdown.Groups[name].Value, out var value) ? value : 0;
        }

        if (meters.Count == 0) return null;

        var lowest = meters.Min(meter => meter.Left);
        var severity = lowest <= 10 ? BudgetSeverity.Critical
            : lowest <= 30 ? BudgetSeverity.Warning : BudgetSeverity.Normal;
        var values = string.Join(" · ", meters.Select(meter => $"{meter.Label} {meter.Left:0.#}%"));
        var tooltip = string.Join("\n", meters.Select(meter =>
            $"{meter.Label}: осталось {meter.Left:0.#}%, использовано {100 - meter.Left:0.#}%"
            + (meter.Reset is { } reset ? $" · сброс около {reset:dd.MM HH:mm}" : "")));
        var details = $"Остаток · снимок {capturedAt:dd.MM HH:mm}";
        return new BudgetUiModel(values, details, $"{details}\n{tooltip}", severity);
    }
}
