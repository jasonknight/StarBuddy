namespace StarBuddy.Models;

using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

/// <summary>
/// One draggable cargo box on the stowage planner: a single delivery
/// (one commodity, to one destination, for one contract). The commodity/colour
/// fields are derived fresh from the accepted contracts each refresh; only the
/// placement (<see cref="Placed"/>, <see cref="X"/>, <see cref="Y"/>) is
/// persisted, keyed by <see cref="Key"/>.
/// </summary>
public class CargoBox : INotifyPropertyChanged
{
    /// <summary>Stable identity: "{contractId}|{commodity}".</summary>
    public string Key         { get; set; } = "";
    public string Commodity   { get; set; } = "";
    public string ContractTitle  { get; set; } = "";
    public string ContractReward { get; set; } = "";
    public int    Scu         { get; set; }

    /// <summary>Owning contract's vivid colour, as an #AARRGGBB hex string.</summary>
    public string Color { get; set; } = "#FFCCDDEE";

    private bool   _placed;
    private double _x;
    private double _y;
    private double _angle;

    /// <summary>True once the box has been dragged out of the palette band into the layout.</summary>
    public bool Placed
    {
        get => _placed;
        set { if (_placed != value) { _placed = value; OnPropertyChanged(); } }
    }

    public double X
    {
        get => _x;
        set { if (_x != value) { _x = value; OnPropertyChanged(); } }
    }

    public double Y
    {
        get => _y;
        set { if (_y != value) { _y = value; OnPropertyChanged(); } }
    }

    /// <summary>Rotation of the box footprint in degrees (0 = horizontal, 90 = vertical).</summary>
    public double Angle
    {
        get => _angle;
        set { if (_angle != value) { _angle = value; OnPropertyChanged(); } }
    }

    /// <summary>Label for the box — the first word of the commodity, upper-cased.</summary>
    public string ShortLabel
    {
        get
        {
            var t  = (Commodity ?? "").Trim();
            int sp = t.IndexOf(' ');
            return (sp > 0 ? t[..sp] : t).ToUpperInvariant();
        }
    }

    /// <summary>Fixed box height (all boxes share it; width varies with the label).</summary>
    public double BoxHeight => 44;

    /// <summary>
    /// Width sized to fit <see cref="ShortLabel"/> at the box font (Consolas 14,
    /// ~9px/char) plus padding, so boxes are slightly different shapes. The
    /// template binds Width to this so the palette flow lines up exactly.
    /// </summary>
    public double BoxWidth => Math.Max(50, ShortLabel.Length * 9.0 + 20);

    /// <summary>Tooltip: just the owning contract — its title and reward.</summary>
    public string DetailLabel
    {
        get
        {
            var title  = (ContractTitle ?? "").Trim();
            var digits = new string((ContractReward ?? "").Where(char.IsDigit).ToArray());
            if (long.TryParse(digits, out var r) && r > 0)
                return string.IsNullOrEmpty(title) ? $"${r:N0}" : $"{title}\n${r:N0}";
            return title;
        }
    }

    /// <summary>The contract's colour as a frozen brush (mirrors CommodityLine.ColorBrush).</summary>
    private System.Windows.Media.Brush? _brush;
    [JsonIgnore]
    public System.Windows.Media.Brush ColorBrush
    {
        get
        {
            if (_brush is null)
            {
                _brush = (System.Windows.Media.SolidColorBrush)
                    new System.Windows.Media.BrushConverter().ConvertFromString(Color)!;
                _brush.Freeze();
            }
            return _brush;
        }
    }

    /// <summary>
    /// High-contrast label colour for this box: dark text on light fills, light
    /// text on dark fills (chosen by perceived luminance of the box colour).
    /// </summary>
    private System.Windows.Media.Brush? _textBrush;
    [JsonIgnore]
    public System.Windows.Media.Brush TextBrush
    {
        get
        {
            if (_textBrush is null)
            {
                var c = (System.Windows.Media.Color)
                    System.Windows.Media.ColorConverter.ConvertFromString(Color)!;
                double lum = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
                _textBrush = new System.Windows.Media.SolidColorBrush(
                    lum > 0.6
                        ? System.Windows.Media.Color.FromRgb(0x10, 0x14, 0x1C)
                        : System.Windows.Media.Colors.White);
                _textBrush.Freeze();
            }
            return _textBrush;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
