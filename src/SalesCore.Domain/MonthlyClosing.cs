namespace SalesCore.Domain;

/// <summary>
/// 月次締め(年月ごと)。締めた時に、請求先 × 年月の売掛金の残高(期首 ＋ 売上 ＋ 消費税 − 入金 ＝ 期末)と、
/// 仕入先 × 年月の買掛金の残高(期首 ＋ 仕入 ＋ 消費税 − 支払 ＝ 期末。2026-12-18 本人の決定で同じ締めで一緒に確定する)を確定する。
/// 締めた月の末日以前の日付では、出荷の確定・返品・入金・請求の締め・検収・支払・仕入先の請求書の登録と照合し直しをしない
/// (<see cref="EnsureOpen"/>。業務ルール集「4. 請求」の「月次締め」と「5. 購買」の「買掛金と月次締め」)。
/// </summary>
public sealed class MonthlyClosing
{
    private readonly List<ReceivableBalance> _balances = [];
    private readonly List<PayableBalance> _payables = [];

    private MonthlyClosing()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    private MonthlyClosing(DateOnly month, List<ReceivableBalance> balances)
    {
        Month = month;
        _balances = balances;
    }

    public long Id { get; private set; }

    /// <summary>締めた月(1日)。</summary>
    public DateOnly Month { get; private set; }

    /// <summary>締めた月の末日。この日以前の日付は入れられない。</summary>
    public DateOnly LastDay => Month.AddMonths(1).AddDays(-1);

    /// <summary>請求先ごとの残高。期首も月の額も全部0の請求先は行を作らない。請求先のコードの順。</summary>
    public IReadOnlyList<ReceivableBalance> Balances => _balances;

    /// <summary>仕入先ごとの買掛金の残高。期首も月の額も全部0の仕入先は行を作らない。仕入先のコードの順。</summary>
    public IReadOnlyList<PayableBalance> Payables => _payables;

