using System.IO;
using System.Text.Json;

namespace StarBuddy.Services;

/// <summary>
/// The player's current location, read from the MAPS-screen breadcrumb (see
/// <see cref="ContractReader.TryParseCurrentLocation"/>) and resolved against the
/// starmap. A single string, persisted under %LocalAppData%\StarBuddy\ so it
/// survives a restart. Used by the route finder's "Here" filter to keep only
/// routes that start where the player is.
/// </summary>
public sealed class CurrentLocationStore
{
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StarBuddy", "location.json");

    /// <summary>The current location's canonical name, or null when unknown.</summary>
    public string? Current { get; private set; }

    private sealed record Saved(string Location);

    /// <summary>Records the current location (null/blank clears it), then persists.</summary>
    public void Set(string? location)
    {
        Current = string.IsNullOrWhiteSpace(location) ? null : location.Trim();
        Save();
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return;
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(StorePath));
            Current = string.IsNullOrWhiteSpace(saved?.Location) ? null : saved!.Location;
            Logger.Info($"CurrentLocationStore: loaded '{Current}'");
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    private void Save()
    {
        try
        {
            if (Current is null)
            {
                if (File.Exists(StorePath)) File.Delete(StorePath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(new Saved(Current)));
        }
        catch (Exception ex) { Logger.Error(ex); }
    }
}
