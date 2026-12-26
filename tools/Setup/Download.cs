using System.Net;
using System.Security.Cryptography;

namespace Navislamia.Setup;

public static class Download
{
    // How long a server may stay silent. A download as a whole has no limit: a slow line is not a failure.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { ConnectTimeout = Patience }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("setup");
        return client;
    }

    /// <summary>
    /// Fetches a file, whole or not at all: it takes its name only once complete and, when a digest is given, once it
    /// matches. False when the address does not exist.
    /// </summary>
    public static async Task<bool> TryFetchAsync(string url, string path, string? sha256, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = path + ".partial";
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (response.StatusCode == HttpStatusCode.NotFound) return false;
            response.EnsureSuccessStatusCode();
            await using (var source = await response.Content.ReadAsStreamAsync(cancellation))
            await using (var target = File.Create(partial))
                await CopyAsync(source, target, response.Content.Headers.ContentLength, cancellation);

            if (sha256 is not null && await DigestAsync(partial, cancellation) != sha256)
                throw new SetupException($"{url} does not have the expected SHA-256: it was altered or cut. Nothing was installed.");
            File.Move(partial, path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException
            || exception is TaskCanceledException && !cancellation.IsCancellationRequested)
        {
            throw new SetupException($"Could not download {url}: {exception.Message} "
                + "Check the network, or HTTPS_PROXY behind a proxy.", exception);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    public static async Task<string> DigestAsync(string path, CancellationToken cancellation)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellation));
    }

    private static async Task CopyAsync(Stream source, Stream target, long? length, CancellationToken cancellation)
    {
        var buffer = new byte[1 << 17];
        long done = 0;
        var shown = -1;
        while (true)
        {
            int read;
            using (var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                silence.CancelAfter(Patience);
                try { read = await source.ReadAsync(buffer, silence.Token); }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                {
                    throw new IOException("the server stopped answering");
                }
            }

            if (read == 0) break;
            await target.WriteAsync(buffer.AsMemory(0, read), cancellation);
            done += read;
            // Every tenth, one line each: the same output on a terminal and in a log.
            if (length is not > 0 || (int)(done * 10 / length.Value) is var tenth && tenth == shown) continue;
            shown = (int)(done * 10 / length.Value);
            if (length > 10_000_000 && shown % 2 == 0) Ui.Info($"{shown * 10} % of {length / 1_000_000} MB");
        }

        if (length is not null && done != length) throw new IOException("the connection closed before the end of the file");
    }
}
