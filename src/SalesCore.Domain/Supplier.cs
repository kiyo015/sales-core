namespace SalesCore.Domain;

/// <summary>
/// 仕入先。締め日と支払条件(何か月後の何日)を持つ。得意先の締め日・回収条件と同じ形(2026-12-07 本人の決定)。
/// 支払期限は、仕入先の請求書の締め日から決める(段階4の支払。業務ルール集「5. 購買」)。
/// </summary>
public sealed class Supplier
{
    private Supplier()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    /// <param name="paymentMonths">支払月(0=当月・1=翌月・2=翌々月・3=3か月後)。省くと翌月。</param>
    /// <param name="paymentDay">支払日(5・10・15・20・25・31=月末)。省くと月末。</param>
    public Supplier(string code, string name, int closingDay, int paymentMonths = 1, int paymentDay = 31)
    {
        Code = MasterInput.Code(code, "仕入先コード", nameof(code));
        Name = MasterInput.Text(name, "仕入先名", 100, nameof(name));
        PaymentTerms.Validate(closingDay, paymentMonths, paymentDay, "支払", nameof(paymentMonths), nameof(paymentDay));
        ClosingDay = closingDay;
        PaymentMonths = paymentMonths;
        PaymentDay = paymentDay;
    }

    public long Id { get; private set; }

    public string Code { get; private set; } = "";

    public string Name { get; private set; } = "";

    /// <summary>締め日。31 は月末。</summary>
    public int ClosingDay { get; private set; }

    /// <summary>支払月。0=当月・1=翌月・2=翌々月・3=3か月後。</summary>
    public int PaymentMonths { get; private set; } = 1;

    /// <summary>支払日。31 は月末。</summary>
    public int PaymentDay { get; private set; } = 31;

    public bool IsActive { get; private set; } = true;

    /// <summary>その月の締め日(月末締めや、その月に無い日は末日)。得意先と同じ。</summary>
    public DateOnly ClosingDateIn(int year, int month) =>
        new(year, month, Math.Min(ClosingDay, DateTime.DaysInMonth(year, month)));

    /// <summary>仕入先の締め日に合う日付か(仕入先の請求書の締め日。2026-12-16 本人の決定)。</summary>
    public bool IsClosingDate(DateOnly date) => date == ClosingDateIn(date.Year, date.Month);

    /// <summary>今日以前で最も近い締め日(仕入先の請求書の画面の締め日の初期値)。</summary>
    public DateOnly LatestClosingDate(DateOnly today)
    {
        var thisMonth = ClosingDateIn(today.Year, today.Month);
        var previousMonth = today.AddMonths(-1);
        return thisMonth <= today ? thisMonth : ClosingDateIn(previousMonth.Year, previousMonth.Month);
    }

    /// <summary>支払期限。締め日の月から支払月だけ後の月の支払日(その月に無い日は末日)。</summary>
    public DateOnly DueDateFor(DateOnly closingDate) => PaymentTerms.DueDate(closingDate, PaymentMonths, PaymentDay);
}
