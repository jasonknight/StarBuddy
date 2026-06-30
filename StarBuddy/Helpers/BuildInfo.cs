using System.Globalization;
using System.Reflection;

namespace StarBuddy.Helpers;

/// <summary>
/// Read-only build identity for the running exe: the version from the csproj
/// (<c>&lt;Version&gt;</c>) and the build timestamp stamped into assembly metadata
/// by the <c>BuildTimestampUtc</c> &lt;AssemblyMetadata&gt; item. Surfaced on the
/// Help screen so testers can tell builds apart.
/// </summary>
internal static class BuildInfo
{
    /// <summary>Display version, e.g. "0.1.0" (strips any "+commit" suffix).</summary>
    public static string Version { get; } = ResolveVersion();

    /// <summary>When this exe was compiled (UTC), or null if unavailable.</summary>
    public static DateTime? BuildTimeUtc { get; } = ResolveBuildTime();

    /// <summary>Build time in the user's local zone, or null if unavailable.</summary>
    public static DateTime? BuildTimeLocal => BuildTimeUtc?.ToLocalTime();

    private static string ResolveVersion()
    {
        var asm = typeof(BuildInfo).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');           // drop SourceLink "+<commit>" if present
            return plus >= 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString() ?? "0.0.0";
    }

    private static DateTime? ResolveBuildTime()
    {
        foreach (var meta in typeof(BuildInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (meta.Key == "BuildTimestampUtc" &&
                DateTime.TryParse(meta.Value, CultureInfo.InvariantCulture,
                                  DateTimeStyles.RoundtripKind, out var dt))
            {
                return dt.ToUniversalTime();
            }
        }
        return null;
    }
}
