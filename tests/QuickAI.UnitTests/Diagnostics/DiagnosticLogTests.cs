using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Models;
using QuickAI.Services.Diagnostics;
using QuickAI.Services.Inference;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Diagnostics;

[TestClass]
public sealed class DiagnosticLogTests
{
    private const string Secret = "private-response-or-error";
    private const string PrivatePrompt = "private-prompt";

    [TestMethod]
    [DataRow(200)]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(429)]
    [DataRow(503)]
    public async Task LogRecordsStagesAndStatusButNoContentOrCredentials(int status)
    {
        using var auth = await AuthFixture.SignedInAsync();
        var log = CreateLog(auth);
        using var http = new HttpClient(new DelegateHandler(_ => status == 200
            ? Responses.EventStream($$"""data: {"type":"response.output_text.delta","delta":"{{Secret}}"}""" + "\n\n" + Responses.Completed)
            : Responses.Status(status, $$"""{"detail":"{{Secret}}"}""")));

        await new OpenAiProvider(http, auth.Service, TimeProvider.System, diagnostics: log)
            .CollectAsync(TestRequests.For(auth.AccountId, PrivatePrompt));

        var text = File.ReadAllText(log.FilePath);
        StringAssert.Contains(text, "event=GenerationStarted");
        StringAssert.Contains(text, "event=TokenAcquired");
        StringAssert.Contains(text, "event=HttpHeadersReceived");
        StringAssert.Contains(text, "status=" + status);
        StringAssert.Contains(text, status == 200 ? "event=GenerationCompleted" : "event=GenerationFailed");
        if (status == 200)
        {
            StringAssert.Contains(text, "event=FirstDeltaReceived");
        }

        foreach (var forbidden in new[] { Secret, PrivatePrompt, "same@example.com", "Bearer", "refresh", "access" })
        {
            Assert.IsFalse(text.Contains(forbidden, StringComparison.Ordinal), $"The log must not contain '{forbidden}'.");
        }
    }

    [TestMethod]
    public async Task ConnectionFailureIsLoggedWithoutTheExceptionMessage()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var log = CreateLog(auth);
        using var http = new HttpClient(new DelegateHandler((_, _) => throw new HttpRequestException("sensitive exception")));

        await new OpenAiProvider(http, auth.Service, TimeProvider.System, diagnostics: log).CollectAsync(TestRequests.For(auth.AccountId));

        var text = File.ReadAllText(log.FilePath);
        StringAssert.Contains(text, "event=HttpRequestStarted");
        StringAssert.Contains(text, "failure=Disconnected");
        Assert.IsFalse(text.Contains("sensitive exception", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task MissingTokenIsLoggedAsAuthenticationBeforeAnyHttpRequest()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var log = CreateLog(auth);
        var request = TestRequests.For(auth.AccountId);
        using var http = new HttpClient(new DelegateHandler(_ => Responses.EventStream(Responses.Completed)));
        await auth.Service.SignOutAsync(request.AccountId);

        await new OpenAiProvider(http, auth.Service, TimeProvider.System, diagnostics: log).CollectAsync(request);

        var text = File.ReadAllText(log.FilePath);
        StringAssert.Contains(text, "event=TokenRequested");
        StringAssert.Contains(text, "failure=Authentication");
        Assert.IsFalse(text.Contains("event=HttpRequestStarted", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ModelRetrievalIsLoggedAndSettingsCanOpenTheLogFolder()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var log = CreateLog(auth);
        using var http = new HttpClient(new DelegateHandler(_ => Responses.Json("""{"models":[]}""")));

        await new OpenAiProvider(http, auth.Service, TimeProvider.System, diagnostics: log).GetModelsAsync(auth.AccountId, default);

        StringAssert.Contains(File.ReadAllText(log.FilePath), "event=ModelsReceived");
        StringAssert.Contains(AccountSettingsContent.Build(auth.Service.Snapshot, diagnosticsDirectory: log.DirectoryPath), "Open diagnostic logs");

        var opened = 0;
        await AccountSettingsContent.SubmitAsync(auth.Service, "{}", """{"action":"logs"}""", openLogs: () => opened++);

        Assert.AreEqual(1, opened);
        Assert.AreEqual(1, auth.Browser.Opens, "Opening logs must not start a sign-in.");
    }

    [TestMethod]
    public void FullLogRotatesToThePreviousFile()
    {
        using var fixture = new AuthFixture();
        var log = CreateLog(fixture);
        log.Write(DiagnosticEvent.ExtensionStarted);
        File.WriteAllText(log.FilePath, new string('x', (int)DiagnosticLog.MaximumFileBytes));

        log.Write(DiagnosticEvent.GenerationFailed, failure: AiFailureKind.Timeout);

        Assert.AreEqual(DiagnosticLog.MaximumFileBytes, new FileInfo(Path.Combine(log.DirectoryPath, "QuickAI.previous.log")).Length);
        StringAssert.Contains(File.ReadAllText(log.FilePath), "failure=Timeout");
    }

    [TestMethod]
    public void UnwritableLogDirectoryIsIgnored()
    {
        using var fixture = new AuthFixture();
        Directory.CreateDirectory(fixture.DirectoryPath);
        var notADirectory = Path.Combine(fixture.DirectoryPath, "file");
        File.WriteAllText(notADirectory, "existing file");

        new DiagnosticLog(notADirectory).Write(DiagnosticEvent.ExtensionStarted);

        Assert.AreEqual("existing file", File.ReadAllText(notADirectory));
    }

    private static DiagnosticLog CreateLog(AuthFixture fixture) => new(Path.Combine(fixture.DirectoryPath, "Diagnostics"));
}
