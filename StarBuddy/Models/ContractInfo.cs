using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace StarBuddy.Models;

public enum ObjectiveAction { Collect, Deliver }

public class ObjectiveInfo
{
    public ObjectiveAction Action    { get; set; }
    public string          Progress  { get; set; } = "";  // e.g. "0/3"
    public string          Commodity { get; set; } = "";  // e.g. "Aluminum"
    public string          Location  { get; set; } = "";  // e.g. "Port Tressler"
    public string          Unit      { get; set; } = "";  // e.g. "SCU"

    [JsonIgnore]
    public bool IsComplete
    {
        get
        {
            var parts = Progress.Split('/');
            return parts.Length == 2
                && int.TryParse(parts[0], out int current)
                && int.TryParse(parts[1], out int total)
                && total > 0 && current >= total;
        }
    }

    /// <summary>
    /// The objective's required quantity — the denominator of <see cref="Progress"/>
    /// (e.g. "0/74" → 74), or 0 when it couldn't be read. Unlike the numerator (how
    /// much is done, which changes as you fly) this total is intrinsic to the contract,
    /// so it's safe to use for identity/dedup. Two same-commodity, same-location hauls
    /// that differ only in quantity are genuinely different contracts.
    /// </summary>
    [JsonIgnore]
    public int TotalAmount
    {
        get
        {
            var parts = Progress.Split('/');
            return parts.Length == 2 && int.TryParse(parts[1], out int total) ? total : 0;
        }
    }

    public override string ToString() =>
        $"{Action} {Progress} {Unit} of {Commodity} {(Action == ObjectiveAction.Collect ? "from" : "to")} {Location}";
}

public class ContractInfo
{
    /// <summary>
    /// Stable identity assigned by <see cref="Services.ContractStore"/> the first
    /// time this contract is stored (the single source of truth keys on it). Unlike
    /// <see cref="ContentId"/> it never changes when the contract's content is
    /// updated by a re-grab or merged with an OCR variant, so other stores (e.g.
    /// the accepted list, cargo boxes) can reference a contract by it permanently.
    /// Empty until the contract has been stored.
    /// </summary>
    public Guid Id { get; set; }

    public string              Title      { get; set; } = "";
    public string              Category   { get; set; } = "";  // e.g. "HAULING - PLANETARY"
    public string              Reward     { get; set; } = "";  // e.g. "84,000"
    public string              ExpiresIn  { get; set; } = "";  // e.g. "2h 3m"
    public string              Faction    { get; set; } = "";  // e.g. "Covalex"
    public List<ObjectiveInfo> Objectives { get; set; } = new();
    public DateTime            DetectedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// The contract's vivid HUD colour (#AARRGGBB), assigned once by
    /// <see cref="Services.ContractStore"/> when it's first stored and kept for the
    /// life of the contract. This is the single source of truth for the colour used
    /// everywhere — accepted commodity lines, cargo boxes, and route-chain entries —
    /// so one contract reads the same colour in every panel.
    /// </summary>
    public string Color { get; set; } = "";

    /// <summary>
    /// Canonical stop names (see <see cref="Services.Starmap.ResolveName"/>) the user
    /// has folded "Done" on the accepted HUD, hiding that stop's commodity lines to
    /// keep the panel short. Display-only — it never changes the objectives — but it
    /// IS persisted with the contract so the fold survives restarts. A stop folds when
    /// every contract contributing objectives there has it marked done; toggling it
    /// adds/removes the canonical name across all those contracts. Preserved through
    /// re-grab merges like <see cref="Color"/>.
    /// </summary>
    public HashSet<string> DoneLocations { get; set; } = new();

    [JsonIgnore]
    public bool IsEmpty => string.IsNullOrEmpty(Title);

    /// <summary>
    /// Numeric reward parsed from the OCR'd <see cref="Reward"/> string
    /// (e.g. "323,500" → 323500), or 0 when none was read.
    /// </summary>
    [JsonIgnore]
    public long RewardValue
    {
        get
        {
            var digits = new string((Reward ?? "").Where(char.IsDigit).ToArray());
            return long.TryParse(digits, out var v) ? v : 0;
        }
    }

    /// <summary>
    /// The identifying fields needed to match this contract back to its in-game
    /// listing that are missing or failed to parse — "Name", "Reward" and/or
    /// "Pickup". Empty when the contract is fully identifiable. Drives both the
    /// route-finder skip and the debug panel's red parse warning.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> MissingIdentifiers
    {
        get
        {
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(Title)) missing.Add("Name");
            if (RewardValue <= 0)                 missing.Add("Reward");
            if (!CollectObjectives.Any(o => !string.IsNullOrWhiteSpace(o.Location)))
                missing.Add("Pickup");
            return missing;
        }
    }

    /// <summary>
    /// True only when the contract carries enough to be matched back to its in-game
    /// listing: a <see cref="Title"/> (name), a numeric <see cref="Reward"/>, and at
    /// least one Collect objective with a pickup <see cref="ObjectiveInfo.Location"/>.
    /// The route finder skips any contract that fails this — without all three the
    /// chain can only show an unidentifiable stub (e.g. "Senior" with no price) the
    /// player can't locate in the contract manager.
    /// </summary>
    [JsonIgnore]
    public bool IsRouteable => MissingIdentifiers.Count == 0;

    /// <summary>
    /// Deterministic content hash derived from the contract's stable content.
    /// Same contract content always produces the same value regardless of when it
    /// was scanned. Fields used: Title + Faction + each objective's
    /// Action/Commodity/Location/Unit/TotalAmount. The objective <em>total</em> is
    /// included so two same-title, same-pickup hauls of the same commodities that
    /// differ only in quantity hash differently; the <em>progress</em> numerator is
    /// excluded because it changes as you complete objectives. Used by the store to
    /// recognise a re-grab of a contract it already holds; <see cref="Id"/> is the
    /// stable key.
    /// </summary>
    [JsonIgnore]
    public Guid ContentId => ComputeId();

    private Guid ComputeId()
    {
        // Build a canonical string from the fields that uniquely identify a contract
        // but don't change during play. Sorted objectives so order doesn't matter.
        var parts = new List<string> { Title.Trim(), Faction.Trim() };
        parts.AddRange(
            Objectives
                .Select(o => $"{o.Action}:{o.Commodity.Trim()}:{o.Location.Trim()}:{o.Unit.Trim()}:{o.TotalAmount}")
                .OrderBy(s => s));   // sort so objective order in OCR doesn't affect the hash

        var canonical = string.Join("|", parts).ToUpperInvariant();
        var hash      = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));

        // Take the first 16 bytes and stamp it as a version-4-ish Guid
        var guidBytes = hash[..16];
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x40);  // version 4
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);  // variant
        return new Guid(guidBytes);
    }

    [JsonIgnore]
    public IEnumerable<ObjectiveInfo> CollectObjectives =>
        Objectives.Where(o => o.Action == ObjectiveAction.Collect);

    [JsonIgnore]
    public IEnumerable<ObjectiveInfo> DeliverObjectives =>
        Objectives.Where(o => o.Action == ObjectiveAction.Deliver);
}
