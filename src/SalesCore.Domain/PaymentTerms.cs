namespace SalesCore.Domain;

/// <summary>
/// 締め日と「何か月後の何日」の条件(得意先の回収条件と仕入先の支払条件。2026-11-25・2026-12-07 本人の決定)。
/// 得意先と仕入先で同じ選択肢と同じ計算にするため、ここに1つだけ置く。
/// </summary>
internal static class PaymentTerms
{
    /// <summary>選べる締め日と、条件の日。31 は月末。</summary>
    public static readonly IReadOnlySet<int> Days = new HashSet<int> { 5, 10, 15, 20, 25, 31 };

    /// <summary>条件の月の最大(3か月後)。0 は当月。</summary>
    public const int MaxMonths = 3;

    /// <param name="kind">「回収」か「支払」。理由の文に使う。</param>
    public static void Validate(int closingDay, int months, int day, string kind, string monthsParam, string dayParam)
    {
        if (!Days.Contains(closingDay))
        {
            throw new InvalidInputException($"締め日は 5・10・15・20・25・31(月末)から選ぶ({closingDay})。", "closingDay");
        }
        if (months is < 0 or > MaxMonths)
        {
            throw new InvalidInputException($"{kind}月は当月から{MaxMonths}か月後まで({months})。", monthsParam);
        }
        if (!Days.Contains(day))
        {
            throw new InvalidInputException($"{kind}日は 5・10・15・20・25・31(月末)から選ぶ({day})。", dayParam);
        }
        // 当月は、期限が締め日より後になる時だけ(業務ルール集「4. 請求」の「支払期限」)
        if (months == 0 && day <= closingDay)
        {
            throw new InvalidInputException($"当月の{kind}日は、締め日より後の日にする(支払期限が締め日以前になる)。", dayParam);
        }
    }

    /// <summary>その月の締め日。31 は月末で、その月に無い日も末日(2月なら28日か29日)。</summary>
    public static DateOnly ClosingDateIn(int closingDay, int year, int month) =>
        new(year, month, Math.Min(closingDay, DateTime.DaysInMonth(year, month)));

    /// <summary>今日以前で最も近い締め日(締めの画面と仕入先の請求書の画面の初期値。締め日が来るまでは締められない)。</summary>
    public static DateOnly LatestClosingDate(int closingDay, DateOnly today)
    {
        var thisMonth = ClosingDateIn(closingDay, today.Year, today.Month);
        var previousMonth = today.AddMonths(-1);
        return thisMonth <= today ? thisMonth : ClosingDateIn(closingDay, previousMonth.Year, previousMonth.Month);
    }

    /// <summary>期限。締め日の月から <paramref name="months"/> だけ後の月の <paramref name="day"/> 日(その月に無い日は末日)。土日・祝日の調整はしない。</summary>
    public static DateOnly DueDate(DateOnly closingDate, int months, int day)
    {
        var month = closingDate.AddMonths(months);
        return new(month.Year, month.Month, Math.Min(day, DateTime.DaysInMonth(month.Year, month.Month)));
    }
}
