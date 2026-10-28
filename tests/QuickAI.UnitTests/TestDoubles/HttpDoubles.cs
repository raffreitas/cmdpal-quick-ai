using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace QuickAI.UnitTests.TestDoubles;

/// <summary>An <see cref="HttpMessageHandler"/> that answers with a delegate instead of the network.</summary>
internal sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    public DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : this((request, _) => Task.FromResult(respond(request)))
    {
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        send(request, cancellationToken);
}

/// <summary>Builders for fake HTTP responses.</summary>
internal static class Responses
{
    /// <summary>The terminal success event of the Responses stream.</summary>
    public const string Completed = "data: {\"type\":\"response.completed\"}\n\n";

    /// <summary>A text delta event carrying "partial".</summary>
    public const string Delta = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n";

    public static HttpResponseMessage EventStream(string events) => EventStream(new MemoryStream(Encoding.UTF8.GetBytes(events)));

    public static HttpResponseMessage EventStream(Stream stream)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new("text/event-stream");
        return response;
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status(int status, string body = "") =>
        new((HttpStatusCode)status) { Content = new StringContent(body) };
}

/// <summary>Returns at most <paramref name="chunk"/> bytes per read, to split UTF-8 characters and lines.</summary>
internal sealed class FragmentedStream(byte[] data, int chunk) : MemoryStream(data)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        base.ReadAsync(buffer[..Math.Min(chunk, buffer.Length)], cancellationToken);
}

/// <summary>
/// Serves <paramref name="initial"/>, then blocks until <see cref="HeartbeatAsync"/> writes more
/// or the read is cancelled. Records disposal so tests can prove the transport was closed.
/// </summary>
internal sealed class BlockingStream(string initial) : MemoryStream(Encoding.UTF8.GetBytes(initial))
{
    private readonly Channel<byte[]> _writes = Channel.CreateUnbounded<byte[]>();
    private TaskCompletionSource _nextRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the reader has consumed the initial data and is waiting.</summary>
    public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool WasDisposed { get; private set; }

    /// <summary>Sends an SSE comment and waits until the reader asks for more.</summary>
    public async Task HeartbeatAsync()
    {
        var next = _nextRead;
        await _writes.Writer.WriteAsync(Encoding.UTF8.GetBytes(": heartbeat\n\n"));
        await next.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Position < Length)
        {
            return await base.ReadAsync(buffer, cancellationToken);
        }

        var previous = _nextRead;
        _nextRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
        Blocked.TrySetResult();
        var bytes = await _writes.Reader.ReadAsync(cancellationToken);
        bytes.CopyTo(buffer);
        return bytes.Length;
    }

    protected override void Dispose(bool disposing)
    {
        WasDisposed = true;
        base.Dispose(disposing);
    }
}
