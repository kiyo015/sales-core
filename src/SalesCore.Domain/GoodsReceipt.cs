namespace SalesCore.Domain;

/// <summary>入荷の状態。入荷(検収待ち) → 検収済。入荷の取消は作らない(誤った入荷は、全数を不合格にすれば発注の残りに戻る)。</summary>
public enum GoodsReceiptStatus
{
    /// <summary>入荷(検収待ち)。在庫も仕入もまだ動かない(2026-12-14 本人の決定: 仕入日は検収日)。</summary>
    Received,

    /// <summary>検収済。</summary>
    Inspected,
}

/// <summary>入荷明細と、その明細の検収で合格した数の組。</summary>
public readonly record struct AcceptedQuantity(GoodsReceiptLine Line, decimal Quantity);

/// <summary>
/// 入荷(業務ルール集「5. 購買」)。発注の <see cref="PurchaseOrder.Receive"/> からしか生まれない。
/// 入荷は発注の累計に足すだけで、在庫と仕入は検収で動く。検収で合格した数だけ、検収日に仕入を立てる(2026-12-14 本人の決定)。
/// </summary>
public sealed class GoodsReceipt
{
    private readonly List<GoodsReceiptLine> _lines = [];

    private GoodsReceipt()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    internal GoodsReceipt(PurchaseOrder order, DateOnly receivedOn, List<GoodsReceiptLine> lines)
    {
        PurchaseOrder = order;
        ReceivedOn = receivedOn;
        _lines = lines;
    }

    public long Id { get; private set; }

    public PurchaseOrder PurchaseOrder { get; private set; } = null!;

    /// <summary>入荷日。発注日から日本時間の今日まで(2026-12-14 本人の決定)。</summary>
    public DateOnly ReceivedOn { get; private set; }

    /// <summary>検収日(＝仕入日)。検収するまでは無い。</summary>
    public DateOnly? InspectedOn { get; private set; }

    public GoodsReceiptStatus Status { get; private set; } = GoodsReceiptStatus.Received;

    public IReadOnlyList<GoodsReceiptLine> Lines => _lines;

    /// <summary>
    /// 検収日は入荷日から日本時間の今日まで。ユースケースは棚卸の検査(409)より先に呼ぶ(日付の誤りを先に返す。出荷の確定と同じ順。PR #44 の AIレビューの Minor 5)。
    /// 検収済なら、日付より先に止める(検収済の入荷に誤った日付を送っても 409。PR #45 の AIレビューの Minor 4)。
    /// </summary>
    public void EnsureCanInspectOn(DateOnly inspectedOn, DateOnly today)
    {
        if (Status != GoodsReceiptStatus.Received)
        {
            throw new BusinessRuleException("検収済の入荷はもう検収できない。");
        }
        if (inspectedOn < ReceivedOn)
        {
            throw new InvalidInputException($"検収日 {inspectedOn:yyyy-MM-dd} は、入荷日({ReceivedOn:yyyy-MM-dd})より前にできない。", nameof(inspectedOn));
        }
        if (inspectedOn > today)
        {
            throw new InvalidInputException($"検収日 {inspectedOn:yyyy-MM-dd} は、今日({today:yyyy-MM-dd})より先にできない。", nameof(inspectedOn));
        }
    }

    /// <summary>
    /// 検収する。合格の数は全行に1度ずつ入れる(0以上・入荷数以下)。不合格の数は発注の残りに戻す(2026-12-14 本人の決定)。
    /// 合格が1つでもあれば、検収日の仕入を返す(入庫は <see cref="PurchaseRecord.MoveStocks"/>)。全部不合格なら仕入は無い。
    /// 全行を確かめてから変える(1行でも誤れば、どの行も変えない)。
    /// </summary>
    /// <param name="taxRates">商品ごとの検収日の税率(ユースケースが税率の期間から引いて渡す)。合格の数がある商品の分だけ要る。</param>
    /// <param name="today">日本時間の今日。検収日はこの日まで。</param>
    public PurchaseRecord? Inspect(DateOnly inspectedOn, IEnumerable<AcceptedQuantity> lines, IReadOnlyDictionary<Product, TaxRate> taxRates, DateOnly today)
    {
        EnsureCanInspectOn(inspectedOn, today);
        var list = lines.ToList();
        if (list.Count != _lines.Count || list.Any(l => !_lines.Contains(l.Line)) || list.Select(l => l.Line).Distinct().Count() != list.Count)
        {
            throw new InvalidInputException("検収は、この入荷の全行に合格の数を1度ずつ入れる。", nameof(lines));
        }
        var accepted = list.ToDictionary(l => l.Line, l => l.Quantity);
        foreach (var line in _lines)
        {
            line.EnsureCanAccept(accepted[line]);
        }
        var rates = _lines.Where(line => accepted[line] > 0m).ToDictionary(line => line, line =>
            taxRates.TryGetValue(line.OrderLine.Product, out var rate)
                ? rate
                : throw new InvalidOperationException($"{line.OrderLine.Product.Code} の税率を渡していない。"));
        // ここから変える(上で全行を確かめ終えたので、途中で止まらない)
        var recordLines = rates.Select(pair => PurchaseRecordLine.Of(pair.Key, accepted[pair.Key], pair.Value)).ToList();

        foreach (var line in _lines)
        {
            line.Accept(accepted[line]);
            if (line.Quantity > accepted[line])
            {
                PurchaseOrder.Return(line.OrderLine, line.Quantity - accepted[line]);
            }
        }
        Status = GoodsReceiptStatus.Inspected;
        InspectedOn = inspectedOn;
        return recordLines.Count == 0 ? null : new PurchaseRecord(this, inspectedOn, recordLines, reverses: null);
    }
}

