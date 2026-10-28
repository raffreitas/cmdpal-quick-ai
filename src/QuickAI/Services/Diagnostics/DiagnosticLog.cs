using System;
using System.Globalization;
using System.IO;
using QuickAI.Models;

namespace QuickAI.Services.Diagnostics;

internal enum DiagnosticEvent
{
    ExtensionStarted, ResponsePageOpened, GenerationBlocked, GenerationStarted,
    ModelsRequested, ModelsReceived, ModelsFailed, TokenRequested, TokenAcquired,
    HttpRequestStarted, HttpHeadersReceived, StreamOpened, FirstDeltaReceived,
    GenerationCompleted, GenerationFailed, OperationCancelled, LogsOpened,
    UnexpectedContentType,
}

internal enum ResponseFormat { Missing, EventStream, Json, Html, Text, Other }

// Only fixed events and numeric/enum metadata are accepted. No free-form text,
// exception, request, response, account label or credential can enter the log.
internal sealed class DiagnosticLog(string directoryPath)
{
    private readonly object _gate = new();
    internal const long MaximumFileBytes = 262_144;
    public string DirectoryPath { get; } = directoryPath;
    public string FilePath => Path.Combine(DirectoryPath, "QuickAI.log");

    public void Write(DiagnosticEvent name, Guid operation = default, int? status = null,
        AiFailureKind? failure = null, long? elapsedMilliseconds = null, ResponseFormat? format = null)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.UtcNow:O} event={name} operation={operation:N} status={status} failure={failure} elapsed_ms={elapsedMilliseconds} format={format}\n");
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length >= MaximumFileBytes)
                    File.Move(FilePath, Path.Combine(DirectoryPath, "QuickAI.previous.log"), overwrite: true);
                File.AppendAllText(FilePath, line);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static ResponseFormat ClassifyContentType(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        null => ResponseFormat.Missing,
        "text/event-stream" => ResponseFormat.EventStream,
        "application/json" => ResponseFormat.Json,
        "text/html" => ResponseFormat.Html,
        "text/plain" => ResponseFormat.Text,
        _ => ResponseFormat.Other,
    };
}
