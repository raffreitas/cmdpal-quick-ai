using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using QuickAI.Models;

namespace QuickAI.Services.Inference;

internal sealed class ModelPreferences(string path)
{
    private readonly object _gate = new();
    private Dictionary<string, string>? _choices;

    public AiModel? Select(string accountId, AiModel[] models)
    {
        lock (_gate)
        {
            Load();
            return (_choices!.TryGetValue(accountId, out var id) ? models.FirstOrDefault(x => x.Id == id) : null) ?? models.FirstOrDefault();
        }
    }

    public void Save(string accountId, string modelId)
    {
        lock (_gate)
        {
            Load();
            _choices![accountId] = modelId;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(_choices, InferenceJsonContext.Default.DictionaryStringString));
                File.Move(temporary, path, overwrite: true);
            }
            catch (IOException) { } // Selection still applies for this process.
            catch (UnauthorizedAccessException) { }
        }
    }

    private void Load()
    {
        if (_choices is not null) return;
        try { _choices = File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), InferenceJsonContext.Default.DictionaryStringString) : null; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        _choices ??= new(StringComparer.Ordinal);
    }
}
