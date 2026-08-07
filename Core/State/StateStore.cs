using System.Text.Json;
using System.Text.Json.Nodes;
using GoingDark.Core.Abstractions;
using GoingDark.Core.Diagnostics;

namespace GoingDark.Core.State;

/// <summary>
/// The lighting configuration captured before GOING DARK turned anything off, persisted so
/// <c>--restore</c> works from a fresh process.
/// </summary>
public sealed class SavedState
{
    public DateTime CapturedUtc { get; set; }
    public bool SystemDark { get; set; }
    public string? LastOperation { get; set; }
    public Dictionary<string, SavedBackendState> Backends { get; set; } = new();
}

public sealed class SavedBackendState
{
    public bool Partial { get; set; }
    public string? Note { get; set; }
    public JsonNode? Data { get; set; }
}

public static class StateStore
{
    private const string Src = "State";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static SavedState Load()
    {
        try
        {
            var path = AppPaths.StateFile;
            if (!File.Exists(path)) return new SavedState();
            var state = JsonSerializer.Deserialize<SavedState>(File.ReadAllText(path), JsonOptions);
            return state ?? new SavedState();
        }
        catch (Exception ex)
        {
            DiagLog.Warn(Src, $"could not read saved state ({ex.GetType().Name})");
            return new SavedState();
        }
    }

    public static void Save(SavedState state)
    {
        try
        {
            File.WriteAllText(AppPaths.StateFile, JsonSerializer.Serialize(state, JsonOptions));
            DiagLog.Debug(Src, $"saved state for {state.Backends.Count} backend(s)");
        }
        catch (Exception ex)
        {
            DiagLog.Warn(Src, $"could not write saved state: {ex.Message}");
        }
    }

    public static SavedState FromSnapshots(IEnumerable<BackendSnapshot> snapshots, bool systemDark, string operation)
    {
        var state = new SavedState
        {
            CapturedUtc = DateTime.UtcNow,
            SystemDark = systemDark,
            LastOperation = operation
        };

        foreach (var s in snapshots)
        {
            state.Backends[s.BackendId] = new SavedBackendState
            {
                Partial = s.Partial,
                Note = s.Note,
                Data = s.Data?.DeepClone()
            };
        }
        return state;
    }

    public static BackendSnapshot? ToSnapshot(SavedState state, string backendId) =>
        state.Backends.TryGetValue(backendId, out var saved)
            ? new BackendSnapshot
            {
                BackendId = backendId,
                CapturedUtc = state.CapturedUtc,
                Data = saved.Data?.DeepClone(),
                Partial = saved.Partial,
                Note = saved.Note
            }
            : null;
}
