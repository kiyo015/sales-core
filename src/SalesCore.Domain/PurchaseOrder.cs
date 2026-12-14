namespace SalesCore.Domain;

/// <summary>発注の状態。発注済 → 一部入荷 → 入荷済 ／ 取消。承認は無い(2026-12-11 本人の決定)。</summary>
public enum PurchaseOrderStatus
{
    /// <summary>発注済(まだ1つも入荷していない)</summary>
    Ordered,

    /// <summary>一部入荷</summary>
    PartiallyReceived,

    /// <summary>入荷済(全明細が発注の数量まで入荷した)</summary>
    Received,

    /// <summary>取消</summary>
    Cancelled,
}

/// <summary>状態ごとにできる操作。発注の操作と、画面がボタンを出すか(Day71)の両方がこれを見る。</summary>
public static class PurchaseOrderStatusRules
{
    /// <summary>取り消せるのは発注済だけ(入荷の累計が0の時。2026-12-11 本人の決定、2026-12-14 に言い直し)。</summary>
    public static bool CanCancel(this PurchaseOrderStatus status) => status is PurchaseOrderStatus.Ordered;

    /// <summary>入荷できるのは発注済と一部入荷。</summary>
    public static bool CanReceive(this PurchaseOrderStatus status) => status is PurchaseOrderStatus.Ordered or PurchaseOrderStatus.PartiallyReceived;
}

/// <summary>発注明細と、その明細について入荷する数量の組。</summary>
public readonly record struct PurchaseLineQuantity(PurchaseOrderLine Line, decimal Quantity);

/// <summary>
/// 発注(業務ルール集「5. 購買」)。購買が登録すると発注済で始まる(承認は無い。2026-12-11 本人の決定)。
/// 入荷する倉庫は発注に1つ。納期は持たない。取消は状態で表し、削除しない。状態は飛び越えない。
/// 状態は入荷の累計から決め直すので、不合格と仕入の取消で累計が戻れば状態も戻る(購買の発注だけの例外。2026-12-14 本人の決定)。
/// </summary>
public sealed class PurchaseOrder
{
    private readonly List<PurchaseOrderLine> _lines = [];

    private PurchaseOrder()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    /// <param name="today">日本時間の今日。発注日はこの日まで(2026-12-11 本人の決定。受注日・入金日と同じ)。</param>
    public PurchaseOrder(Supplier supplier, Warehouse warehouse, DateOnly orderedOn, IEnumerable<PurchaseOrderLine> lines, DateOnly today)
    {
        if (orderedOn > today)
        {
            throw new InvalidInputException($"発注日 {orderedOn:yyyy-MM-dd} は、今日({today:yyyy-MM-dd})より先にできない。", nameof(orderedOn));
        }
        _lines = lines.ToList();
        if (_lines.Count == 0)
        {
            throw new InvalidInputException("発注には明細が1行以上要る。", nameof(lines));
        }
        Supplier = supplier;
        Warehouse = warehouse;
        OrderedOn = orderedOn;
    }

    public long Id { get; private set; }

    public IReadOnlyList<PurchaseOrderLine> Lines => _lines;

    public Supplier Supplier { get; private set; } = null!;

    /// <summary>入荷する倉庫(2026-12-11 本人の決定。発注に1つ)。</summary>
    public Warehouse Warehouse { get; private set; } = null!;

    /// <summary>発注日。単価は、この日に有効な仕入単価(明細で指定しなければ)。</summary>
    public DateOnly OrderedOn { get; private set; }

    public PurchaseOrderStatus Status { get; private set; } = PurchaseOrderStatus.Ordered;

    /// <summary>税抜合計(明細金額の合計)。仕入の明細に税率を写し、消費税は仕入先の請求書で丸める(2026-12-14 本人の決定)。</summary>
    public Money Amount => _lines.Aggregate(Money.Zero, (total, line) => total + line.Amount);

    /// <summary>取り消せるのは発注済(入荷の累計が0の時)だけ。</summary>
    public void Cancel()
    {
        Require(Status.CanCancel(), "取消");
        Status = PurchaseOrderStatus.Cancelled;
    }

