namespace SalesCore.Domain;

/// <summary>
/// 仕入先の請求書の状態。照合済 ／ 不一致 → 照合済・取消(2026-12-16 本人の決定)。
/// 支払済の状態は持たず、未払の額で表す(2026-12-17 本人の決定。販売の請求書と同じ)。
/// </summary>
public enum SupplierInvoiceStatus
{
    /// <summary>照合済(税率ごとの額が自社の仕入と1円も違わない。支払える)</summary>
    Matched,

    /// <summary>不一致(支払えない。照合し直すか取り消す)</summary>
    Unmatched,

    /// <summary>取消(不一致の請求書だけ取り消せる)</summary>
    Cancelled,
}

/// <summary>税率ごとの差額。どちらかに無い税率は 0 円として比べる。</summary>
public sealed record SupplierInvoiceDifference(TaxRate Rate, Money InvoiceTaxable, Money PurchaseTaxable, Money InvoiceTax, Money PurchaseTax);

/// <summary>
/// 仕入先の請求書(2026-12-16 本人の決定)。請求書を作るのは仕入先で、自社は照合するだけ。
/// 締め日以前の未照合の仕入(赤伝は元の仕入日で数える)を税率ごとに合計し、税率ごとに1回丸めた消費税と、
/// 請求書の税率ごとの税抜額・消費税が1円も違わなければ照合済(仕入に請求書が付く)。違えば不一致で、仕入は押さえない。
/// </summary>
public sealed class SupplierInvoice
{
    // 額の列は numeric(15,0)。超えると DB の桁あふれ(500)になるので、その前に入力の誤りとして止める(入金と同じ。PR #46 の AIレビューの Important)
    private const decimal MaxYen = 999_999_999_999_999m;

    private readonly List<SupplierInvoiceTaxLine> _taxLines = [];
    private readonly List<PurchaseRecord> _purchaseRecords = [];

    private SupplierInvoice()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    public long Id { get; private set; }

    public Supplier Supplier { get; private set; } = null!;

    /// <summary>仕入先が付けた請求書番号。同じ仕入先では重複しない(取り消したものも含む)。</summary>
    public string SupplierInvoiceNumber { get; private set; } = "";

    public DateOnly ClosingDate { get; private set; }

    public SupplierInvoiceStatus Status { get; private set; }

    /// <summary>請求額(請求書の税抜額と消費税の合計)。</summary>
    public Money TotalAmount { get; private set; }

    /// <summary>支払期限。登録の時に、仕入先の支払条件と締め日から決める(2026-12-17 本人の決定。期限を過ぎても支払は止めない)。</summary>
    public DateOnly DueDate { get; private set; }

    /// <summary>
    /// 支払った額(割当の合計)。割当を読み込まなくても分かるように行に持つ(DB の検査制約 ck_supplier_invoices_paid で、
    /// 照合済だけ・請求額と同じ符号・請求額以下に止める)。
    /// </summary>
    public Money PaidAmount { get; private set; }

    /// <summary>未払の額。負の請求書(赤伝だけの締め)は負。</summary>
    public Money Unpaid => TotalAmount - PaidAmount;

    /// <summary>請求書に書いてある税率ごとの税抜額と消費税(入力したもの)。</summary>
    public IReadOnlyList<SupplierInvoiceTaxLine> TaxLines => _taxLines;

    /// <summary>消費税(税率ごとの行の税の合計。月次締めの買掛金に入れる)。行を読み込んでいなければ、0円と取り違えずに止める。</summary>
    public Money TaxAmount => _taxLines.Count > 0
        ? _taxLines.Aggregate(Money.Zero, (total, line) => total + line.TaxAmount)
        : throw new InvalidOperationException($"仕入先の請求書 {Id} の税率ごとの行を読み込んでいない。");

    /// <summary>照合した仕入(照合済の時だけ)。</summary>
    public IReadOnlyList<PurchaseRecord> PurchaseRecords => _purchaseRecords;