    /// <summary>
    /// 月を締めて残高を確定する。売上は売上日の月に税抜で、消費税は請求書の締め日の月に、入金は入金日の月に入れる
    /// (2026-11-26 本人の決定。消費税は請求書ごとに決まるので、未請求の売上は税抜のまま残高に入る)。打ち消しの入金は取り消した日の月で引く。
    /// 買掛金も同じ形で、仕入は仕入日の月に税抜で、消費税は照合済の仕入先の請求書の締め日の月に、支払は支払日の月に入れる(2026-12-18 本人の決定)。
    /// </summary>
    /// <param name="previous">前の月の月次締め(残高を読み込んだもの)。最初の締めは null。</param>
    /// <param name="firstTransactionDate">売上・入金の一番古い日付。最初の締めだけで使う(その月から締める)。</param>
    /// <param name="salesRecords">その月の売上と、月末までの未請求の売上(締め忘れの検査に使う)。</param>
    /// <param name="invoices">請求書(締め日がその月のものの税を入れる。締め忘れの検査にはその月以後の締め日のものも使う)。</param>
    /// <param name="receipts">その月の入金(打ち消しの入金も)。</param>
    /// <param name="purchaseRecords">その月の仕入と、月末までに数える未照合の仕入(照合待ちの検査に使う。赤伝は元の仕入も読み込む)。</param>
    /// <param name="supplierInvoices">仕入先の請求書(照合済で締め日がその月のものの税を入れる。照合待ちの検査にはその月以後の締め日のものも使う)。</param>
    /// <param name="payments">その月の支払(打ち消しの支払も)。</param>
    public static MonthlyClosing Close(int year, int month, DateOnly today, MonthlyClosing? previous, DateOnly? firstTransactionDate,
        IEnumerable<SalesRecord> salesRecords, IEnumerable<Invoice> invoices, IEnumerable<Receipt> receipts,
        IEnumerable<PurchaseRecord>? purchaseRecords = null, IEnumerable<SupplierInvoice>? supplierInvoices = null, IEnumerable<Payment>? payments = null)
    {
        if (year is < 1 or > 9998 || month is < 1 or > 12)
        {
            throw new InvalidInputException($"{year}年{month}月は締められる年月ではない。");
        }
        var closing = new MonthlyClosing(new DateOnly(year, month, 1), []);
        var first = closing.Month;
        var last = closing.LastDay;
        if (last >= today)
        {
            throw new InvalidInputException($"{Name(first)}はまだ終わっていない(今日は {today:yyyy-MM-dd})。月が終わってから締める。");
        }
        if (previous is not null)
        {
            if (previous.Month >= first) throw new BusinessRuleException($"{Name(previous.Month)}まで締め済み。{Name(first)}は締められない。");
            if (previous.Month.AddMonths(1) != first) throw new BusinessRuleException($"{Name(previous.Month.AddMonths(1))}を先に締める。");
        }
        else
        {
            // 最初の締めは取引の一番古い月から(2026-11-26 本人の決定)。期首は0
            var firstMonth = firstTransactionDate ?? throw new BusinessRuleException("締める取引(売上・入金・仕入・支払)が無い。");
            if (firstMonth.AddDays(1 - firstMonth.Day) != first)
            {
                throw new BusinessRuleException($"最初の月次締めは、取引の一番古い月({Name(firstMonth)})から締める。");
            }
        }

        var sales = salesRecords.ToList();
        var billed = invoices.ToList();
        var paid = receipts.ToList();
        var purchases = (purchaseRecords ?? []).ToList();
        var matched = (supplierInvoices ?? []).Where(i => i.Status == SupplierInvoiceStatus.Matched).ToList();
        var settled = (payments ?? []).ToList();
        EnsureBilled(year, month, sales, billed);
        EnsureMatched(year, month, purchases, matched);

        bool InMonth(DateOnly date) => date >= first && date <= last;
        var opening = (previous?.Balances ?? []).ToDictionary(b => Loaded(b.BillingCustomer, "残高", b.Id), b => b.Closing);
        var monthSales = sales.Where(r => InMonth(r.RecordedOn)).ToLookup(r => Loaded(r.BillingCustomer, "売上", r.Id));
        var monthTax = billed.Where(i => InMonth(i.ClosingDate)).ToLookup(i => Loaded(i.BillingCustomer, "請求書", i.Id));
        var monthReceipts = paid.Where(r => InMonth(r.ReceivedOn)).ToLookup(r => Loaded(r.BillingCustomer, "入金", r.Id));

        foreach (var customer in opening.Keys.Concat(monthSales.Select(g => g.Key)).Concat(monthTax.Select(g => g.Key))
                     .Concat(monthReceipts.Select(g => g.Key)).Distinct().OrderBy(c => c.Code, StringComparer.Ordinal))
        {
            var balance = new ReceivableBalance(customer, opening.GetValueOrDefault(customer),
                Sum(monthSales[customer], r => r.Amount), Sum(monthTax[customer], i => i.TaxAmount), Sum(monthReceipts[customer], r => r.Amount));
            if (balance.Opening.Yen != 0m || balance.Sales.Yen != 0m || balance.Tax.Yen != 0m || balance.Received.Yen != 0m)
            {
                closing._balances.Add(balance);
            }
        }

        var payableOpening = (previous?.Payables ?? []).ToDictionary(b => Loaded(b.Supplier, "買掛金の残高", b.Id), b => b.Closing);
        var monthPurchases = purchases.Where(r => InMonth(r.RecordedOn)).ToLookup(r => Loaded(r.Supplier, "仕入", r.Id));
        var monthPayableTax = matched.Where(i => InMonth(i.ClosingDate)).ToLookup(i => Loaded(i.Supplier, "仕入先の請求書", i.Id));
        var monthPayments = settled.Where(p => InMonth(p.PaidOn)).ToLookup(p => Loaded(p.Supplier, "支払", p.Id));
        foreach (var supplier in payableOpening.Keys.Concat(monthPurchases.Select(g => g.Key)).Concat(monthPayableTax.Select(g => g.Key))
                     .Concat(monthPayments.Select(g => g.Key)).Distinct().OrderBy(s => s.Code, StringComparer.Ordinal))
        {
            var balance = new PayableBalance(supplier, payableOpening.GetValueOrDefault(supplier),
                Sum(monthPurchases[supplier], r => r.Amount), Sum(monthPayableTax[supplier], i => i.TaxAmount), Sum(monthPayments[supplier], p => p.Amount));
            if (balance.Opening.Yen != 0m || balance.Purchases.Yen != 0m || balance.Tax.Yen != 0m || balance.Paid.Yen != 0m)
            {
                closing._payables.Add(balance);
            }
        }
        return closing;
    }

