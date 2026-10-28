using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuickAI.Models;

namespace QuickAI.Services.Inference;

/// <summary>
/// Minimal Server-Sent Events reader for the Responses stream. Yields the <c>data</c>
/// of each event; comments and other fields (<c>event</c>, <c>id</c>, <c>retry</c>) are ignored.
/// </summary>
/// <remarks>See https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation.</remarks>
internal static class SseReader
{
    /// <summary>Upper bound for one line plus the event being assembled, so a malformed peer cannot exhaust memory.</summary>
    internal const int MaxEventLength = 1_048_576;

    private const int BufferSize = 4096;

    public static async IAsyncEnumerable<string> ReadAsync(Stream stream, TimeProvider clock, TimeSpan idleTimeout,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var bytes = new byte[BufferSize];
        // A multi-byte character split across reads can make one read decode to more chars than bytes.
        var chars = new char[Encoding.UTF8.GetMaxCharCount(BufferSize)];
        var decoder = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetDecoder();
        var parser = new EventParser();

        while (true)
        {
            var count = await ReadWithIdleTimeoutAsync(stream, bytes, clock, idleTimeout, cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                // End of stream. A pending, unterminated event is discarded: it cannot establish completion.
                yield break;
            }

            var length = decoder.GetChars(bytes, 0, count, chars, 0);
            for (var i = 0; i < length; i++)
            {
                if (parser.Accept(chars[i]) is { } data)
                {
                    yield return data;
                }
            }
        }
    }

    private static async Task<int> ReadWithIdleTimeoutAsync(Stream stream, byte[] buffer, TimeProvider clock, TimeSpan idleTimeout,
        CancellationToken cancellationToken)
    {
        using var idle = new CancellationTokenSource(idleTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, idle.Token);
        try
        {
            return await stream.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiException(new(AiFailureKind.Timeout));
        }
    }

    /// <summary>Assembles events one character at a time. CR, LF and CRLF all end a line.</summary>
    private sealed class EventParser
    {
        private const string DataField = "data:";
        private readonly StringBuilder _line = new();
        private readonly StringBuilder _data = new();
        private bool _skipNextLineFeed;

        /// <returns>The event data when <paramref name="character"/> completes an event; otherwise <c>null</c>.</returns>
        public string? Accept(char character)
        {
            if (_skipNextLineFeed && character == '\n')
            {
                // Second half of a CRLF pair.
                _skipNextLineFeed = false;
                return null;
            }

            _skipNextLineFeed = character == '\r';
            if (character is not ('\r' or '\n'))
            {
                _line.Append(character);
                EnsureWithinLimit();
                return null;
            }

            // A blank line dispatches the event; any other line is a field.
            return _line.Length == 0 ? DispatchEvent() : ProcessField();
        }

        private string? DispatchEvent()
        {
            if (_data.Length == 0)
            {
                return null;
            }

            // Data lines are joined with '\n'; drop the one after the last line.
            var data = _data.ToString(0, _data.Length - 1);
            _data.Clear();
            return data;
        }

        private string? ProcessField()
        {
            var line = _line.ToString();
            _line.Clear();
            if (line.StartsWith(DataField, StringComparison.Ordinal))
            {
                var value = line.AsSpan(DataField.Length);
                if (value.StartsWith(' '))
                {
                    value = value[1..];
                }

                _data.Append(value).Append('\n');
                EnsureWithinLimit();
            }

            return null;
        }

        private void EnsureWithinLimit()
        {
            if (_line.Length + _data.Length > MaxEventLength)
            {
                throw new AiException(new(AiFailureKind.Protocol));
            }
        }
    }
}
