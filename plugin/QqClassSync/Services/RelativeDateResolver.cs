using System.Text.RegularExpressions;

namespace QqClassSync.Services;

/// <summary>
/// 把老师口中的日期说法换算成具体日期。
///
/// 支持：今天 / 明天 / 后天 / 大后天 / 周一 / 星期三 / 这周X / 下周X / 12月5日。
/// 只接受「今天及未来 <see cref="MaxDaysAhead"/> 天内」：
///   - 过去：ClassIsland 的临时层对已过去的日期没有意义，明确拒绝；
///   - 太远：避免一次创建一堆临时层，超出范围也明确拒绝，不猜。
///
/// 纯函数，不读系统时间，便于单测。
/// </summary>
public static class RelativeDateResolver
{
    /// <summary>最多提前多少天。14 天足以覆盖「下周任意一天」。</summary>
    public const int MaxDaysAhead = 14;

    /// <summary>可识别的日期说法（供解析器复用）。</summary>
    public const string TokenPattern =
        @"今天|今日|今儿|明天|明日|大后天|后天|(?:下|这|本)?(?:周|星期)[一二三四五六日天1-7]|[0-9]{1,2}\s*月\s*[0-9]{1,2}\s*[日号]|[0-9]{1,2}/[0-9]{1,2}";

    private static readonly Regex TokenRegex = new(TokenPattern, RegexOptions.Compiled);
    private static readonly Regex WeekdayRegex = new(
        @"^(?<scope>下|这|本)?(?:周|星期)(?<day>[一二三四五六日天1-7])$",
        RegexOptions.Compiled);
    private static readonly Regex MonthDayRegex = new(
        @"^(?<month>[0-9]{1,2})\s*月\s*(?<day>[0-9]{1,2})\s*[日号]$",
        RegexOptions.Compiled);
    private static readonly Regex SlashRegex = new(
        @"^(?<month>[0-9]{1,2})/(?<day>[0-9]{1,2})$",
        RegexOptions.Compiled);

    /// <summary>从一段文本里取出第一个日期说法（没有返回 null）。</summary>
    public static string? Extract(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = TokenRegex.Match(text);
        return match.Success ? match.Value.Trim() : null;
    }

    /// <summary>解析日期说法；空字符串按今天处理。</summary>
    public static bool TryResolve(string? token, DateTime today, out DateTime date, out string error)
    {
        var todayDate = today.Date;
        date = todayDate;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(token))
        {
            return true;
        }

        var text = token.Trim();
        switch (text)
        {
            case "今天" or "今日" or "今儿":
                return true;
            case "明天" or "明日":
                date = todayDate.AddDays(1);
                break;
            case "后天":
                date = todayDate.AddDays(2);
                break;
            case "大后天":
                date = todayDate.AddDays(3);
                break;
            default:
                if (WeekdayRegex.Match(text) is { Success: true } weekday)
                {
                    date = ResolveWeekday(weekday.Groups["scope"].Value, weekday.Groups["day"].Value, todayDate);
                }
                else if (MonthDayRegex.Match(text) is { Success: true } monthDay)
                {
                    if (!TryResolveMonthDay(
                            monthDay.Groups["month"].Value,
                            monthDay.Groups["day"].Value,
                            todayDate,
                            out date))
                    {
                        error = $"「{text}」不是有效日期";
                        return false;
                    }
                }
                else if (SlashRegex.Match(text) is { Success: true } slash)
                {
                    if (!TryResolveMonthDay(
                            slash.Groups["month"].Value,
                            slash.Groups["day"].Value,
                            todayDate,
                            out date))
                    {
                        error = $"「{text}」不是有效日期";
                        return false;
                    }
                }
                else
                {
                    error = $"没看懂日期「{text}」";
                    return false;
                }

                break;
        }

        if (date < todayDate)
        {
            error = $"「{text}」是过去的日期，只支持今天及以后的调课";
            return false;
        }

        if ((date - todayDate).TotalDays > MaxDaysAhead)
        {
            error = $"「{text}」距今超过 {MaxDaysAhead} 天，暂不支持提前那么久调课";
            return false;
        }

        return true;
    }

    /// <summary>给老师看的日期写法：今天/明天/后天/大后天/周X（M月D日）。</summary>
    public static string Describe(DateTime date, DateTime today)
    {
        var target = date.Date;
        var delta = (target - today.Date).Days;
        return delta switch
        {
            0 => "今天",
            1 => "明天",
            2 => "后天",
            3 => "大后天",
            _ => $"{WeekdayName(target)}（{target:M月d日}）"
        };
    }

    /// <summary>命令上的日期标签：空或「今天」返回空串，其它原样（如「明天」）。</summary>
    public static string Label(string? token) =>
        string.IsNullOrWhiteSpace(token) || token.Trim() is "今天" or "今日" or "今儿"
            ? string.Empty
            : token.Trim();

    private static DateTime ResolveWeekday(string scope, string day, DateTime today)
    {
        var target = day switch
        {
            "一" or "1" => 1,
            "二" or "2" => 2,
            "三" or "3" => 3,
            "四" or "4" => 4,
            "五" or "5" => 5,
            "六" or "6" => 6,
            _ => 7
        };

        var todayWeekday = ToWeekday(today);
        var startOfWeek = today.AddDays(1 - todayWeekday);
        return scope switch
        {
            "下" => startOfWeek.AddDays(7 + target - 1),
            "这" or "本" => startOfWeek.AddDays(target - 1),
            // 只说「周三」：取最近的一个周三，今天就是周三则就是今天。
            _ => today.AddDays((target - todayWeekday + 7) % 7)
        };
    }

    private static bool TryResolveMonthDay(string monthText, string dayText, DateTime today, out DateTime date)
    {
        date = today;
        if (!int.TryParse(monthText, out var month) || !int.TryParse(dayText, out var day))
        {
            return false;
        }

        if (month is < 1 or > 12 || day < 1)
        {
            return false;
        }

        try
        {
            var candidate = new DateTime(today.Year, month, day);
            if (candidate < today)
            {
                candidate = new DateTime(today.Year + 1, month, day);
            }

            date = candidate;
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static int ToWeekday(DateTime date) =>
        date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;

    private static string WeekdayName(DateTime date) => ToWeekday(date) switch
    {
        1 => "周一",
        2 => "周二",
        3 => "周三",
        4 => "周四",
        5 => "周五",
        6 => "周六",
        _ => "周日"
    };
}
