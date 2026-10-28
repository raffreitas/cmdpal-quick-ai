using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Models;
using QuickAI.Services.Inference;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Inference;

[TestClass]
public sealed class SseReaderTests
{
    private static readonly string[] FirstAndSecond = ["first", "second"];
    private static readonly string[] AAndB = ["a", "b"];
    private static readonly string[] SpaceVariants = ["no space", " two spaces"];

    [TestMethod]
    public async Task EachBlankLineEndsOneEvent()
    {
        var events = await ReadAsync("data: first\n\ndata: second\n\n");

        CollectionAssert.AreEqual(FirstAndSecond, events);
    }

    [TestMethod]
    [DataRow("\n", DisplayName = "LF")]
    [DataRow("\r", DisplayName = "CR")]
    [DataRow("\r\n", DisplayName = "CRLF")]
    public async Task AnyLineTerminatorIsAccepted(string newline)
    {
        var events = await ReadAsync("data: a" + newline + newline + "data: b" + newline + newline);

        CollectionAssert.AreEqual(AAndB, events);
    }

    [TestMethod]
    public async Task MultipleDataLinesAreJoinedWithLineFeeds()
    {
        var events = await ReadAsync("data: line one\ndata: line two\n\n");

        Assert.AreEqual("line one\nline two", events.Single());
    }

    [TestMethod]
    public async Task OnlyOneLeadingSpaceIsRemovedFromData()
    {
        var events = await ReadAsync("data:no space\n\ndata:  two spaces\n\n");

        CollectionAssert.AreEqual(SpaceVariants, events);
    }

    [TestMethod]
    public async Task CommentsAndOtherFieldsAreIgnored()
    {
        var events = await ReadAsync(": keep-alive\nevent: message\nid: 7\nretry: 1000\ndata: payload\n\n");

        Assert.AreEqual("payload", events.Single());
    }

    [TestMethod]
    public async Task EventWithoutDataIsNotYielded()
    {
        var events = await ReadAsync("event: ping\n\n: comment\n\n");

        Assert.IsEmpty(events);
    }

    [TestMethod]
    public async Task UnterminatedEventAtEndOfStreamIsDiscarded()
    {
        var events = await ReadAsync("data: complete\n\ndata: cut off");

        Assert.AreEqual("complete", events.Single());
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task MultiByteCharactersSplitAcrossReadsAreDecoded(int chunk)
    {
        var events = await ReadAsync("data: ação 🚀\r\n\r\n", chunk);

        Assert.AreEqual("ação 🚀", events.Single());
    }

    [TestMethod]
    public async Task CharacterSplitAtTheBufferBoundaryDoesNotOverflowTheDecoder()
    {
        // The first 4096-byte read ends with 3 of the emoji's 4 bytes. The second read then
        // decodes the emoji (2 chars) plus 4095 ASCII bytes: 4097 chars from 4096 bytes.
        var text = "data: " + new string('a', 4087) + "🚀" + new string('b', 4100) + "\n\n";

        var events = await ReadAsync(text, chunk: 4096);

        Assert.AreEqual(new string('a', 4087) + "🚀" + new string('b', 4100), events.Single());
    }

    [TestMethod]
    public async Task InvalidUtf8IsRejected()
    {
        var bytes = new byte[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a', (byte)':', 0xFF, (byte)'\n', (byte)'\n' };

        await Assert.ThrowsAsync<DecoderFallbackException>(() => ReadAsync(new MemoryStream(bytes)));
    }

    [TestMethod]
    public async Task OversizedEventIsRejectedAsProtocolFailure()
    {
        var text = "data: " + new string('x', SseReader.MaxEventLength + 1) + "\n\n";

        var error = await Assert.ThrowsExactlyAsync<AiException>(() => ReadAsync(text));

        Assert.AreEqual(AiFailureKind.Protocol, error.Failure.Kind);
    }

    [TestMethod]
    public async Task SilenceLongerThanTheIdleTimeoutIsATimeout()
    {
        var clock = new ManualClock();
        using var stream = new BlockingStream("data: first\n\n");
        var events = new List<string>();
        var read = Task.Run(async () =>
        {
            await foreach (var data in SseReader.ReadAsync(stream, clock, TimeSpan.FromMinutes(2), CancellationToken.None))
            {
                events.Add(data);
            }
        });
        await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromMinutes(2));

        var error = await Assert.ThrowsExactlyAsync<AiException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(AiFailureKind.Timeout, error.Failure.Kind);
        Assert.AreEqual("first", events.Single());
    }

    private static Task<List<string>> ReadAsync(string text, int chunk = 4096) =>
        ReadAsync(new FragmentedStream(Encoding.UTF8.GetBytes(text), chunk));

    private static async Task<List<string>> ReadAsync(Stream stream)
    {
        var events = new List<string>();
        await foreach (var data in SseReader.ReadAsync(stream, TimeProvider.System, TimeSpan.FromSeconds(30), CancellationToken.None))
        {
            events.Add(data);
        }

        return events;
    }
}
