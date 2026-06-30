using System.Drawing;
using System.Text.RegularExpressions;
using StarBuddy.Models;

namespace StarBuddy.Services;

/// <summary>
/// Parses OCR output from a Star Citizen contract screen into a ContractInfo.
///
/// ── HOW TO UPDATE THESE RULES ────────────────────────────────────────────
/// The game is in alpha; screens change between patches. All detection rules
/// are constants or small methods, clearly labeled below.
/// When something breaks after a patch:
///   1. Take a new screenshot and trigger a grab — the log shows every OCR
///      line with its x/y pixel position.
///   2. Find the relevant rule below and update it to match the new text/layout.
/// ─────────────────────────────────────────────────────────────────────────
/// </summary>
public static class ContractReader
{
    // ── CONTEXT DETECTION ─────────────────────────────────────────────────
    // We're on ContractExploration when all four tabs are visible.

    private static readonly string[] ContractTabMarkers =
        ["OFFERS", "ACCEPTED", "HISTORY", "BEACONS"];

    // ── COLUMN LAYOUT ─────────────────────────────────────────────────────
    // The MobiGlas contract screen has three visual columns:
    //   Left panel  (contract list)   — lower X values
    //   Detail panel (title/desc)     — mid X values
    //   Objectives panel              — higher X values
    //
    // We anchor these dynamically on each scan using known landmark lines:
    //   • "Contract Availability" label  → marks the detail panel X
    //   • "PRIMARY OBJECTIVES" header    → marks the objectives panel X
    //
    // X_TOLERANCE: how far left of the landmark a line can be and still count
    // as part of that column. Increase if lines are getting filtered out.

    private const float X_TOLERANCE = 80f;

    // ── CATEGORY DETECTION ────────────────────────────────────────────────
    // Left-panel category headers. Add new ones as the game adds them.

    private static readonly string[] KnownCategories =
    [
        "HAULING - PLANETARY",
        "HAULING - LOCAL",
        "COLLECTION",
        "COMBAT",
        "INVESTIGATION",
        "ESCORT",
        "MINING",
        "SALVAGE",
    ];

    // ── REWARD ────────────────────────────────────────────────────────────
    // The reward line is near the top-right of the detail panel.
    // OCR often misreads ≈ as Ä, ~, =, or A, and uses . instead of , for
    // thousands separators (e.g. "84.000" instead of "84,000").
    // Strategy: find a line containing "Reward", then grab the next numeric line.

    private static readonly Regex NumberPattern =
        new(@"[\d][,.\d]+", RegexOptions.Compiled);

    // ── EXPIRY ────────────────────────────────────────────────────────────
    // "Contract Availability" label is followed on the next line by the time.
    // OCR sometimes reads "1" as "i" or "l" (e.g. "ih 3m" = "1h 3m").

