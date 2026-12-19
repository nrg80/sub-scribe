namespace Jellyfin.Plugin.SubScribe.Configuration;

/// <summary>
/// F-M1113: the two archive-cache switches have a lower and an upper bound. The operator asked
/// for "a lower and an upper bound for the file cache: min 1 day, 8 MB, max 90 days, 1024 MB"
/// (19.12.2026), so the values are clamped instead of being handed to the store unchecked.
/// <para>
/// The bound belongs to the CONFIGURATION, not to the store: <see cref="Api.ArchiveDiskCache"/>
/// still accepts any value it is given (0 switches it off), because the tests drive it directly
/// with tiny sizes. What a user can reach through the settings is this range only.
/// </para>
/// </summary>
public static class ArchiveCacheBounds
{
    /// <summary>Shortest retention a user can set.</summary>
    public const int MinDays = 1;

    /// <summary>Longest retention a user can set.</summary>
    public const int MaxDays = 90;

    /// <summary>Smallest ceiling a user can set.</summary>
    public const int MinMb = 8;

    /// <summary>Largest ceiling a user can set.</summary>
    public const int MaxMb = 1024;

    /// <summary>Clamps the retention in days into the allowed range.</summary>
    /// <param name="days">Value from the configuration.</param>
    /// <returns>The value the run uses.</returns>
    public static int Days(int days) => System.Math.Clamp(days, MinDays, MaxDays);

    /// <summary>Clamps the ceiling in megabytes into the allowed range.</summary>
    /// <param name="megabytes">Value from the configuration.</param>
    /// <returns>The value the run uses.</returns>
    public static int Megabytes(int megabytes) => System.Math.Clamp(megabytes, MinMb, MaxMb);
}
