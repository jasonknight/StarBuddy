using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using StarBuddy.Models;
using StarBuddy.Services;

namespace StarBuddy;

/// <summary>
/// Modal editor for a single <see cref="ContractInfo"/> held in the
/// <see cref="ContractStore"/>. Opened from a route-chain contract name so the user
/// can correct OCR mistakes — every store field plus the objective list (add / edit /
/// delete). On Save the edits are written back into the same canonical instance (it
/// keeps its Id and colour); the caller then re-indexes the store
/// (<see cref="ContractStore.NotifyEdited"/>), persists, and refreshes the views.
///
/// Edits are staged in editable copies (<see cref="ObjectiveEditModel"/> for the
/// objectives) so Cancel discards cleanly. Commodities and locations are canonicalised
/// on Save the same way a fresh grab is — through <see cref="Commodities.Resolve"/> and
/// <see cref="Starmap.ResolveName"/> — so a corrected value matches the rest of the app's
/// identity (routing, dedup) instead of forking on a spelling variant.
/// </summary>
public partial class ContractEditWindow : Window
{
    private readonly ContractInfo _contract;

    private readonly ObservableCollection<ObjectiveEditModel> _objectives = new();

    public ContractEditWindow(ContractInfo contract)
    {
        InitializeComponent();
        _contract = contract;

        TitleBox.Text    = contract.Title;
        CategoryBox.Text = contract.Category;
        FactionBox.Text  = contract.Faction;
        RewardBox.Text   = contract.Reward;
        ExpiryBox.Text   = contract.ExpiresIn;

        foreach (var o in contract.Objectives)
            _objectives.Add(ObjectiveEditModel.From(o));

        ObjectivesList.ItemsSource = _objectives;

        ShowMissing(contract.MissingIdentifiers);
    }

    /// <summary>
    /// When the form was opened because a grab couldn't be fully identified, spell out
    /// (in plain language) exactly which fields the parser missed and highlight the
    /// boxes that need attention. For a clean manual edit (nothing missing) the banner
    /// stays hidden — this is the same <see cref="ContractInfo.MissingIdentifiers"/> the
    /// route finder uses to decide a contract is unroutable.
    /// </summary>
    private void ShowMissing(IReadOnlyList<string> missing)
    {
        if (missing.Count == 0) return;   // manual edit — no parse warning

        var friendly = missing.Select(m => m switch
        {
            "Name"   => "the contract Name",
            "Reward" => "the Reward amount",
            "Pickup" => "a pickup Location (a Collect objective with a location)",
            _        => m,
        });
        MissingText.Text =
            $"⚠ Couldn't read {string.Join(", ", friendly)}. " +
            "Fill in the highlighted field(s), then Save.";
        MissingBanner.Visibility = Visibility.Visible;

        if (missing.Contains("Name"))   HighlightMissing(TitleBox);
        if (missing.Contains("Reward")) HighlightMissing(RewardBox);
        // "Pickup" is an objective location, not a top-level box — it's called out in the
        // banner text above rather than highlighted.
    }

    private static readonly System.Windows.Media.Brush MissingBorder =
        new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0xD9, 0xA4, 0x41));

    private static void HighlightMissing(System.Windows.Controls.TextBox box)
    {
        box.BorderBrush     = MissingBorder;
        box.BorderThickness = new Thickness(2);
    }

    private void AddObjective_Click(object sender, RoutedEventArgs e) =>
        _objectives.Add(new ObjectiveEditModel { Unit = "SCU" });

    private void DeleteObjective_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ObjectiveEditModel m })
            _objectives.Remove(m);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _contract.Title     = (TitleBox.Text ?? "").Trim();
        _contract.Category  = (CategoryBox.Text ?? "").Trim();
        _contract.Faction   = (FactionBox.Text ?? "").Trim();
        _contract.Reward    = (RewardBox.Text ?? "").Trim();
        _contract.ExpiresIn = (ExpiryBox.Text ?? "").Trim();

        _contract.Objectives = _objectives.Select(m => m.ToObjective()).ToList();

        DialogResult = true;
    }
}

/// <summary>
/// An editable view of one <see cref="ObjectiveInfo"/> for the edit form. Splits the
/// "done/total" <see cref="ObjectiveInfo.Progress"/> string into two numeric fields the
/// UI can edit independently, and exposes the two <see cref="ObjectiveAction"/> values
/// for the action dropdown.
/// </summary>
public sealed class ObjectiveEditModel : INotifyPropertyChanged
{
    public static readonly IReadOnlyList<ObjectiveAction> Actions =
        new[] { ObjectiveAction.Collect, ObjectiveAction.Deliver };

    /// <summary>Instance view of <see cref="Actions"/> so the per-row ComboBox can bind it
    /// (<c>{Binding}</c> resolves against the instance DataContext, not static members).</summary>
    public IReadOnlyList<ObjectiveAction> ActionOptions => Actions;

    private ObjectiveAction _action = ObjectiveAction.Collect;
    public ObjectiveAction Action
    {
        get => _action;
        set { if (_action != value) { _action = value; OnChanged(nameof(Action)); } }
    }

    public string Commodity { get; set; } = "";
    public string Location  { get; set; } = "";
    public string Unit      { get; set; } = "SCU";
    public string Done      { get; set; } = "";   // progress numerator (free text → int)
    public string Total     { get; set; } = "";   // progress denominator (free text → int)

    public static ObjectiveEditModel From(ObjectiveInfo o)
    {
        // Split "0/74" into its two parts; tolerate a blank or malformed progress.
        var parts = (o.Progress ?? "").Split('/');
        var done  = parts.Length == 2 ? parts[0].Trim() : "";
        var total = parts.Length == 2 ? parts[1].Trim() : "";
        return new ObjectiveEditModel
        {
            Action    = o.Action,
            Commodity = o.Commodity,
            Location  = o.Location,
            Unit      = o.Unit,
            Done      = done,
            Total     = total,
        };
    }

    public ObjectiveInfo ToObjective()
    {
        // Canonicalise commodity / location at the source, exactly as a fresh grab does,
        // so a corrected value matches starmap/commodity identity instead of forking.
        var commodity = Commodities.Resolve((Commodity ?? "").Trim());
        var rawLoc    = (Location ?? "").Trim();
        var location  = Starmap.ResolveName(rawLoc)?.Name ?? rawLoc;

        int done  = int.TryParse((Done  ?? "").Trim(), out var d) ? d : 0;
        int total = int.TryParse((Total ?? "").Trim(), out var t) ? t : 0;
        // Keep progress blank when nothing numeric was entered (a quantity-less objective).
        var progress = total > 0 || done > 0 ? $"{done}/{total}" : "";

        return new ObjectiveInfo
        {
            Action    = Action,
            Commodity = commodity,
            Location  = location,
            Unit      = (Unit ?? "").Trim(),
            Progress  = progress,
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