    /// <summary>登録して、締め日以前の未照合の仕入と照合する。</summary>
    /// <param name="unmatched">仕入先の、締め日以前(<see cref="PurchaseRecord.CountedOn"/>)の未照合の仕入(ユースケースが集める)。</param>
    /// <param name="today">日本時間の今日。締め日は今日まで。</param>
    public static SupplierInvoice Register(Supplier supplier, string supplierInvoiceNumber, DateOnly closingDate,
        IReadOnlyList<SupplierInvoiceTaxLine> taxLines, IEnumerable<PurchaseRecord> unmatched, DateOnly today)
    {
        var number = supplierInvoiceNumber.Trim();
        if (number.Length == 0)
        {
            throw new InvalidInputException("仕入先の請求書番号を入れる。", nameof(supplierInvoiceNumber));
        }
        if (number.Length > 50)
        {
            throw new InvalidInputException("仕入先の請求書番号は50文字まで。", nameof(supplierInvoiceNumber));
        }
        if (!supplier.IsClosingDate(closingDate))
        {
            throw new InvalidInputException($"{closingDate:yyyy-MM-dd} は仕入先 {supplier.Code} の締め日でない。", nameof(closingDate));
        }
        if (closingDate > today)
        {
            throw new InvalidInputException($"締め日 {closingDate:yyyy-MM-dd} は今日({today:yyyy-MM-dd})まで。", nameof(closingDate));
        }
        if (taxLines.Count == 0)
        {
            throw new InvalidInputException("税率ごとの額を1行以上入れる。", nameof(taxLines));
        }
        var twice = taxLines.GroupBy(l => l.TaxRate).FirstOrDefault(g => g.Count() > 1);
        if (twice is not null)
        {
            throw new InvalidInputException($"税率 {twice.Key} の行が2行以上ある。1枚の請求書に同じ税率は1行。", nameof(taxLines));
        }
        foreach (var line in taxLines)
        {
            if (Math.Abs(line.TaxableAmount.Yen) > MaxYen || Math.Abs(line.TaxAmount.Yen) > MaxYen)
            {
                throw new InvalidInputException(
                    $"{line.TaxRate} の税抜額({line.TaxableAmount.Yen:#,0} 円)と消費税({line.TaxAmount.Yen:#,0} 円)は15桁まで。", nameof(taxLines));
            }
        }
        var total = taxLines.Aggregate(Money.Zero, (sum, l) => sum + l.TaxableAmount + l.TaxAmount);
        if (Math.Abs(total.Yen) > MaxYen)
        {
            throw new InvalidInputException($"請求額({total.Yen:#,0} 円)は15桁まで。", nameof(taxLines));
        }
        var invoice = new SupplierInvoice
        {
            Supplier = supplier,
            SupplierInvoiceNumber = number,
            ClosingDate = closingDate,
            DueDate = supplier.DueDateFor(closingDate),
            TotalAmount = total,
        };
        invoice._taxLines.AddRange(taxLines);
        invoice.Match(unmatched);
        return invoice;
    }

    /// <summary>
    /// 請求書と仕入を税率ごとに比べた差額(差の無い税率は入れない。税率の高い順)。仕入の消費税は税率ごとに1回丸める。
    /// どちらかに無い税率は 0 円として比べる。
    /// </summary>
    public IReadOnlyList<SupplierInvoiceDifference> Compare(IEnumerable<PurchaseRecord> records)
    {
        var purchases = TaxCalculator.Calculate(records.SelectMany(r => r.Lines).Select(l => new TaxableLine(l.Amount, l.TaxRate))).Summaries;
        return _taxLines.Select(l => l.TaxRate).Union(purchases.Select(s => s.Rate))
            .OrderByDescending(rate => rate.Percent)
            .Select(rate =>
            {
                var invoice = _taxLines.SingleOrDefault(l => l.TaxRate == rate);
                var purchase = purchases.SingleOrDefault(s => s.Rate == rate);
                return new SupplierInvoiceDifference(rate,
                    invoice?.TaxableAmount ?? Money.Zero, purchase.TaxableAmount, invoice?.TaxAmount ?? Money.Zero, purchase.Tax);
            })
            .Where(d => d.InvoiceTaxable != d.PurchaseTaxable || d.InvoiceTax != d.PurchaseTax)
            .ToList();
    }

