using System.Diagnostics;
using System.Net.Http.Headers;

namespace Yaparr.Chat;

/// <summary>
/// How fast this connection can send, found by uploading to a speed test server on the internet (see <see cref="ChatNodeOptions.UploadTestUrl"/>):
/// any address that takes a POST of any size and answers. Only random bytes are sent, with nothing that says who or what is asking beyond the
/// address they come from.
/// </summary>
internal static class WebUploadTest
{
    /// <summary>The first upload; on a line that sends it in under a second, a bigger one follows, aimed at about two seconds.</summary>
    internal const int FirstBytes = 1_000_000, MostBytes = 10_000_000;
    /// <summary>Each try gets this long. Cloudflare now and then takes an upload and never answers, so a second try is made on a new connection.</summary>
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(12);
    private const int Tries = 2;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Bytes a second, or null if the server could not be reached, refused, or both tries took too long. When only the first upload ever gets
    /// through, the speed it showed is the answer. <paramref name="log"/> is told why a try failed.
    /// </summary>
    public static async Task<long?> MeasureAsync(Uri url, CancellationToken ct, Action<string>? log = null, TimeSpan? giveUpAfter = null)
    {
        var allowed = giveUpAfter ?? GiveUpAfter;
        long? fromFirstUpload = null;
        for (int attempt = 1; attempt <= Tries; attempt++)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(allowed);
            try
            {
                // The first request opens the connection, so that the handshake is not counted; the second says how long an answer takes by itself.
                await PostAsync(url, 0, limit.Token).ConfigureAwait(false);
                var idle = await PostAsync(url, 0, limit.Token).ConfigureAwait(false);

                var took = await PostAsync(url, FirstBytes, limit.Token).ConfigureAwait(false);
                fromFirstUpload = Rate(FirstBytes, took, idle);
                if (took >= TimeSpan.FromSeconds(1)) return fromFirstUpload;

                int bytes = (int)Math.Clamp(FirstBytes * 2 / Math.Max(0.001, took.TotalSeconds), FirstBytes, MostBytes);
                took = await PostAsync(url, bytes, limit.Token).ConfigureAwait(false);
                return Rate(bytes, took, idle);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                log?.Invoke($"upload test try {attempt} of {Tries}: {(ex is OperationCanceledException ? $"no answer within {allowed.TotalSeconds:0.#} seconds" : ex.Message)}");
                // A server that says no (too many requests, say) is not asked again right away.
                if (ex is HttpRequestException { StatusCode: not null }) break;
            }
        }
        return fromFirstUpload;
    }

    // Less the wait for the answer, but never taking off more than half: on a very fast line the two are much alike.
    private static long Rate(int bytes, TimeSpan took, TimeSpan idle)
    {
        double seconds = Math.Max((took - idle).TotalSeconds, took.TotalSeconds / 2);
        return (long)Math.Clamp(bytes / Math.Max(0.001, seconds), 16 * 1024, 200L * 1024 * 1024);
    }

    private static async Task<TimeSpan> PostAsync(Uri url, int bytes, CancellationToken ct)
    {
        var body = new byte[bytes];
        Random.Shared.NextBytes(body);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var watch = Stopwatch.StartNew();
        using var response = await Http.PostAsync(url, content, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return watch.Elapsed;
    }
}