    private static readonly Regex ExpiryPattern =
        new(@"\b(\d+[hilHIL])\s*(\d+m|\d+s)?\b|\b(\d+m\s*\d+s?)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // A whole string that is *only* a duration — "2h 3m", "45m 30s", or the
    // OCR-garbled "ih 3m" (= "1h 3m"). OCR jitter sometimes drifts the time-
    // remaining value into the title column; this lets DetectTitle reject it so a
    // duration is never mistaken for the contract name. The number part allows the
    // usual digit look-alikes (i/l→1, o→0, s→5, z→2); the unit is h/m/s.
    private static readonly Regex TimeRemainingOnly = new(
        @"^\s*[\doOQiIlLsSzZ]+\s*[hHmMsS](?:\s*[\doOQiIlLsSzZ]+\s*[hHmMsS]){0,2}\s*$",
        RegexOptions.Compiled);

    // ── FACTION ───────────────────────────────────────────────────────────
    // Shortened display names for known factions.
    // Add entries as new factions are encountered.

    private static readonly Dictionary<string, string> FactionShortNames =
        new(StringComparer.OrdinalIgnoreCase)
    {
        ["Covalex Independent Contractors"] = "Covalex",
        ["Covalex Shipping"]                = "Covalex",
        ["Hurston Dynamics"]                = "Hurston",
        ["microTech"]                       = "microTech",
        ["ArcCorp"]                         = "ArcCorp",
        ["Crusader Industries"]             = "Crusader",
        ["Recco"]                           = "Recco",
        ["Dunn & Clark"]                    = "Dunn & Clark",
        ["Cry-Astro"]                       = "Cry-Astro",
        ["Drake Interplanetary"]            = "Drake",
        ["Roberts Space Industries"]        = "RSI",
        ["Anvil Aerospace"]                 = "Anvil",
        ["Origin Jumpworks"]                = "Origin",
    };

    // ── OBJECTIVES ────────────────────────────────────────────────────────
    // Objectives live in the rightmost column, under "PRIMARY OBJECTIVES".
    // Each starts with a bullet (OCR reads ○ as O or 0) followed by
    // "Deliver" or "Collect". Text can wrap to the next line.
    //
    // Full pattern (single joined line after wrap-joining):
    //   Deliver/Collect  <progress>  <unit>  of  <commodity>  to/from  <location>

    private const string ObjectivesSectionHeader = "PRIMARY OBJECTIVES";

    // Bullet chars OCR produces for the ○ symbol
    private static readonly char[] BulletChars = ['O', 'o', '0', '●', '○', '•'];

    private static readonly string[] ObjectiveVerbs = ["Deliver", "Collect"];

    // Progress is "<done>/<total>", but OCR frequently misreads the digits as
    // look-alike letters (e.g. "0/55" → "O/SS", "1/12" → "l/12"). We match a
    // permissive set of digit-or-look-alike chars on each side of the slash, then
    // NormalizeProgress maps them back to digits (rejecting the match if it can't).
    private const string ProgressDigitClass = @"[\dOoQDIliLZSsBG]";

    private static readonly Regex ObjectivePattern = new(
        @"^(Deliver|Collect)\s+" +                              // action
        $@"({ProgressDigitClass}+\s*/\s*{ProgressDigitClass}+)\s+" + // progress e.g. 0/3 (OCR-tolerant)
        @"([A-Z]+)\s+of\s+" +        // unit      e.g. SCU
        @"(.+?)\s+" +                // commodity e.g. Aluminum
        @"(?:to|from)\s+" +          // preposition
        @"(.+)$",                    // location  (rest of joined string)
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // OCR letter→digit look-alikes, applied only inside the progress fraction.
    private static readonly Dictionary<char, char> ProgressDigitFixups = new()
    {
        ['O'] = '0', ['o'] = '0', ['Q'] = '0', ['D'] = '0',
        ['I'] = '1', ['l'] = '1', ['i'] = '1', ['L'] = '1',
        ['Z'] = '2', ['S'] = '5', ['s'] = '5',
        ['B'] = '8', ['G'] = '6',
    };

    // Simplified format on the Accepted tab: "Collect <commodity> from <location>"
    // (no progress/unit — just tells the player where to pick up cargo)
    private static readonly Regex SimpleObjectivePattern = new(
        @"^(Deliver|Collect)\s+" +   // action
        @"(.+?)\s+" +                // commodity
        @"(?:to|from)\s+" +          // preposition
        @"(.+)$",                    // location
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // When OCR mangles the unit (e.g. "SCU" → "SCI.J"), the full ObjectivePattern
    // misses and the simple fallback strands the leftover "<progress> <unit> of
    // <commodity>" inside the commodity field (e.g. "0/104 SCI.J of Tungsten").
    // This recovers the three parts so the commodity reads "Tungsten" again — a
    // garbled unit must not poison dedup. The unit is OCR-noisy, so it's "\S+".
    private static readonly Regex LeakedVolumePattern = new(
        $@"^({ProgressDigitClass}+\s*/\s*{ProgressDigitClass}+)\s+\S+\s+of\s+(.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Garbage suffixes that OCR joins from other screen elements
    // (buttons, tab labels, etc.)
    private static readonly string[] TrailingGarbage =
        ["TRACK", "UNTRACK", "SHARE", "ABANDON", "ACCEPT", "WALLET", "LANDING",
         "ASSETS", "VEHICLES", "REP", "HOME", "HEALTH", "COMMS",
         "JOURNAL", "MAPS", "CONTRACTS"];

    // Leading delivery-point filler that describes *where at* a place the cargo
    // is, not the place itself. Stripping it makes the same location read
    // consistently across the collect/deliver sides and across grabs, e.g.
    //   "a freight elevator at Port Tressler above microTech"
    //                               → "Port Tressler above microTech"
    // which then prefix-merges with the bare "Port Tressler" pickup form.
    private static readonly Regex LeadingFiller = new(
        @"^(?:a|an|the)?\s*(?:freight\s+elevator|cargo\s+deck|loading\s+dock|hangar|terminal)\s+at\s+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ── ACTIVE TAB DETECTION ─────────────────────────────────────────────
    // The active tab in MobiGlas is rendered in green text. We sample pixels
    // from the screenshot at each tab's OCR position to find which one is green.

    // Tab names mapped to their ScreenState
    private static readonly (string Tab, ScreenState State)[] TabStateMap =
    [
        ("OFFERS",   ScreenState.ContractExploration),
        ("ACCEPTED", ScreenState.AcceptedContracts),
    ];

    // ── MAP BREADCRUMB (current location) ─────────────────────────────────
    // The MAPS screen shows a breadcrumb along the bottom naming where you are:
    //   "<SYSTEM>  >  <LOCATION>  >  <coordinates>"
    // OCR reads it as tokens on one row, e.g.
    //   [x=246] STANTON   [x=364] >   [x=399] MIC-L2 LONG FOREST STATION
    //   [x=766] -0.010 58.860 47.796M   [x=731] >
    // or, when a separator glues into a neighbour, as fewer/larger tokens:
    //   [x=246] STANTON   [x=364] >   [x=399] HURSTON > EVERUS HARBOR 0.000 ...M
    // We anchor on a known system name, split the joined row on the ">" separators
    // (wherever they fall), and take the last segment that reads like a place (so
    // the trailing coordinate segment, which has no 3+ letter run, is skipped).
    // The location is the deepest place in the breadcrumb (Everus Harbor, not its
    // parent Hurston), which the last-place-like rule yields.

    private static readonly HashSet<string> KnownSystems =
        new(StringComparer.OrdinalIgnoreCase) { "STANTON", "PYRO", "NYX" };

    // The breadcrumb's ">" can OCR as any of these.
    private static readonly string[] BreadcrumbSeparators = [">", "»", "›", "▸", "❯"];

    // A "place" segment has a run of 3+ letters; a coordinate segment ("-0.010
    // 58.860 47.796M") does not, so this distinguishes them.
    private static readonly Regex PlaceLetterRun =
        new(@"[A-Za-z]{3,}", RegexOptions.Compiled);

    // ── PUBLIC API ────────────────────────────────────────────────────────

    public static ScreenState DetectState(OcrResult ocr, string screenshotPath)
    {
        if (IsContractScreen(ocr.Lines))
            return DetectActiveTab(ocr.Lines, screenshotPath);

        // The MAPS screen isn't a contract screen, but its location breadcrumb
        // lets us read (and remember) where the player currently is.
        if (TryParseCurrentLocation(ocr) is not null)
            return ScreenState.MapLocation;

        return ScreenState.Idle;
    }

    /// <summary>
    /// Reads the player's current location from the MAPS-screen breadcrumb, or null
    /// when the screen has no such breadcrumb. The returned text is the raw place
    /// name ("MIC-L2 LONG FOREST STATION") — the caller resolves it via
    /// <see cref="Starmap.ResolveName"/>.
    /// </summary>
    public static string? TryParseCurrentLocation(OcrResult ocr)
    {
        var lines = ocr.Lines;

        // Anchor on the leading system name; the breadcrumb shares its row.
        var systemLine = lines.FirstOrDefault(l => KnownSystems.Contains(l.Text.Trim()));
        if (systemLine is null) return null;

        var row = lines
            .Where(l => Math.Abs(l.Y - systemLine.Y) <= Y_ROW_TOLERANCE && l.X >= systemLine.X)
            .OrderBy(l => l.X)
            .ToList();

        // Join the row back into one string and split on the ">" separators. OCR
        // is inconsistent about whether a ">" is its own token or glued inside a
        // longer token: the leading "STANTON >" usually splits cleanly, but a
        // deeper "HURSTON > EVERUS HARBOR 0.000 ...M" often arrives as a single
        // line. Splitting the joined text on the separator chars (wherever they
        // fall) handles both — otherwise the glued "HURSTON > EVERUS HARBOR" stays
        // one segment and ResolveName, which anchors at the start, picks Hurston
        // (the planet) over Everus Harbor (the actual station).
        var segments = string
            .Join(" ", row.Select(l => l.Text.Trim()))
            .Split(BreadcrumbSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();

        // Drop the leading system segment; the location is the last remaining
        // place-like segment (this skips the trailing coordinate segment, and any
        // trailing coordinates glued onto the location are ignored downstream by
        // ResolveName, which anchors on the leading place name).
        var place = segments.Skip(1).LastOrDefault(s => PlaceLetterRun.IsMatch(s));
        if (place is null) return null;

        Logger.Info($"ContractReader: map breadcrumb location '{place}'");
        return place;
    }

    public static ContractInfo? TryParse(OcrResult ocr)
    {
        var lines = ocr.Lines;

        if (!IsContractScreen(lines))
        {
            Logger.Info("ContractReader: not a contract screen");
            return null;
        }

        Logger.Info("ContractReader: contract screen confirmed");

        // Anchor X positions for each column using known landmark lines. The detail
        // panel's label differs by tab: "Contract Availability" on Offers, "Contract
        // Deadline" on Accepted — anchor on whichever is present so the detail column
        // (reward/faction) is properly bounded on both screens.
        float detailX    = GetLandmarkX(lines, "Contract Availability", "Contract Deadline");
        float objectiveX = GetLandmarkX(lines, ObjectivesSectionHeader);
        Logger.Info($"ContractReader: column anchors — detail x≈{detailX:F0}  objectives x≈{objectiveX:F0}");

        // Lines that belong to the detail panel (title, reward, expiry, faction)
        var detailLines = lines
            .Where(l => l.X >= detailX - X_TOLERANCE)
            .ToList();

        // Lines that belong to the objectives column (right-most)
        var objectiveLines = objectiveX > 0
            ? lines.Where(l => l.X >= objectiveX - X_TOLERANCE).ToList()
            : detailLines; // fallback if anchor not found

        var info = new ContractInfo
        {
            Category   = DetectCategory(lines),
            Title      = DetectTitle(lines),
            Reward     = DetectReward(detailLines),
            ExpiresIn  = DetectExpiry(detailLines),
            Faction    = DetectFaction(detailLines),
            Objectives = DetectObjectives(objectiveLines),
            DetectedAt = DateTime.Now,
        };

        Logger.Info($"ContractReader: Title='{info.Title}' Reward='{info.Reward}' " +
                    $"Faction='{info.Faction}' Expiry='{info.ExpiresIn}' " +
                    $"Objectives={info.Objectives.Count}");
        foreach (var obj in info.Objectives)
            Logger.Info($"  → {obj}");

        return info;
    }

    // ── HELPERS ───────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the X position of the first line containing any of the landmark texts
    /// (tried in order), or 0 if none are present. Multiple landmarks let one column
    /// be anchored across screens that label it differently (e.g. the detail panel's
    /// "Contract Availability" on Offers vs "Contract Deadline" on Accepted).
    /// </summary>
    private static float GetLandmarkX(List<OcrLine> lines, params string[] landmarks)
    {
        foreach (var landmark in landmarks)
        {
            var line = lines.FirstOrDefault(l =>
                l.Text.Contains(landmark, StringComparison.OrdinalIgnoreCase));
            if (line is not null) return line.X;
        }
        return 0f;
    }

    // ── DETECTION METHODS ─────────────────────────────────────────────────

    // How many pixels of Y-jitter to tolerate when checking that two
    // elements sit on the same row.  OCR can report tabs on the same line
    // with a few pixels of vertical drift.
    private const float Y_ROW_TOLERANCE = 10f;

    private static bool IsContractScreen(List<OcrLine> lines)
    {
        var allText = string.Join(" ", lines.Select(l => l.Text)).ToUpperInvariant();
        bool hasAllTabs = ContractTabMarkers.All(tab => allText.Contains(tab));

        float offersY   = lines.FirstOrDefault(l => l.Text.Contains("OFFERS",   StringComparison.OrdinalIgnoreCase))?.Y ?? float.MaxValue;
        float acceptedY = lines.FirstOrDefault(l => l.Text.Contains("ACCEPTED", StringComparison.OrdinalIgnoreCase))?.Y ?? float.MaxValue;
        // OFFERS should be on the same row as ACCEPTED or above it.
        // Allow a small tolerance for OCR pixel jitter.
        bool offersFirst = offersY <= acceptedY + Y_ROW_TOLERANCE;

        Logger.Info($"ContractReader: hasAllTabs={hasAllTabs} offersFirst={offersFirst} " +
                    $"offersY={offersY:F0} acceptedY={acceptedY:F0}");
        return hasAllTabs && offersFirst;
    }

    /// <summary>
    /// Samples pixel colors from the screenshot at each tab's OCR position
    /// to find the green (active) tab.
    /// </summary>
    private static ScreenState DetectActiveTab(List<OcrLine> lines, string screenshotPath)
    {
        using var bmp = new Bitmap(screenshotPath);

        foreach (var (tab, state) in TabStateMap)
        {
            var line = lines.FirstOrDefault(l =>
                l.Text.Contains(tab, StringComparison.OrdinalIgnoreCase));
            if (line is null) continue;

            if (IsTabGreen(bmp, line.X, line.Y))
            {
                Logger.Info($"ContractReader: active tab = {tab} (green detected)");
                return state;
            }
        }

        // Fallback: if no green tab detected, default to ContractExploration
        Logger.Warn("ContractReader: no green tab detected, defaulting to ContractExploration");
        return ScreenState.ContractExploration;
    }

    /// <summary>
    /// Samples a grid of pixels near the given text position and checks
    /// whether enough of them have a green-tinted background (the active tab).
    /// The active tab in MobiGlas has a green background (R≈40, G≈100, B≈78)
    /// while inactive tabs have a neutral dark background (R≈30, G≈35, B≈40).
    /// </summary>
    private static bool IsTabGreen(Bitmap bmp, float textX, float textY)
    {
        int greenCount = 0;

        // Sample a grid covering the tab background area
        for (int dx = 0; dx <= 50; dx += 5)
        {
            for (int dy = -2; dy <= 12; dy += 3)
            {
                int px = (int)textX + dx;
                int py = (int)textY + dy;
                if (px < 0 || px >= bmp.Width || py < 0 || py >= bmp.Height)
                    continue;

                var c = bmp.GetPixel(px, py);

                // Skip very dark pixels (page background, not tab area)
                if (c.R < 20 && c.G < 20 && c.B < 20)
                    continue;

                // Skip bright pixels (white tab text, not background)
                if (c.R > 150 && c.G > 150 && c.B > 150)
                    continue;

                // Green-tinted background: G is the dominant channel
                // and significantly stronger than R
                if (c.G > 75 && c.G > c.R * 1.5 && c.G > c.B)
                    greenCount++;
            }
        }

        Logger.Info($"ContractReader: tab at ({textX:F0},{textY:F0}) greenCount={greenCount}");
        return greenCount >= 3;
    }

    private static string DetectCategory(List<OcrLine> lines)
    {
        foreach (var line in lines)
            foreach (var cat in KnownCategories)
                if (line.Text.Contains(cat, StringComparison.OrdinalIgnoreCase))
                    return cat;
        return "";
    }

    // Detail-panel labels that share the title's vertical band but are not the
    // title. Used to reject them when scanning for the title.
    private static readonly string[] DetailLabels =
        ["Reward", "Contract Availability", "Contracted By", "DETAILS", "PRIMARY OBJECTIVES"];

    /// <summary>
    /// Finds the contract title. It lives in the middle "detail" column, on
    /// roughly the same row as the "Contract Availability" / "Reward" label
    /// block but well to its LEFT. (The right side of that block holds the
    /// reward NUMBER — which we must never mistake for the title, hence the
    /// numeric rejection in LooksLikeTitle.)
    /// </summary>
    private static string DetectTitle(List<OcrLine> lines)
    {
        var anchor = lines.FirstOrDefault(l =>
            l.Text.Contains("Contract Availability", StringComparison.OrdinalIgnoreCase));

        if (anchor is not null)
        {
            // Among title-looking lines to the left of the label block, take the
            // one nearest the anchor's row (the title is essentially on it).
            var title = lines
                .Where(l => l.X < anchor.X - 150)
                .Where(l => LooksLikeTitle(l.Text))
                .OrderBy(l => Math.Abs(l.Y - anchor.Y))
                .FirstOrDefault();

            if (title is not null)
                return title.Text.Trim();
        }

        // Fallback: the nearest title-looking line above the DETAILS header,
        // in the DETAILS column.
        int detailsIdx = lines.FindIndex(l =>
            l.Text.Trim().Equals("DETAILS", StringComparison.OrdinalIgnoreCase));
        if (detailsIdx > 0)
        {
            float colX = lines[detailsIdx].X;
            for (int i = detailsIdx - 1; i >= 0; i--)
                if (Math.Abs(lines[i].X - colX) < 140 && LooksLikeTitle(lines[i].Text))
                    return lines[i].Text.Trim();
        }

        return "";
    }

    /// <summary>
    /// Heuristic for "is this OCR line a contract title?" — mixed-case (titles
    /// are; left-panel category/faction headers are ALL CAPS), mostly letters
    /// (rejects reward/expiry numbers like "Ä 339.750"), and not a known label.
    /// </summary>
    private static bool LooksLikeTitle(string raw)
    {
        var t = raw.Trim();
        if (t.Length < 6) return false;
        if (LooksLikeTime(t)) return false;                     // time-remaining drifted into the title column
        if (!t.Any(char.IsLower)) return false;                 // ALL-CAPS → not a title
        if (!t.Any("aeiouAEIOU".Contains)) return false;        // OCR junk like "lh SSm"
        if (t.Count(char.IsDigit) > t.Count(char.IsLetter)) return false;  // a number

        if (DetailLabels.Any(m => t.Equals(m, StringComparison.OrdinalIgnoreCase))) return false;
        if (ContractTabMarkers.Any(m => t.Equals(m, StringComparison.OrdinalIgnoreCase))) return false;
        if (KnownCategories.Any(c => t.Contains(c, StringComparison.OrdinalIgnoreCase))) return false;
        if (FactionShortNames.Keys.Any(k => t.Contains(k, StringComparison.OrdinalIgnoreCase))) return false;

        return true;
    }

    /// <summary>
    /// True when a string is nothing but a duration ("2h 3m", "45m 30s", the
    /// OCR-garbled "ih 3m"). The time-remaining value occasionally drifts into the
    /// title column on a jittery grab; this lets <see cref="LooksLikeTitle"/> reject
    /// it so a duration is never saved as the contract name.
    /// </summary>
    public static bool LooksLikeTime(string raw) =>
        !string.IsNullOrWhiteSpace(raw) && TimeRemainingOnly.IsMatch(raw.Trim());

    private static string DetectReward(List<OcrLine> detailLines)
    {
        var rewardLabel = detailLines.FirstOrDefault(l =>
            l.Text.Equals("Reward", StringComparison.OrdinalIgnoreCase));

        if (rewardLabel is not null)
        {
            // The amount sits on the SAME ROW as the "Reward" label, to its right.
            // We match by row (not list order) because OCR Y-jitter can place the
            // number a pixel ABOVE the label — so it sorts *before* it in reading
            // order and a "next lines after the label" scan misses it entirely.
            var sameRow = detailLines
                .Where(l => l != rewardLabel
                         && Math.Abs(l.Y - rewardLabel.Y) <= Y_ROW_TOLERANCE
                         && l.X > rewardLabel.X)
                .OrderBy(l => l.X);

            foreach (var l in sameRow)
                if (ParseReward(l.Text) is { } amount)
                    return amount;

            // Fallback: a stacked layout where the amount is on a line just below.
            int idx = detailLines.IndexOf(rewardLabel);
            for (int i = idx + 1; i < Math.Min(idx + 3, detailLines.Count); i++)
                if (ParseReward(detailLines[i].Text) is { } amount)
                    return amount;
        }

        return "";
    }

    /// <summary>
    /// Extracts and normalises a reward amount from an OCR line ("Ä 339,500" or
    /// "339.500" → "339,500"), or null if it holds no plausible amount (&gt;100).
    /// </summary>
    private static string? ParseReward(string text)
    {
        var m = NumberPattern.Match(text);
        if (!m.Success) return null;

        // Normalise: strip all separators, then format with commas.
        var digits = Regex.Replace(m.Value, @"[,.]", "");
        return int.TryParse(digits, out int val) && val > 100 ? $"{val:N0}" : null;
    }

    private static string DetectExpiry(List<OcrLine> detailLines)
    {
        // "Contract Availability" label, then the time on the next line.
        int availIdx = detailLines.FindIndex(l =>
            l.Text.Contains("Contract Availability", StringComparison.OrdinalIgnoreCase));

        int start = availIdx >= 0 ? availIdx + 1 : 0;
        int end   = Math.Min(start + 3, detailLines.Count);

        for (int i = start; i < end; i++)
        {
            var m = ExpiryPattern.Match(detailLines[i].Text);
            if (m.Success)
            {
                // Normalise "ih" / "lh" → "1h"
                var raw = m.Value.Trim();
                raw = Regex.Replace(raw, @"^[ilIL]h", "1h");
                return raw;
            }
        }

        return "";
    }

    private static string DetectFaction(List<OcrLine> detailLines)
    {
        foreach (var line in detailLines)
            foreach (var (full, shortName) in FactionShortNames)
                if (line.Text.Contains(full, StringComparison.OrdinalIgnoreCase))
                    return shortName;

        // Unknown faction — try the line after "Contracted By"
        int idx = detailLines.FindIndex(l =>
            l.Text.Contains("Contracted By", StringComparison.OrdinalIgnoreCase));
        if (idx >= 0 && idx + 1 < detailLines.Count)
            return detailLines[idx + 1].Text.Trim();

        return "";
    }

    private static List<ObjectiveInfo> DetectObjectives(List<OcrLine> objectiveLines)
    {
        // Find where PRIMARY OBJECTIVES section starts
        int sectionStart = objectiveLines.FindIndex(l =>
            l.Text.Contains(ObjectivesSectionHeader, StringComparison.OrdinalIgnoreCase));

        if (sectionStart < 0)
        {
            Logger.Warn("ContractReader: PRIMARY OBJECTIVES not found in objectives column");
            return new();
        }

        // Only take lines after the header, stopping at obviously unrelated content
        var candidates = objectiveLines
            .Skip(sectionStart + 1)
            .Select(l => l.Text.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .TakeWhile(t => !t.Equals("ACCEPT OFFER", StringComparison.OrdinalIgnoreCase)
                         && !t.Equals("ABANDON", StringComparison.OrdinalIgnoreCase)
                         && !t.Equals("TRACK", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Strip bullet prefix (OCR reads ○ as O, 0, etc.) and expose the verb
        // e.g. "O Deliver 0/3 SCU..." → "Deliver 0/3 SCU..."
        candidates = candidates
            .Select(StripBullet)
            .ToList();

        // Join wrapped lines: a new objective starts with a known verb
        var joined = new List<string>();
        foreach (var line in candidates)
        {
            bool isNewObjective = ObjectiveVerbs.Any(v =>
                line.StartsWith(v, StringComparison.OrdinalIgnoreCase));

            if (isNewObjective || joined.Count == 0)
                joined.Add(line);
            else
                joined[^1] += " " + line;
        }

        // Parse each joined line
        var result = new List<ObjectiveInfo>();
        foreach (var line in joined)
        {
            var obj = TryParseObjective(line);
            if (obj is not null)
                result.Add(obj);
            else
                Logger.Warn($"ContractReader: could not parse objective: '{line}'");
        }

        BackfillMissingVolumes(result);
        return result;
    }

    /// <summary>
    /// Collect/pickup objectives on the contract screen often omit the volume,
    /// e.g. "Collect Aluminum from Port Tressler" (no "0/5 SCU"). Such a pickup
    /// inherits its commodity / unit from the contract's delivery (listed once), and
    /// its <em>amount</em> is filled by <see cref="BackfillPickupAmounts"/>.
    /// </summary>
    private static void BackfillMissingVolumes(List<ObjectiveInfo> objectives)
    {
        // Backfill commodity/unit for volume-less pickups from the last fully-parsed
        // objective (the delivery). Amounts are handled separately below, because the
        // multi-pickup form needs the delivery split across the pickups, not copied.
        string lastUnit = "", lastCommodity = "";

        foreach (var obj in objectives)
        {
            if (!string.IsNullOrEmpty(obj.Progress))
            {
                lastUnit      = obj.Unit;
                lastCommodity = obj.Commodity;
                continue;
            }

            if (string.IsNullOrEmpty(obj.Unit))      obj.Unit      = lastUnit;
            if (string.IsNullOrEmpty(obj.Commodity)) obj.Commodity = lastCommodity;
        }

        BackfillPickupAmounts(objectives);
    }

    /// <summary>
    /// Fills in the amount for pickups that don't state one. The common case is a
    /// single delivery with the full volume and one-or-more volume-less "PICK UP
    /// LOCATIONS (ANY ORDER)" collects — the contract never says how much to take from
    /// each, so we assume an equal share: each pickup gets
    /// ceil(deliveryTotal / pickupCount), rounded up so the pickups together cover the
    /// delivery. With a single pickup this reduces to "collect as much as you deliver"
    /// (the previous behaviour). When the layout is ambiguous (zero deliveries, or
    /// several), we can't divide reliably, so each volume-less pickup falls back to the
    /// nearest preceding delivery's amount.
    /// </summary>
    private static void BackfillPickupAmounts(List<ObjectiveInfo> objectives)
    {
        var pickups = objectives
            .Where(o => o.Action == ObjectiveAction.Collect && string.IsNullOrEmpty(o.Progress))
            .ToList();
        if (pickups.Count == 0) return;

        var deliveries = objectives
            .Where(o => o.Action == ObjectiveAction.Deliver && o.TotalAmount > 0)
            .ToList();

        if (deliveries.Count == 1)
        {
            int total     = deliveries[0].TotalAmount;
            int perPickup = (int)Math.Ceiling((double)total / pickups.Count);
            foreach (var p in pickups)
                p.Progress = $"0/{perPickup}";

            if (pickups.Count > 1)
                Logger.Info($"ContractReader: 1 delivery ({total} {deliveries[0].Unit}), " +
                            $"{pickups.Count} pickups with no per-stop amount → " +
                            $"assuming {perPickup} each (equal split, rounded up)");
            return;
        }

        // Ambiguous: copy each volume-less pickup's amount from the nearest preceding
        // fully-parsed objective, in list order.
        string carry = "";
        foreach (var obj in objectives)
        {
            if (!string.IsNullOrEmpty(obj.Progress))
                carry = obj.Progress;
            else if (obj.Action == ObjectiveAction.Collect && string.IsNullOrEmpty(obj.Progress))
                obj.Progress = carry;
        }
    }

    private static string StripBullet(string line)
    {
        // Remove leading bullet char + space, e.g. "O Deliver..." → "Deliver..."
        if (line.Length >= 2 && BulletChars.Contains(line[0]) && line[1] == ' ')
            return line[2..].TrimStart();
        return line;
    }

    private static ObjectiveInfo? TryParseObjective(string line)
    {
        // Try full format first: "Deliver 0/3 SCU of Aluminum to ..."
        var m = ObjectivePattern.Match(line);
        if (m.Success && NormalizeProgress(m.Groups[2].Value) is { } progress)
        {
            return new ObjectiveInfo
            {
                Action    = ParseAction(m.Groups[1].Value),
                Progress  = progress,
                Unit      = m.Groups[3].Value.ToUpperInvariant(),
                Commodity = ResolveCommodity(m.Groups[4].Value),
                Location  = ResolveLocation(m.Groups[5].Value),
            };
        }

        // Try simplified format: "Collect Aluminum from ..."
        // (used on the Accepted tab for pickup objectives)
        var s = SimpleObjectivePattern.Match(line);
        if (s.Success)
        {
            var commodity     = s.Groups[2].Value.Trim();
            var simpleProgress = "";

            // Heal a commodity polluted by a garbled-unit fall-through, e.g.
            // "0/104 SCI.J of Tungsten" → commodity "Tungsten" (+ recovered progress).
            var leak = LeakedVolumePattern.Match(commodity);
            if (leak.Success)
            {
                if (NormalizeProgress(leak.Groups[1].Value) is { } p) simpleProgress = p;
                commodity = leak.Groups[2].Value.Trim();
            }

            return new ObjectiveInfo
            {
                Action    = ParseAction(s.Groups[1].Value),
                Progress  = simpleProgress,
                Unit      = "",
                Commodity = ResolveCommodity(commodity),
                Location  = ResolveLocation(s.Groups[3].Value),
            };
        }

        return null;
    }

    /// <summary>
    /// Turns an OCR'd progress fraction into a clean "done/total" of pure digits,
    /// fixing letter look-alikes ("O/SS" → "0/55"). Returns null when either side
    /// still isn't numeric after fixups — the caller then falls back to the
    /// simplified (volume-less) objective format rather than fabricating a number.
    /// </summary>
    private static string? NormalizeProgress(string raw)
    {
        var parts = raw.Split('/');
        if (parts.Length != 2) return null;

        string Fix(string s) => new string(
            s.Trim().Select(c => ProgressDigitFixups.GetValueOrDefault(c, c)).ToArray());

        string done = Fix(parts[0]), total = Fix(parts[1]);
        if (done.Length == 0 || total.Length == 0) return null;
        if (!done.All(char.IsDigit) || !total.All(char.IsDigit)) return null;

        return $"{done}/{total}";
    }

    /// <summary>
    /// Canonicalises an OCR'd commodity name via <see cref="Commodities"/> ("Ouartz"
    /// → "Quartz"). Falls back to the trimmed text when nothing matches confidently,
    /// so an unknown/new commodity still passes through. Canonicalising here, at the
    /// source, keeps every grab of one contract spelling its commodities identically —
    /// which is what lets the store recognise a re-grab as the same contract.
    /// </summary>
    private static string ResolveCommodity(string raw)
    {
        var resolved = Commodities.Resolve(raw);
        if (!resolved.Equals(raw?.Trim() ?? "", StringComparison.OrdinalIgnoreCase))
            Logger.Info($"ContractReader: resolved commodity '{raw?.Trim()}' → '{resolved}'");
        return resolved;
    }

    private static ObjectiveAction ParseAction(string value) =>
        value.Equals("Deliver", StringComparison.OrdinalIgnoreCase)
            ? ObjectiveAction.Deliver
            : ObjectiveAction.Collect;

    /// <summary>
    /// Cleans the raw OCR location text, then resolves it to a canonical Star
    /// Citizen location via <see cref="Starmap"/> (parent-aware: "Port Tressler
    /// above microTech" → "Port Tressler"). Falls back to the cleaned text when
    /// the starmap has no confident match, so unknown/new places still pass
    /// through unchanged.
    /// </summary>
    private static string ResolveLocation(string raw)
    {
        var cleaned  = CleanLocation(raw);
        var resolved = Starmap.ResolveName(cleaned);
        if (resolved is null) return cleaned;

        if (!resolved.Name.Equals(cleaned, StringComparison.OrdinalIgnoreCase))
            Logger.Info($"ContractReader: resolved location '{cleaned}' → '{resolved.Name}'");
        return resolved.Name;
    }

    /// <summary>
    /// Strips trailing periods and OCR garbage (button labels, tab names)
    /// that get joined to location text from other screen elements.
    /// </summary>
    private static string CleanLocation(string raw)
    {
        // Drop leading "a freight elevator at …" style filler first.
        var cleaned = LeadingFiller.Replace(raw.Trim(), "");

        var tokens = cleaned
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .ToList();

        // 1) Drop trailing stray single-character tokens (OCR bullets like "O").
        //    e.g. "Port Tressler. O" → "Port Tressler."
        while (tokens.Count > 0 && tokens[^1].TrimEnd('.', ',').Length <= 1)
            tokens.RemoveAt(tokens.Count - 1);

        // 2) Drop a trailing run of toolbar/button labels that OCR joins from the
        //    bottom of the screen (e.g. "UNTRACK SHARE REP VEHICLES ASSETS WALLET
        //    LANDING"). These are all-uppercase; we only strip the run when it
        //    contains at least one known label, so legit trailing acronyms / roman
        //    numerals (e.g. "Stanton IV") are preserved.
        int cut = tokens.Count;
        bool sawKnown = false;
        for (int i = tokens.Count - 1; i >= 0; i--)
        {
            var w = tokens[i].TrimEnd('.', ',');
            bool isCapsWord = w.Length >= 2 && w.All(char.IsUpper);
            if (!isCapsWord) break;
            if (TrailingGarbage.Any(g => g.Equals(w, StringComparison.OrdinalIgnoreCase)))
                sawKnown = true;
            cut = i;
        }
        if (sawKnown)
            tokens = tokens.Take(cut).ToList();

        return string.Join(" ", tokens).TrimEnd('.', ' ');
    }
}
