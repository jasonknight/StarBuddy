using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace StarBuddy.Services;

public static class ScreenshotService
{
    public static string ScreenshotFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StarBuddy", "Screenshots");

    public static string CurrentPath { get; } = Path.Combine(ScreenshotFolder, "current_grab.png");
    public static string LastPath    { get; } = Path.Combine(ScreenshotFolder, "last_grab.png");

    /// <summary>Where per-contract reference grabs live (one PNG per contract Id).</summary>
    public static string ContractGrabsFolder { get; } = Path.Combine(ScreenshotFolder, "Contracts");

    /// <summary>The reference-grab path for a contract, keyed by its stable Id.</summary>
    public static string ContractGrabPath(Guid id) =>
        Path.Combine(ContractGrabsFolder, $"{id:N}.png");

    /// <summary>True when a reference grab has been saved for this contract Id.</summary>
    public static bool HasContractGrab(Guid id) => File.Exists(ContractGrabPath(id));

    /// <summary>
    /// Saves a copy of a freshly-captured screen grab as the reference image for a
    /// contract, keyed by its stable Id (overwriting any previous one). Lets the user
    /// verify later how a contract was parsed even if the game has since dropped it.
    /// </summary>
    public static void SaveContractGrab(Guid id, string sourcePath)
    {
        try
        {
            Directory.CreateDirectory(ContractGrabsFolder);
            File.Copy(sourcePath, ContractGrabPath(id), overwrite: true);
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    /// <summary>
    /// Path of the saved stowage backdrop for a given ship. Each ship gets its own
    /// file (sanitised name) so the user can keep one hold-layout backdrop per ship.
    /// </summary>
    public static string StowagePath(string ship)
    {
        var safe = string.Concat((ship ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        if (safe.Length == 0) safe = "default";
        return Path.Combine(ScreenshotFolder, $"stowage_{safe}.png");
    }

    static ScreenshotService()
    {
        Directory.CreateDirectory(ScreenshotFolder);
    }

    /// <summary>
    /// Captures the primary screen. Rotates current_grab → last_grab,
    /// then writes the new capture to current_grab. Returns the path to current_grab.
    /// </summary>
    public static string Capture()
    {
        using var bmp = CaptureBitmap();

        // Rotate: current → last
        if (File.Exists(CurrentPath))
        {
            File.Copy(CurrentPath, LastPath, overwrite: true);
            File.Delete(CurrentPath);
        }

        bmp.Save(CurrentPath, ImageFormat.Png);
        return CurrentPath;
    }

    /// <summary>
    /// Captures the primary screen straight to the given ship's <see cref="StowagePath"/>
    /// (overwriting any previous capture), bypassing the current/last grab rotation. Used
    /// as the backdrop for the cargo stowage planner. Returns the path written.
    /// </summary>
    public static string CaptureStowage(string ship)
    {
        using var bmp = CaptureBitmap();
        var path = StowagePath(ship);
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    private static Bitmap CaptureBitmap()
    {
        var bounds = Screen.PrimaryScreen!.Bounds;
        var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    /// <summary>Returns the available grab files (current first, then last), if they exist.</summary>
    public static IEnumerable<string> GetAll()
    {
        if (File.Exists(CurrentPath)) yield return CurrentPath;
        if (File.Exists(LastPath))    yield return LastPath;
    }
}
