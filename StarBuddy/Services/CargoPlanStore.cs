namespace StarBuddy.Services;

using System.IO;
using System.Text.Json;
using StarBuddy.Models;

/// <summary>
/// Persists the cargo planner's <em>placed clones</em>: the palette holds one
/// template box per delivery (commodity/contract/destination), and the user
/// clones a template into the hold layout as many times as they need. Each clone
/// is stored as a placement (its template <see cref="CargoBox.Key"/> plus where it
/// was dropped); the commodity/colour/SCU are always re-derived from the accepted
/// contracts, so contract changes, completions and re-grabs reconcile
/// automatically — a clone whose template no longer exists is simply dropped.
/// Mirrors the Save/Load/Clear pattern in <see cref="AcceptedContractStore"/>.
/// </summary>
public class CargoPlanStore
{
    private record Placement(string Key, double X, double Y, double Angle = 0);

    private List<Placement> _placements = new();

    private static readonly string SavePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StarBuddy", "cargo.json");

    /// <summary>
    /// Builds a placed clone box for every saved placement, copying the look from
    /// its matching template (by Key); placements with no current template (the
    /// contract is gone) are ignored.
    /// </summary>
    public List<CargoBox> Materialize(IEnumerable<CargoBox> templates)
    {
        var byKey  = templates.GroupBy(t => t.Key).ToDictionary(g => g.Key, g => g.First());
        var clones = new List<CargoBox>();
        foreach (var p in _placements)
        {
            if (!byKey.TryGetValue(p.Key, out var t)) continue;
            clones.Add(new CargoBox
            {
                Key            = t.Key,
                Commodity      = t.Commodity,
                ContractTitle  = t.ContractTitle,
                ContractReward = t.ContractReward,
                Scu            = t.Scu,
                Color          = t.Color,
                Placed         = true,
                X              = p.X,
                Y              = p.Y,
                Angle          = p.Angle,
            });
        }
        return clones;
    }

    /// <summary>Captures every placed clone and persists the whole layout.</summary>
    public void SaveLayout(IEnumerable<CargoBox> boxes)
    {
        _placements = boxes.Where(b => b.Placed)
            .Select(b => new Placement(b.Key, b.X, b.Y, b.Angle))
            .ToList();
        Save();
    }

    public void Clear()
    {
        _placements.Clear();
        try { File.Delete(SavePath); } catch (IOException) { }
        Logger.Info("CargoPlanStore: cleared");
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SavePath)!);
            File.WriteAllText(SavePath, JsonSerializer.Serialize(_placements));
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(SavePath)) return;
            var loaded = JsonSerializer.Deserialize<List<Placement>>(
                File.ReadAllText(SavePath));
            if (loaded is not null) _placements = loaded;
            Logger.Info($"CargoPlanStore: loaded {_placements.Count} placement(s) from disk");
        }
        catch (Exception ex) { Logger.Error(ex); }
    }
}
