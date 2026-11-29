using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Serilog;
using TokenMonitor.Proxy;

namespace TokenMonitor
{
    public static class GlobalRouteHttpClient
    {
        public static bool OnlyByProxy { get; private set; }

        public static ProxySettings ProxySettings { get; set; } = new();

        public static async Task InitializeAsync()
        {
            if (ProxySettings.Enabled) return;
            using var geoClient = CreateClient(TimeSpan.FromSeconds(5));

            // 2. Ставим стандартный User-Agent обычного браузера (Chrome)
            geoClient.DefaultRequestHeaders.Clear();
            geoClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            geoClient.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/json");

            try
            {

                var countryCode = (await geoClient.GetStringAsync("https://ipinfo.io/country")).Trim();

                Log.Information("[GeoIP] Публичный IP определён. Код страны: {Code}", countryCode);

                var restricted = new[] { "RU", "IR", "KP", "CU", "VE", "BY" };
                OnlyByProxy = restricted.Contains(countryCode, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Log.Warning("[GeoIP] Не удалось определить гео-положение: {ErrorType}", ex.GetType().Name);
            }
        }

        public static bool CanMakeExternalRequests() =>
            ProxySettings.Enabled ? ProxyAddress is not null : !OnlyByProxy;

        public static Uri? ProxyAddress => GetProxyAddress(ProxySettings);

        static Uri? GetProxyAddress(ProxySettings settings) =>
            settings.Enabled && settings.Port > 0 && !string.IsNullOrWhiteSpace(settings.Host)
                && settings.Scheme is "http" or "https" or "socks5"
                    ? new UriBuilder(settings.Scheme, settings.Host, settings.Port).Uri
                    : null;

        public static bool RequiresExternalAccess(Uri uri) => !IsInternalUri(uri);

        public static bool CanAccess(Uri uri) => !RequiresExternalAccess(uri) || CanMakeExternalRequests();

        static bool IsInternalUri(Uri uri)
        {
            if (!uri.IsAbsoluteUri) return true;

            var host = uri.Host;
            if (string.IsNullOrWhiteSpace(host)) return true;

            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || host.Equals("::1", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".loc", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return IPAddress.TryParse(host, out var address) && IsPrivateAddress(address);
        }

        static bool IsPrivateAddress(IPAddress address)
        {
            if (IPAddress.IsLoopback(address)) return true;

            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var bytes = address.GetAddressBytes();
                return bytes[0] == 10
                    || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                    || (bytes[0] == 192 && bytes[1] == 168)
                    || (bytes[0] == 169 && bytes[1] == 254);
            }

            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal;
            }

            return false;
        }

        public static HttpClient CreateClient(TimeSpan timeout) =>
            new(new RouteHandler(ProxySettings)) { Timeout = timeout };

        sealed class RouteHandler : HttpMessageHandler
        {
            readonly HttpMessageInvoker direct;
            readonly HttpMessageInvoker? viaProxy;
            readonly bool proxyRequired;

            public RouteHandler(ProxySettings settings)
            {
                proxyRequired = settings.Enabled;
                direct = new HttpMessageInvoker(new SocketsHttpHandler
                {
                    AutomaticDecompression = DecompressionMethods.All,
                    ConnectTimeout = TimeSpan.FromSeconds(5),
                    UseProxy = !proxyRequired,
                    AllowAutoRedirect = !proxyRequired,
                });

                if (GetProxyAddress(settings) is { } address)
                {
                    viaProxy = new HttpMessageInvoker(new SocketsHttpHandler
                    {
                        AutomaticDecompression = DecompressionMethods.All,
                        ConnectTimeout = TimeSpan.FromSeconds(5),
                        Proxy = new WebProxy(address) { Credentials = settings.Credentials },
                    });
                }
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri is { } uri && RequiresExternalAccess(uri))
                {
                    if (viaProxy is not null) return viaProxy.SendAsync(request, cancellationToken);
                    if (proxyRequired || OnlyByProxy)
                        throw new HttpRequestException("Внешний доступ запрещён: нет рабочего прокси.");
                }

                return direct.SendAsync(request, cancellationToken);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    direct.Dispose();
                    viaProxy?.Dispose();
                }
                base.Dispose(disposing);
            }
        }
    }
}