    /// <summary>
    /// 入荷する。入荷した数を明細の累計に足し、検収待ちの入荷を返す(在庫と仕入は検収で動く)。累計は発注の数量まで。
    /// 全行を確かめてから足す(途中の行で止まると、一部の行だけ入荷した状態が残る)。
    /// </summary>
    /// <param name="today">日本時間の今日。入荷日は発注日からこの日まで(2026-12-14 本人の決定)。</param>
    public GoodsReceipt Receive(DateOnly receivedOn, IEnumerable<PurchaseLineQuantity> lines, DateOnly today)
    {
        if (receivedOn < OrderedOn)
        {
            throw new InvalidInputException($"入荷日 {receivedOn:yyyy-MM-dd} は、発注日({OrderedOn:yyyy-MM-dd})より前にできない。", nameof(receivedOn));
        }
        if (receivedOn > today)
        {
            throw new InvalidInputException($"入荷日 {receivedOn:yyyy-MM-dd} は、今日({today:yyyy-MM-dd})より先にできない。", nameof(receivedOn));
        }
        var list = lines.ToList();
        if (list.Count == 0)
        {
            throw new InvalidInputException("入荷の明細が1行以上要る。", nameof(lines));
        }
        if (list.Any(l => !_lines.Contains(l.Line)))
        {
            throw new InvalidInputException("この発注の明細ではない。", nameof(lines));
        }
        if (list.Select(l => l.Line).Distinct().Count() != list.Count)
        {
            throw new InvalidInputException("同じ明細が2度入っている。", nameof(lines));
        }
        foreach (var (_, quantity) in list)
        {
            SalesOrderLine.EnsureQuantity(quantity, nameof(lines));
        }
        Require(Status.CanReceive(), "入荷");
        foreach (var (line, quantity) in list)
        {
            line.EnsureCanReceive(quantity);
        }
        foreach (var (line, quantity) in list)
        {
            line.Receive(quantity);
        }
        UpdateStatus();
        return new GoodsReceipt(this, receivedOn, list.Select(l => new GoodsReceiptLine(l.Line, l.Quantity)).ToList());
    }

    /// <summary>
    /// 検収で不合格の数と、取り消した仕入の数を残りに戻す(2026-12-14 本人の決定。同じ発注で入荷し直せる)。
    /// 状態は累計から決め直す。全部戻れば発注済に戻り、取り消せる(2026-12-14 本人の決定)。
    /// </summary>
    internal void Return(PurchaseOrderLine line, decimal quantity)
    {
        line.Return(quantity);
        UpdateStatus();
    }

    private void UpdateStatus() => Status =
        _lines.All(line => line.RemainingQuantity == 0m) ? PurchaseOrderStatus.Received
        : _lines.All(line => line.ReceivedQuantity == 0m) ? PurchaseOrderStatus.Ordered
        : PurchaseOrderStatus.PartiallyReceived;

    private void Require(bool allowed, string operation)
    {
        if (!allowed)
        {
            throw new BusinessRuleException($"状態が {Status} の発注は{operation}できない。");
        }
    }
}

/// <summary>
/// 発注明細。数量と単価の決まりは受注明細と同じ(業務ルール集「1. 金額と数量」)。
/// 単価は決めた時点の値を写す(後で仕入単価を改定・無効にしても変わらない。2026-12-07 本人の決定)。
/// </summary>
public sealed class PurchaseOrderLine
{
    private PurchaseOrderLine()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    public PurchaseOrderLine(Product product, decimal quantity, decimal unitCost)
    {
        SalesOrderLine.EnsureLine(quantity, unitCost);
        Product = product;
        Quantity = quantity;
        UnitCost = unitCost;
    }

    public long Id { get; private set; }

    public Product Product { get; private set; } = null!;

    /// <summary>発注数量。</summary>
    public decimal Quantity { get; private set; }

    /// <summary>発注の時点の単価。</summary>
    public decimal UnitCost { get; private set; }

    /// <summary>入荷した数量の累計(分割入荷)。発注数量まで(Domain と DB の検査制約 ck_purchase_order_lines_received)。</summary>
    public decimal ReceivedQuantity { get; private set; }

    /// <summary>仕入の数量の累計(検収の合格 − 取り消した仕入)。仕入の額の累計差分に使う(業務ルール集「1.」)。</summary>
    public decimal PurchasedQuantity { get; private set; }

    /// <summary>まだ入荷していない数量。</summary>
    public decimal RemainingQuantity => Quantity - ReceivedQuantity;

    /// <summary>明細金額(税抜)。単価 × 数量を四捨五入。</summary>
    public Money Amount => Money.Round(UnitCost * Quantity);

    internal void EnsureCanReceive(decimal quantity)
    {
        if (quantity > RemainingQuantity)
        {
            throw new BusinessRuleException(
                $"{Product.Code} は発注の数量を超えて入荷できない(入荷 {quantity:0.###}、残り {RemainingQuantity:0.###})。");
        }
    }

    internal void Receive(decimal quantity)
    {
        EnsureCanReceive(quantity);
        ReceivedQuantity += quantity;
    }

    /// <summary>
    /// 仕入の累計を動かし、仕入の額を累計差分で返す(取消は負の数)。
    /// 33.33円 × 1個を3回仕入れても 33・34・33 で、一括の 100円と合う(1回ごとに丸めると 99円)。
    /// </summary>
    internal Money Purchase(decimal quantity)
    {
        var before = PurchasedAmount;
        PurchasedQuantity += quantity;
        return PurchasedAmount - before;
    }

    private Money PurchasedAmount => Money.Round(UnitCost * PurchasedQuantity);

    internal void Return(decimal quantity)
    {
        if (quantity > ReceivedQuantity)
        {
            // 入荷した数(合格・取り消した仕入)しか戻さないので、ここに来るのは累計が壊れた時だけ
            throw new InvalidOperationException($"{Product.Code} の入荷の累計 {ReceivedQuantity:0.###} より多く戻そうとした({quantity:0.###})。");
        }
        ReceivedQuantity -= quantity;
    }
}