    /// <summary>
    /// 日付が月次締めした月(末日まで)に入っていれば止める。出荷の確定・返品・入金・請求の締めの前に呼ぶ。
    /// 締めた月の誤りは、翌月の日付で赤黒にして直す(業務ルール集「締めた後に誤りが見つかったら」)。
    /// </summary>
    /// <param name="latest">一番新しい月次締め。まだ締めていなければ null。</param>
    public static void EnsureOpen(MonthlyClosing? latest, DateOnly date, string what)
    {
        if (latest is not null && date <= latest.LastDay)
        {
            throw new BusinessRuleException($"{what} {date:yyyy-MM-dd} は、月次締めした{Name(latest.Month)}以前の日付。締めた月の誤りは翌月の日付で赤黒にして直す。");
        }
    }

    // その月の締め日の請求書を締めていない請求先があれば止める(2026-11-26 本人の決定)。消費税が翌月にずれないように
    private static void EnsureBilled(int year, int month, List<SalesRecord> sales, List<Invoice> invoices)
    {
        var pending = sales.Where(r => !r.IsBilled)
            .GroupBy(r => Loaded(r.BillingCustomer, "売上", r.Id))
            .Select(g => (Customer: g.Key, ClosingDate: g.Key.ClosingDateIn(year, month), Records: g.ToList()))
            .Where(p => p.Records.Any(r => r.RecordedOn <= p.ClosingDate)
                // 締め日以後の請求書があれば、後から入れた締め日以前の売上は次の請求書に入る(請求の締めの後・月次締めの前は入れてよい)
                && !invoices.Any(i => Loaded(i.BillingCustomer, "請求書", i.Id) == p.Customer && i.ClosingDate >= p.ClosingDate)
                // 今回分が0円以下なら請求書を作らずに次へ回す(Invoice.Create と同じ)ので、締め忘れではない
                && TaxCalculator.Calculate(p.Records.Where(r => r.RecordedOn <= p.ClosingDate).SelectMany(r => r.Lines)
                    .Select(l => new TaxableLine(l.Amount, l.TaxRate))).TotalWithTax.Yen > 0m)
            .OrderBy(p => p.Customer.Code, StringComparer.Ordinal)
            .Select(p => $"{p.Customer.Code}({p.ClosingDate:yyyy-MM-dd} 締め)")
            .ToList();
        if (pending.Count > 0)
        {
            throw new BusinessRuleException($"請求の締めが済んでいない請求先がある: {string.Join("、", pending)}。請求書を締めてから月次締めする。");
        }
    }

    // その月の締め日の仕入先の請求書を照合していない仕入先があれば止める(2026-12-18 本人の決定)。消費税が翌月にずれないように。
    // 売掛金の EnsureBilled と同じ形。赤伝は元の仕入日で数える(照合と同じ)。不一致の請求書は照合済でないので止める
    private static void EnsureMatched(int year, int month, List<PurchaseRecord> purchases, List<SupplierInvoice> matched)
    {
        var pending = purchases.Where(r => !r.IsMatched)
            .GroupBy(r => Loaded(r.Supplier, "仕入", r.Id))
            .Select(g => (Supplier: g.Key, ClosingDate: g.Key.ClosingDateIn(year, month), Records: g.ToList()))
            .Where(p => p.Records.Any(r => r.CountedOn <= p.ClosingDate)
                // 締め日以後の照合済の請求書があれば、後から入れた締め日以前の仕入は次の請求書に入る
                && !matched.Any(i => Loaded(i.Supplier, "仕入先の請求書", i.Id) == p.Supplier && i.ClosingDate >= p.ClosingDate)
                // 未照合の合計が0円以下(赤伝だけなど)なら止めない(2026-12-18 本人の決定。売掛金と同じ)
                && TaxCalculator.Calculate(p.Records.Where(r => r.CountedOn <= p.ClosingDate).SelectMany(r => r.Lines)
                    .Select(l => new TaxableLine(l.Amount, l.TaxRate))).TotalWithTax.Yen > 0m)
            .OrderBy(p => p.Supplier.Code, StringComparer.Ordinal)
            .Select(p => $"{p.Supplier.Code}({p.ClosingDate:yyyy-MM-dd} 締め)")
            .ToList();
        if (pending.Count > 0)
        {
            throw new BusinessRuleException($"仕入先の請求書を照合していない仕入先がある: {string.Join("、", pending)}。照合してから月次締めする。");
        }
    }

