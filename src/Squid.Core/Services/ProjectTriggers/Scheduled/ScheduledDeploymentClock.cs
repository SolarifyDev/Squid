using System.Globalization;
using Cronos;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Scheduled;

// Resolve calendar rules in local wall time first so every schedule has the same DST policy.
internal sealed class ScheduledDeploymentClock
{
    private readonly TimeZoneInfo _zone;
    private readonly CronExpression _cron;
    private readonly int[] _years;
    private readonly DailyDeploymentSchedule _daily;
    private readonly TimeSpan _start;
    private readonly TimeSpan _end;
    private readonly TimeSpan _step;

    public ScheduledDeploymentClock(ScheduledDeploymentTriggerConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration.TimeZoneId)
            || !TimeZoneInfo.TryFindSystemTimeZoneById(configuration.TimeZoneId, out _zone))
            throw new ProjectTriggerConfigurationException("A recognized time zone is required.");

        string expression;
        switch (configuration.Schedule)
        {
            case DailyDeploymentSchedule daily:
                if (daily.DaysOfWeek is not { Length: > 0 } || daily.DaysOfWeek.Any(day => !Enum.IsDefined(day))
                    || daily.DaysOfWeek.Distinct().Count() != daily.DaysOfWeek.Length)
                    throw new ProjectTriggerConfigurationException("Select distinct weekdays for the daily schedule.");

                var weekdays = string.Join(",", daily.DaysOfWeek.Select(day => (int)day));
                if (daily.Interval == "Once" && daily.Every == null && daily.RunAfter == null && daily.RunUntil == null)
                    _start = ReadTime(daily.StartTime);
                else if (daily.Interval is "Hours" or "Minutes" && daily.StartTime == null)
                {
                    _daily = daily;
                    _start = ReadTime(daily.RunAfter);
                    _end = ReadTime(daily.RunUntil);
                    var every = daily.Every ?? 1;
                    if (every < 1 || _end < _start)
                        throw new ProjectTriggerConfigurationException("Select an interval and window within one day.");
                    var minutes = daily.Interval == "Hours" ? 60L * every : every;
                    _step = TimeSpan.FromMinutes(Math.Min(minutes, 1440));
                }
                else throw new ProjectTriggerConfigurationException("Select a daily interval and its corresponding time fields.");

                expression = FormattableString.Invariant($"{_start.Seconds} {_start.Minutes} {_start.Hours} * * {weekdays}");
                break;
            case MonthlyDeploymentSchedule monthly:
                var time = ReadTime(monthly.StartTime);
                var date = "*";
                var weekday = "*";
                if (monthly.On == "SpecificDate" && monthly.DayOfWeek == null && monthly.DayOfWeekOrdinal == null)
                    date = monthly.Date == "Last" ? "L" : ReadNumber(monthly.Date, 1, 31).ToString(CultureInfo.InvariantCulture);
                else if (monthly.On == "SpecificDayOfWeek" && monthly.Date == null
                         && monthly.DayOfWeek is DayOfWeek day && Enum.IsDefined(day))
                    weekday = ((int)day).ToString(CultureInfo.InvariantCulture) + (monthly.DayOfWeekOrdinal switch
                    {
                        "First" => "#1", "Second" => "#2", "Third" => "#3", "Fourth" => "#4", "Last" => "L",
                        _ => throw new ProjectTriggerConfigurationException("Select a weekday ordinal.")
                    });
                else throw new ProjectTriggerConfigurationException("Select a monthly date or an ordinal weekday.");

                expression = FormattableString.Invariant($"{time.Seconds} {time.Minutes} {time.Hours} {date} * {weekday}");
                break;
            case CronDeploymentSchedule cron:
                var fields = cron.Expression?.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (fields?.Length is not (6 or 7))
                    throw new ProjectTriggerConfigurationException("Cron requires six fields and accepts an optional year field.");

                expression = string.Join(" ", fields, 0, 6);
                if (fields.Length == 7 && fields[6] != "*") _years = ParseYears(fields[6]);
                break;
            default:
                throw new ProjectTriggerConfigurationException("Select a deployment schedule.");
        }

        if (!CronExpression.TryParse(expression, CronFormat.IncludeSeconds, out _cron))
            throw new ProjectTriggerConfigurationException("Invalid deployment cron expression.");

        if (configuration.Schedule is CronDeploymentSchedule)
        {
            var probe = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var first = _cron.GetNextOccurrence(probe, inclusive: true);
            if (first.HasValue && _cron.GetNextOccurrence(first.Value, inclusive: false) is { } second
                && second - first.Value < TimeSpan.FromSeconds(15))
                throw new ProjectTriggerConfigurationException("Cron schedules must have at least 15 seconds between occurrences.");
        }
    }

    public DateTimeOffset? Next(DateTimeOffset after)
    {
        var local = TimeZoneInfo.ConvertTime(after, _zone).DateTime;
        while (NextLocal(local) is DateTime candidate)
        {
            local = candidate;
            if (_zone.IsInvalidTime(local)) continue;

            var offset = _zone.IsAmbiguousTime(local) ? _zone.GetAmbiguousTimeOffsets(local).Max() : _zone.GetUtcOffset(local);
            var utcTicks = local.Ticks - offset.Ticks;
            if (utcTicks > DateTime.MaxValue.Ticks) return null;
            if (utcTicks < DateTime.MinValue.Ticks) continue;
            var occurrence = new DateTimeOffset(utcTicks, TimeSpan.Zero);
            if (occurrence > after) return occurrence;
        }

        return null;
    }

    private DateTime? NextLocal(DateTime local)
    {
        if (_daily != null && _daily.DaysOfWeek.Contains(local.DayOfWeek) && local.TimeOfDay >= _start)
        {
            var elapsed = local.TimeOfDay - _start;
            var remaining = _step.Ticks - elapsed.Ticks % _step.Ticks;
            if (remaining <= (_end - local.TimeOfDay).Ticks)
                return local.AddTicks(remaining);
        }

        var inclusive = false;
        while (true)
        {
            var index = _years == null ? 0 : Array.BinarySearch(_years, local.Year);
            if (index < 0)
            {
                if (~index == _years.Length) return null;
                local = new DateTime(_years[~index], 1, 1);
                inclusive = true;
            }

            // Gregorian weekdays and leap days repeat every 400 years. Keep Cronos inside its supported calendar.
            var shift = local.Year - (2000 + local.Year % 400);
            var calendar = DateTime.SpecifyKind(local.AddYears(-shift), DateTimeKind.Utc);
            var next = _cron.GetNextOccurrence(calendar, inclusive);
            if (next == null || next.Value.Year + shift > 9999) return null;
            var result = DateTime.SpecifyKind(next.Value.AddYears(shift), DateTimeKind.Unspecified);
            if (_years == null || Array.BinarySearch(_years, result.Year) >= 0) return result;

            local = result;
        }
    }

    private static TimeSpan ReadTime(string value)
    {
        if (!TimeOnly.TryParseExact(value, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            throw new ProjectTriggerConfigurationException("Enter the local time as HH:mm or HH:mm:ss.");
        return time.ToTimeSpan();
    }

    private static int ReadNumber(string text, int min, int max)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < min || number > max)
            throw new ProjectTriggerConfigurationException("A schedule value is outside its allowed range.");
        return number;
    }

    private static int[] ParseYears(string field)
    {
        var years = new SortedSet<int>();
        foreach (var item in field.Split(','))
        {
            var parts = item.Split('/');
            var range = parts[0].Split('-');
            if (parts.Length > 2 || range.Length > 2) throw new ProjectTriggerConfigurationException("Invalid cron year.");
            var step = parts.Length == 2 ? ReadNumber(parts[1], 1, 9999) : 1;
            var first = parts[0] == "*" ? 1 : ReadNumber(range[0], 1, 9999);
            var last = range.Length == 2 ? ReadNumber(range[1], first, 9999)
                : parts[0] == "*" || parts.Length == 2 ? 9999 : first;
            for (var year = first; year <= last; year += step) years.Add(year);
        }
        return years.ToArray();
    }
}