/// <summary>入荷明細。入荷数と、検収で合格した数(検収するまでは無い)。</summary>
public sealed class GoodsReceiptLine
{
    private GoodsReceiptLine()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    internal GoodsReceiptLine(PurchaseOrderLine orderLine, decimal quantity)
    {
        OrderLine = orderLine;
        Quantity = quantity;
    }

    public long Id { get; private set; }

    public PurchaseOrderLine OrderLine { get; private set; } = null!;

    /// <summary>入荷数。</summary>
    public decimal Quantity { get; private set; }

    /// <summary>検収で合格した数(0以上・入荷数以下。DB の検査制約 ck_goods_receipt_lines_quantity)。</summary>
    public decimal? AcceptedQuantity { get; private set; }

    internal void EnsureCanAccept(decimal accepted)
    {
        if (accepted < 0m || accepted > Quantity || accepted * 1000m % 1m != 0m)
        {
            throw new InvalidInputException(
                $"{OrderLine.Product.Code} の合格の数 {accepted} は、0以上・入荷数({Quantity:0.###})以下・小数3桁までにする。", nameof(accepted));
        }
    }

    internal void Accept(decimal accepted) => AcceptedQuantity = accepted;
}

/// <summary>
/// 仕入。検収からしか生まれない(コンストラクタを公開していない。売上と同じ)。税抜で持ち、明細に税率を写す。
/// 消費税は仕入先の請求書ごと・税率ごとに丸める(Day72。2026-12-14 本人の決定)。
/// 取消は赤黒(取り消した日の赤伝。元の仕入は書き換えない)。
/// </summary>
public sealed class PurchaseRecord
{
    private readonly List<PurchaseRecordLine> _lines = [];

    private PurchaseRecord()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    internal PurchaseRecord(GoodsReceipt receipt, DateOnly recordedOn, List<PurchaseRecordLine> lines, PurchaseRecord? reverses)
    {
        GoodsReceipt = receipt;
        Supplier = reverses?.Supplier ?? receipt.PurchaseOrder.Supplier; // 赤伝は元の仕入の仕入先(読み込んだもの)
        RecordedOn = recordedOn;
        _lines = lines;
        Reverses = reverses;
    }

    public long Id { get; private set; }

    /// <summary>この仕入を立てた検収の入荷(赤伝は元の仕入と同じ入荷)。</summary>
    public GoodsReceipt GoodsReceipt { get; private set; } = null!;

    /// <summary>仕入先(発注の仕入先。仕入先の請求書と照合する相手。Day72)。</summary>
    public Supplier Supplier { get; private set; } = null!;

    /// <summary>仕入日。検収日(赤伝は取り消した日。2026-12-14 本人の決定)。</summary>
    public DateOnly RecordedOn { get; private set; }

    public IReadOnlyList<PurchaseRecordLine> Lines => _lines;

    /// <summary>赤伝なら、元の仕入。</summary>
    public PurchaseRecord? Reverses { get; private set; }

    public long? ReversesId { get; private set; }

    /// <summary>赤伝で打ち消された元の仕入。</summary>
    public bool IsCancelled { get; private set; }

    /// <summary>照合した仕入先の請求書(照合済の請求書だけ。未照合なら null)。</summary>
    public SupplierInvoice? SupplierInvoice { get; private set; }

    public long? SupplierInvoiceId { get; private set; }

