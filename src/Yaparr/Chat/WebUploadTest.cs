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
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(20);
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Bytes a second, or null if the server could not be reached, refused, or the upload took too long.</summary>
    public static async Task<long?> MeasureAsync(Uri url, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(GiveUpAfter);
        try
        {
            // The first request opens the connection, so that the handshake is not counted; the second says how long an answer takes by itself.
            await PostAsync(url, 0, limit.Token).ConfigureAwait(false);
            var idle = await PostAsync(url, 0, limit.Token).ConfigureAwait(false);

            int bytes = FirstBytes;
            var took = await PostAsync(url, bytes, limit.Token).ConfigureAwait(false);
            if (took < TimeSpan.FromSeconds(1))
            {
                bytes = (int)Math.Clamp(FirstBytes * 2 / Math.Max(0.001, took.TotalSeconds), FirstBytes, MostBytes);
                took = await PostAsync(url, bytes, limit.Token).ConfigureAwait(false);
            }
            // Less the wait for the answer, but never taking off more than half: on a very fast line the two are much alike.
            double seconds = Math.Max((took - idle).TotalSeconds, took.TotalSeconds / 2);
            return (long)Math.Clamp(bytes / Math.Max(0.001, seconds), 16 * 1024, 200L * 1024 * 1024);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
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
