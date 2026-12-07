namespace SalesCore.Domain;

/// <summary>期間つきの単価(得意先別単価・仕入単価)。初日と末日を含み、末日が空なら無期限。</summary>
internal interface IPricePeriod
{
    DateOnly ValidFrom { get; }

    DateOnly? ValidTo { get; }

    bool IsActive { get; }
}

/// <summary>
/// 期間つきの単価の登録と引き方(業務ルール集「見積と得意先別単価」2026-11-16 本人の決定。仕入単価も同じ。2026-12-07 本人の決定)。
/// 得意先別単価と仕入単価で同じ決まりにするため、ここに1つだけ置く。
/// </summary>
internal static class PricePeriods
{
    /// <summary>
    /// 新しい期間を、同じ相手・商品の有効な単価 <paramref name="same"/> の中に入れる。
    /// 無期限の前の単価で、初日が新しい初日より前のもの(<c>Closing</c>)は、新しい初日の前日(<c>CloseOn</c>)で閉じる(呼ぶ側が閉じる)。
    /// ほかの重なりは <paramref name="clash"/> の例外で拒む(前の単価は変えない)。
    /// 閉じた時に新しい単価が末日つきなら、前の単価を末日の翌日(<c>ContinueFrom</c>)から無期限で続ける(呼ぶ側が作る)。
    /// </summary>
    public static (T? Closing, DateOnly? CloseOn, DateOnly? ContinueFrom) Fit<T>(
        IReadOnlyCollection<T> same, DateOnly validFrom, DateOnly? validTo, Func<T, Exception> clash) where T : class, IPricePeriod
    {
        if (validTo < validFrom)
        {
            throw new InvalidInputException($"末日({validTo})は初日({validFrom})より前にできない。", nameof(validTo));
        }
        var closing = same.SingleOrDefault(p => p.ValidTo is null && p.ValidFrom < validFrom);
        // 閉じる単価がある時だけ前日を計算する(その時は初日が前の単価の初日より後なので、日付の最小値にならない。PR #24 の AIレビュー3回目)
        DateOnly? closeOn = closing is null ? null : validFrom.AddDays(-1);
        // 閉じた後の期間で重なりを見る。拒む時は、前の単価を閉じる前に止める
        if (same.FirstOrDefault(p => Overlaps(p.ValidFrom, p == closing ? closeOn : p.ValidTo, validFrom, validTo)) is { } other)
        {
            throw clash(other);
        }
        // 末日が日付の最大値なら、続ける日が無い(翌日を作れない。無期限のつもりで入れても 500 にしない。PR #24 の AIレビュー2回目)
        DateOnly? continueFrom = closing is not null && validTo is { } end && end < DateOnly.MaxValue ? end.AddDays(1) : null;
        return (closing, closeOn, continueFrom);
    }

    /// <summary>その日に有効か(無効の単価は外す)。</summary>
    public static bool Covers(this IPricePeriod price, DateOnly date) =>
        price.IsActive && price.ValidFrom <= date && (price.ValidTo is null || date <= price.ValidTo);

    /// <summary>重なりの理由に出す期間。</summary>
    public static string PeriodText(this IPricePeriod price) =>
        $"{price.ValidFrom:yyyy-MM-dd}〜{price.ValidTo?.ToString("yyyy-MM-dd") ?? "無期限"}";

    private static bool Overlaps(DateOnly from1, DateOnly? to1, DateOnly from2, DateOnly? to2) =>
        (to1 is null || from2 <= to1) && (to2 is null || from1 <= to2);
}
