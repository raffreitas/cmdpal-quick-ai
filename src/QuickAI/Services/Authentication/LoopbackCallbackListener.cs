using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace QuickAI.Services.Authentication;

internal interface ICallbackListener : IDisposable
{
    Uri RedirectUri { get; }
    Task<OAuthCallback> WaitAsync(OAuthAttempt attempt, CancellationToken cancellationToken);
}

internal sealed partial class LoopbackCallbackListener : ICallbackListener
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public LoopbackCallbackListener()
    {
        _listener.Start();
        RedirectUri = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/auth/callback");
    }

    public Uri RedirectUri { get; }

    public async Task<OAuthCallback> WaitAsync(OAuthAttempt attempt, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var stream = client.GetStream();
                var headers = await ReadHeadersAsync(stream, requestTimeout.Token).ConfigureAwait(false);
                var lineEnd = headers.IndexOf("\r\n", StringComparison.Ordinal);
                var parts = (lineEnd < 0 ? headers : headers[..lineEnd]).Split(' ');
                var query = parts.Length == 3 && parts[0] == "GET" && parts[2] == "HTTP/1.1" ? OAuthCallback.ParseQuery(parts[1]) : null;
                if (query is null || !query.TryGetValue("state", out var state) || !attempt.MatchesState(state))
                {
                    await ReplyAsync(stream, "400 Bad Request", "This callback is not valid for the pending sign-in.", requestTimeout.Token).ConfigureAwait(false);
                    continue;
                }

                OAuthCallback callback;
                try
                {
                    callback = OAuthCallback.Validate(query, attempt);
                }
                catch (AuthenticationException)
                {
                    await ReplyAsync(stream, "400 Bad Request", "Sign-in could not be completed. Return to Quick AI.", requestTimeout.Token).ConfigureAwait(false);
                    throw;
                }

                await ReplyAsync(stream, "200 OK", "Sign-in response received. You can close this tab and return to Quick AI.", requestTimeout.Token).ConfigureAwait(false);
                return callback;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A slow local connection must not consume the OAuth attempt.
            }
            catch (IOException)
            {
                // Ignore incomplete requests; the browser may retry its connection.
            }
        }
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var bytes = new byte[16 * 1024];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("Incomplete callback.");
            }

            count += read;
            if (count >= 4 && bytes[count - 4] == '\r' && bytes[count - 3] == '\n' && bytes[count - 2] == '\r' && bytes[count - 1] == '\n')
            {
                return Encoding.ASCII.GetString(bytes, 0, count);
            }
        }

        throw new IOException("Callback headers exceed the limit.");
    }

    private static Task ReplyAsync(NetworkStream stream, string status, string message, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(message);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
        return stream.WriteAsync(Combine(header, body), cancellationToken).AsTask();
    }

    private static byte[] Combine(byte[] header, byte[] body)
    {
        var result = new byte[header.Length + body.Length];
        header.CopyTo(result, 0);
        body.CopyTo(result, header.Length);
        return result;
    }

    public void Dispose() => _listener.Stop();
}