    private static string Name(DateOnly month) => $"{month.Year}年{month.Month}月";

    private static Money Sum<T>(IEnumerable<T> items, Func<T, Money> amount) => items.Aggregate(Money.Zero, (total, item) => total + amount(item));

    // 同じ DbContext で読めば、同じ請求先・仕入先は同じオブジェクトになる。読み込んでいなければ、別の取引先と取り違えずに止める
    private static T Loaded<T>(T? party, string what, long id) where T : class =>
        party ?? throw new InvalidOperationException($"{what} {id} の取引先(請求先・仕入先)を読み込んでいない。");
}

/// <summary>買掛金の残高(payable_balances の1行)。仕入先 × 年月。期末 ＝ 期首 ＋ 仕入 ＋ 消費税 − 支払(DB の検査制約でも止める)。</summary>
public sealed class PayableBalance
{
    private PayableBalance()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    internal PayableBalance(Supplier supplier, Money opening, Money purchases, Money tax, Money paid)
    {
        Supplier = supplier;
        Opening = opening;
        Purchases = purchases;
        Tax = tax;
        Paid = paid;
        Closing = opening + purchases + tax - paid;
    }

    public long Id { get; private set; }

    public Supplier Supplier { get; private set; } = null!;

    /// <summary>期首(前の月の期末。最初の月は0)。</summary>
    public Money Opening { get; private set; }

    /// <summary>仕入(税抜。仕入日がその月。赤伝は取り消した日の月に負)。</summary>
    public Money Purchases { get; private set; }

    /// <summary>消費税(締め日がその月の照合済の仕入先の請求書の税)。</summary>
    public Money Tax { get; private set; }

    /// <summary>支払(支払日がその月。打ち消しの支払は負)。</summary>
    public Money Paid { get; private set; }

    /// <summary>期末。負なら、仕入先に払いすぎた額(前払は持たないので、負の請求書が残った時だけ)。</summary>
    public Money Closing { get; private set; }
}

/// <summary>売掛金の残高(receivable_balances の1行)。請求先 × 年月。期末 ＝ 期首 ＋ 売上 ＋ 消費税 − 入金(DB の検査制約でも止める)。</summary>
public sealed class ReceivableBalance
{
    private ReceivableBalance()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    internal ReceivableBalance(Customer billingCustomer, Money opening, Money sales, Money tax, Money received)
    {
        BillingCustomer = billingCustomer;
        Opening = opening;
        Sales = sales;
        Tax = tax;
        Received = received;
        Closing = opening + sales + tax - received;
    }

    public long Id { get; private set; }

    public Customer BillingCustomer { get; private set; } = null!;

    /// <summary>期首(前の月の期末。最初の月は0)。</summary>
    public Money Opening { get; private set; }

    /// <summary>売上(税抜。売上日がその月。返品は負)。</summary>
    public Money Sales { get; private set; }

    /// <summary>消費税(締め日がその月の請求書の税)。</summary>
    public Money Tax { get; private set; }

    /// <summary>入金(入金日がその月。打ち消しの入金は負)。</summary>
    public Money Received { get; private set; }

    /// <summary>期末。負なら前受。</summary>
    public Money Closing { get; private set; }
}
