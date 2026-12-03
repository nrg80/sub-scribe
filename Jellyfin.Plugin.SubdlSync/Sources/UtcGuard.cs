using System;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M894: a parsed timestamp is data, not a calculation.
/// <para>
/// <c>DateTime.ToUniversalTime</c> throws <see cref="ArgumentException"/> —
/// "The UTC time represented when the offset is applied must be between year 0 and 10,000.
/// (Parameter 'offset')" — as soon as the value sits within one local offset of the extremes of the
/// range. Measured 01.–03.12.2026: the postprocessing walk died on that message on every single day,
/// so the published list of the account could be read on no day at all ("could not read
/// myPublishedSubtitles"), and with it the fallback for pack ids (F-M432) and the move from upload
/// id to published entry id (F-M435/F-M437) never happened.
/// </para>
/// <para>
/// The guard shifts only when the shift is representable and otherwise reads the value as the UTC
/// it claims to be. It never throws, and it never guesses a different instant than the caller asked
/// for in the normal case.
/// </para>
/// </summary>
public static class UtcGuard
{
    /// <summary>
    /// Reads a timestamp as UTC without ever throwing.
    /// </summary>
    /// <param name="value">The parsed value; its kind decides whether a local offset applies.</param>
    /// <returns>The same instant in UTC; values within one offset of the extremes are read as UTC.</returns>
    public static DateTime ToUtc(DateTime value)
    {
        if (value.Kind == DateTimeKind.Utc)
        {
            return value;
        }

        TimeSpan offset;
        try
        {
            offset = TimeZoneInfo.Local.GetUtcOffset(value);
        }
        catch (ArgumentException)
        {
            // The zone has no answer for this instant (out of its own range) — take the value at
            // face value instead of letting the question kill the run.
            return DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        long ticks = value.Ticks - offset.Ticks;
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
        {
            // The shift would leave the representable range (year 0 … 10,000). The value is what we
            // have; reading it as UTC keeps the instant inside the range instead of throwing.
            return DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        return new DateTime(ticks, DateTimeKind.Utc);
    }

    /// <summary>
    /// Reads a timestamp as a zero-offset <see cref="DateTimeOffset"/> without ever throwing.
    /// </summary>
    /// <param name="value">The parsed value.</param>
    /// <returns>The same instant with an offset of zero.</returns>
    public static DateTimeOffset ToOffset(DateTime value)
        => new(ToUtc(value), TimeSpan.Zero);
}
