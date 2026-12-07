using System.Globalization;

namespace NoMore2PmRush.Services;

/// <summary>
/// Provides Asia/Bangkok local time with an optional in-memory Demo Clock override
/// so interviewers can test the 30-minute No-Show auto-release rule live.
/// </summary>
public sealed class ClockService
{
    private readonly TimeZoneInfo _tz;
    private readonly bool _allowOverride;
    private readonly object _lock = new();
    private TimeSpan? _overrideTimeOfDay;

    public ClockService(IConfiguration config)
    {
        var tzId = config["Booking:TimeZoneId"] ?? "Asia/Bangkok";
        _tz = ResolveTimeZone(tzId);
        _allowOverride = config.GetValue("Demo:AllowClockOverride", true);
    }

    public bool AllowOverride => _allowOverride;

    public DateTime Now
    {
        get
        {
            var realNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _tz);
            lock (_lock)
            {
                if (_allowOverride && _overrideTimeOfDay.HasValue)
                {
                    return realNow.Date.Add(_overrideTimeOfDay.Value);
                }
            }
            return realNow;
        }
    }

    public string? OverrideTimeLabel
    {
        get
        {
            lock (_lock)
            {
                return _overrideTimeOfDay.HasValue
                    ? $"{_overrideTimeOfDay.Value.Hours:D2}:{_overrideTimeOfDay.Value.Minutes:D2}"
                    : null;
            }
        }
    }

    public bool TrySetOverride(string? hhmm)
    {
        if (!_allowOverride) return false;

        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(hhmm))
            {
                _overrideTimeOfDay = null;
                return true;
            }

            if (TimeSpan.TryParseExact(hhmm.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out var parsed))
            {
                _overrideTimeOfDay = parsed;
                return true;
            }

            return false;
        }
    }

    private static TimeZoneInfo ResolveTimeZone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
    }
}