    /// <summary>不一致の請求書を、今の未照合の仕入でもう一度照合する(仕入を直した後)。</summary>
    public void Rematch(IEnumerable<PurchaseRecord> unmatched)
    {
        EnsureUnmatched("照合し直せない");
        Match(unmatched);
    }

    /// <summary>不一致の請求書を取り消す(訂正の請求書が来たら、取り消して登録し直す)。照合済は取り消せない。</summary>
    public void Cancel()
    {
        EnsureUnmatched("取り消せない");
        Status = SupplierInvoiceStatus.Cancelled;
    }

    internal void Pay(Money amount) => PaidAmount += amount;

    /// <summary>差額の理由。差が無く仕入があれば null。</summary>
    public static string? Reason(DateOnly closingDate, IReadOnlyList<SupplierInvoiceDifference> differences, bool hasPurchases)
    {
        var parts = differences.SelectMany(d => new[]
        {
            d.InvoiceTaxable == d.PurchaseTaxable ? null : Part(d.Rate, "税抜額", d.InvoiceTaxable, d.PurchaseTaxable),
            d.InvoiceTax == d.PurchaseTax ? null : Part(d.Rate, "消費税", d.InvoiceTax, d.PurchaseTax),
        }).OfType<string>().ToList();
        var detail = parts.Count == 0 ? "" : string.Join("、", parts) + "。";
        if (!hasPurchases)
        {
            return $"{closingDate:yyyy-MM-dd} 締めまでに照合する仕入が無い。{detail}";
        }
        return parts.Count == 0 ? null : $"{closingDate:yyyy-MM-dd} 締めの仕入と合わない: {detail}";
    }

    private static string Part(TaxRate rate, string what, Money invoice, Money purchase) =>
        $"{rate} の{what}は請求書 {invoice.Yen:#,0} 円・仕入 {purchase.Yen:#,0} 円(差 {invoice.Yen - purchase.Yen:#,0} 円)";

    // 集めた仕入を確かめてから比べ、1円も違わなければ仕入に請求書を付ける(違えば仕入は押さえない)
    private void Match(IEnumerable<PurchaseRecord> unmatched)
    {
        var records = unmatched.ToList();
        foreach (var record in records)
        {
            if (record.Supplier.Code != Supplier.Code)
            {
                throw new BusinessRuleException($"仕入先 {record.Supplier.Code} の仕入は、仕入先 {Supplier.Code} の請求書と照合できない。");
            }
            if (record.CountedOn > ClosingDate)
            {
                throw new BusinessRuleException($"{record.CountedOn:yyyy-MM-dd} の仕入は、{ClosingDate:yyyy-MM-dd} 締めの請求書と照合できない。");
            }
            if (record.SupplierInvoice is not null || record.SupplierInvoiceId is not null)
            {
                throw new BusinessRuleException($"仕入 {record.Id} は照合済。");
            }
        }
        if (records.Count == 0 || Compare(records).Count > 0)
        {
            Status = SupplierInvoiceStatus.Unmatched;
            return;
        }
        Status = SupplierInvoiceStatus.Matched;
        foreach (var record in records)
        {
            record.MatchTo(this);
            _purchaseRecords.Add(record);
        }
    }

    private void EnsureUnmatched(string action)
    {
        if (Status != SupplierInvoiceStatus.Unmatched)
        {
            throw new BusinessRuleException($"{(Status == SupplierInvoiceStatus.Matched ? "照合済" : "取り消した")}の請求書は{action}。");
        }
    }
}

/// <summary>仕入先の請求書の税率ごとの行(請求書に書いてある額を入力したもの)。</summary>
public sealed class SupplierInvoiceTaxLine
{
    private SupplierInvoiceTaxLine()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    public SupplierInvoiceTaxLine(TaxRate taxRate, Money taxableAmount, Money taxAmount)
    {
        TaxRate = taxRate;
        TaxableAmount = taxableAmount;
        TaxAmount = taxAmount;
    }

    public long Id { get; private set; }

    public TaxRate TaxRate { get; private set; }

    public Money TaxableAmount { get; private set; }

    public Money TaxAmount { get; private set; }
}
