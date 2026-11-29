using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // The only file that touches HttpClient for muse.ai. One shared handler with
    // cookies off (the caller supplies the Cookie header, so nothing is kept between
    // calls that the caller did not choose) and redirects off (a redirect would carry
    // the cookie somewhere unexamined).
    //
    // Every request wears the browser's headers. They are not decoration: a POST
    // without Sec-Fetch-* is a measured 403 (docs/muse-findings.md).
    internal sealed class MuseHttp : IMuseHttp
    {
        internal const string UserAgent =
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/153.0.0.0 Safari/537.36";
        internal const int MaxResponseBytes = 1 << 20;
        internal const string DefaultBase = "https://muse.ai";

        private static readonly Lazy<HttpClient> Shared = new(() => Build());

        private readonly HttpClient _client;
        private readonly Uri _base;
        private readonly TimeSpan _timeout;

        internal MuseHttp(HttpClient? client = null, string baseUrl = DefaultBase, TimeSpan? timeout = null)
        {
            _client = client ?? Shared.Value;
            _base = new Uri(baseUrl.TrimEnd('/') + "/");
            _timeout = timeout ?? TimeSpan.FromSeconds(20);
        }

        internal static HttpClient Build() => new(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            // No muse.ai auth reply comes near this; a misbehaving endpoint costs an exception, not memory.
            MaxResponseContentBufferSize = MaxResponseBytes,
        }; // the per-call timeout below is the one that applies

        public async Task<MuseHttpResponse> SendAsync(HttpMethod method, string path, string cookieHeader,
            string? bearer, byte[]? jsonBody, CancellationToken ct,
            IReadOnlyDictionary<string, string>? extraHeaders = null)
        {
            using var req = new HttpRequestMessage(method, new Uri(_base, path.TrimStart('/')));
            var origin = _base.GetLeftPart(UriPartial.Authority);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Origin", origin);
            req.Headers.TryAddWithoutValidation("Referer", origin + "/");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            if (extraHeaders is not null)
                foreach (var (name, value) in extraHeaders) req.Headers.TryAddWithoutValidation(name, value);
            if (bearer is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (jsonBody is not null)
            {
                req.Content = new ByteArrayContent(jsonBody);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeout);
            try
            {
                using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
                var body = await resp.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
                var cookies = resp.Headers.TryGetValues("Set-Cookie", out var sc) ? sc.ToArray() : Array.Empty<string>();
                return new MuseHttpResponse((int)resp.StatusCode, body) { SetCookies = cookies };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Our deadline, not the caller's cancellation: say so in a type callers can tell apart.
                throw new TimeoutException($"muse.ai did not answer within {_timeout.TotalSeconds:0} s.");
            }
        }
    }
}