    /// <summary>
    /// 照合で数える日。赤伝は元の仕入の仕入日で数える(元が未照合なら同じ請求書で打ち消し合う。2026-12-16 本人の決定。
    /// 入金の打ち消しと同じ)。赤伝の日付(<see cref="RecordedOn"/>)は取り消した日のまま。
    /// </summary>
    public DateOnly CountedOn => Reverses?.RecordedOn
        ?? (ReversesId is null ? RecordedOn : throw new InvalidOperationException($"赤伝 {Id} の元の仕入を読み込んでいない。"));

    /// <summary>照合済か(仕入先の請求書が付いている)。月次締めの照合待ちの検査に使う。</summary>
    public bool IsMatched => SupplierInvoiceId is not null || SupplierInvoice is not null;

    /// <summary>照合済の仕入先の請求書を付ける(<see cref="SupplierInvoice"/> の照合だけが呼ぶ)。</summary>
    internal void MatchTo(SupplierInvoice invoice) => SupplierInvoice = invoice;

    /// <summary>税抜金額の合計(赤伝は負)。</summary>
    public Money Amount => _lines.Aggregate(Money.Zero, (total, line) => total + line.Amount);

    /// <summary>
    /// 取り消す(赤黒)。取り消した日の赤伝(数も金額も負)を作り、取り消した数を発注の残りに戻す(2026-12-14 本人の決定)。
    /// 入庫の打ち消しは、赤伝の <see cref="MoveStocks"/>。
    /// </summary>
    /// <param name="today">日本時間の今日。赤伝の日付(入金の取消と同じ)。</param>
    public PurchaseRecord Cancel(DateOnly today)
    {
        if (Reverses is not null || ReversesId is not null)
        {
            throw new BusinessRuleException("赤伝は取り消せない。");
        }
        if (IsCancelled)
        {
            throw new BusinessRuleException($"仕入 {Id} は取り消し済み。");
        }
        var reversal = new PurchaseRecord(GoodsReceipt, today, _lines.Select(line => line.Reverse()).ToList(), reverses: this);
        foreach (var line in _lines)
        {
            GoodsReceipt.PurchaseOrder.Return(line.GoodsReceiptLine.OrderLine, line.Quantity);
        }
        IsCancelled = true;
        return reversal;
    }

    /// <summary>
    /// 仕入の数だけ、仕入日に発注の倉庫へ入庫する(赤伝なら出庫。実在庫が足りなければ止める)。
    /// 在庫の行が無い商品は作って <paramref name="stocks"/> に足す(保存はユースケース)。
    /// </summary>
    public IReadOnlyList<StockMovement> MoveStocks(List<Stock> stocks)
    {
        var warehouse = GoodsReceipt.PurchaseOrder.Warehouse;
        return _lines.Select(line =>
        {
            var stock = stocks.SingleOrDefault(s => s.Product == line.Product && s.Warehouse == warehouse);
            if (stock is null)
            {
                stock = new Stock(line.Product, warehouse);
                stocks.Add(stock);
            }
            return stock.Purchase(line, RecordedOn);
        }).ToList();
    }
}

/// <summary>
/// 仕入明細。単価は発注明細の単価、税率は検収日の税率を写す。
/// 金額は発注明細の仕入の累計で決める累計差分(業務ルール集「1.」。赤伝は負で、元の仕入と1円違うことがある)。
/// </summary>
public sealed class PurchaseRecordLine
{
    private PurchaseRecordLine()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    private PurchaseRecordLine(GoodsReceiptLine receiptLine, Product product, decimal quantity, decimal unitCost, TaxRate taxRate, Money amount)
    {
        GoodsReceiptLine = receiptLine;
        Product = product;
        Quantity = quantity;
        UnitCost = unitCost;
        TaxRate = taxRate;
        Amount = amount;
    }

    internal static PurchaseRecordLine Of(GoodsReceiptLine receiptLine, decimal quantity, TaxRate taxRate) =>
        new(receiptLine, receiptLine.OrderLine.Product, quantity, receiptLine.OrderLine.UnitCost, taxRate, receiptLine.OrderLine.Purchase(quantity));

    internal PurchaseRecordLine Reverse() => new(GoodsReceiptLine, Product, -Quantity, UnitCost, TaxRate, GoodsReceiptLine.OrderLine.Purchase(-Quantity));

    public long Id { get; private set; }

    public GoodsReceiptLine GoodsReceiptLine { get; private set; } = null!;

    public Product Product { get; private set; } = null!;

    /// <summary>数量(赤伝は負)。</summary>
    public decimal Quantity { get; private set; }

    public decimal UnitCost { get; private set; }

    public TaxRate TaxRate { get; private set; }

    /// <summary>税抜金額(赤伝は負)。</summary>
    public Money Amount { get; private set; }
}
