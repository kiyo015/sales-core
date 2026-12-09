namespace SalesCore.Domain;

public enum StocktakeStatus
{
    InProgress,
    Confirmed,
    Cancelled,
}

/// <summary>確定でできたもの。Created は帳簿に無かった商品の在庫(保存する側が足す)。</summary>
public sealed record StocktakeConfirmation(IReadOnlyList<Stock> Created, IReadOnlyList<StockMovement> Movements);

/// <summary>
/// 棚卸(業務ルール集「6. 在庫」。2026-12-08 本人の決定)。開始 → 数えた数を入れる → 確定 の2段。
/// 開始の時に倉庫の帳簿にある商品を全部並べ、全行を数えないと確定できない(数え忘れを黙って0や据え置きにしない)。帳簿に無い商品は足せる。
/// 棚卸日は開始した日。実施中は、その倉庫の出荷・入荷を止める(止めるのは出荷・入荷の側)。実施中は中止でき、確定・中止した棚卸は変えられない。
/// </summary>
public sealed class Stocktake
{
    private readonly List<StocktakeLine> _lines = [];

    private Stocktake()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    public long Id { get; private set; }

    public Warehouse Warehouse { get; private set; } = null!;

    /// <summary>棚卸日(開始した日。調整の入出庫の日付)。</summary>
    public DateOnly CountedOn { get; private set; }

    public StocktakeStatus Status { get; private set; }

    public IReadOnlyList<StocktakeLine> Lines => _lines;

    /// <param name="stocks">在庫(ほかの倉庫の分があってもよい)。実在庫がある商品を、帳簿の数として明細に並べる。</param>
    /// <param name="inProgress">その倉庫の実施中の棚卸(あれば開始できない。同時の開始は DB の一意インデックスが止める)。</param>
    public static Stocktake Start(Warehouse warehouse, DateOnly today, IEnumerable<Stock> stocks, Stocktake? inProgress)
    {
        if (inProgress is { Status: StocktakeStatus.InProgress })
        {
            throw new BusinessRuleException($"倉庫 {warehouse.Code} は棚卸の実施中。確定か中止をしてから始める。");
        }
        var stocktake = new Stocktake { Warehouse = warehouse, CountedOn = today, Status = StocktakeStatus.InProgress };
        stocktake._lines.AddRange(stocks
            .Where(s => s.Warehouse == warehouse && s.OnHandQuantity > 0m)
            .OrderBy(s => s.Product.Code, StringComparer.Ordinal)
            .Select(s => new StocktakeLine(s.Product, s.OnHandQuantity)));
        return stocktake;
    }

    /// <summary>数えた数を入れる(数え直しは上書き)。明細に無い商品は、帳簿の数0で足す。無効な商品は足せない。</summary>
    public void Count(Product product, decimal counted)
    {
        EnsureInProgress();
        if (counted < 0m)
        {
            throw new InvalidInputException($"数えた数は0以上にする({counted})。", nameof(counted));
        }
        if (counted > 0m) SalesOrderLine.EnsureQuantity(counted, nameof(counted)); // 桁は明細の数量と同じ(小数3桁・整数部12桁)
        var line = _lines.SingleOrDefault(l => l.Product == product);
        if (line is null)
        {
            if (!product.IsActive)
            {
                throw new InvalidInputException($"無効な商品 {product.Code} は棚卸に足せない。", nameof(product));
            }
            line = new StocktakeLine(product, 0m);
            _lines.Add(line);
        }
        line.CountedQuantity = counted;
    }

    /// <param name="stocks">この倉庫の在庫(明細の商品の分)。帳簿の数が開始の時と違えば確定しない。</param>
    public StocktakeConfirmation Confirm(IEnumerable<Stock> stocks)
    {
        EnsureInProgress();
        if (_lines.Count == 0)
        {
            throw new BusinessRuleException("明細が無い棚卸は確定できない。商品を数えて足すか、中止する。");
        }
        var uncounted = _lines.Where(l => l.CountedQuantity is null).Select(l => l.Product.Code).ToList();
        if (uncounted.Count > 0)
        {
            throw new BusinessRuleException($"数えていない商品がある({string.Join("、", uncounted)})。全部数えてから確定する。");
        }
        var byProduct = stocks.Where(s => s.Warehouse == Warehouse).ToDictionary(s => s.Product);
        // 先に全部確かめてから動かす(途中で止まって、一部の在庫だけ動いた状態を残さない)
        foreach (var line in _lines)
        {
            var onHand = byProduct.GetValueOrDefault(line.Product)?.OnHandQuantity ?? 0m;
            if (onHand != line.BookQuantity)
            {
                throw new BusinessRuleException(
                    $"{line.Product.Code} の帳簿の数が、棚卸を始めた後に変わった(開始の時 {line.BookQuantity:0.###}、今 {onHand:0.###})。中止して始め直す。");
            }
            var allocated = byProduct.GetValueOrDefault(line.Product)?.AllocatedQuantity ?? 0m;
            if (line.CountedQuantity < allocated)
            {
                throw new BusinessRuleException(
                    $"{line.Product.Code} の数えた数 {line.CountedQuantity:0.###} が、出荷の指示の引当済み {allocated:0.###} より少ない。出荷の指示を取り消してから確定する。");
            }
        }
        var created = new List<Stock>();
        var movements = new List<StockMovement>();
        foreach (var line in _lines.Where(l => l.CountedQuantity != l.BookQuantity))
        {
            if (!byProduct.TryGetValue(line.Product, out var stock))
            {
                stock = new Stock(line.Product, Warehouse);
                created.Add(stock);
            }
            movements.Add(stock.Move(line.CountedQuantity!.Value - line.BookQuantity, StockMovementReason.StocktakeAdjustment, CountedOn, line));
        }
        Status = StocktakeStatus.Confirmed;
        return new StocktakeConfirmation(created, movements);
    }

    /// <summary>中止する(消さず状態で表す)。調整の入出庫は作らない。</summary>
    public void Cancel()
    {
        EnsureInProgress();
        Status = StocktakeStatus.Cancelled;
    }

    /// <summary>
    /// 出荷の確定(と Day70 の入荷)の前に呼ぶ。実施中の棚卸がある倉庫では止める(2026-12-08 本人の決定)。
    /// 最後に確定した棚卸の棚卸日以前の日付も止める(2026-12-09 本人の決定。棚卸の前に出た物が、調整と出庫で2回減らないように)。
    /// </summary>
    /// <param name="stocktakes">棚卸(ほかの倉庫・中止した分があってもよい)。</param>
    public static void EnsureCanMove(Warehouse warehouse, IEnumerable<Stocktake> stocktakes, DateOnly movedOn, string dateName)
    {
        var own = stocktakes.Where(s => s.Warehouse == warehouse).ToList();
        if (own.Any(s => s.Status == StocktakeStatus.InProgress))
        {
            throw new BusinessRuleException($"倉庫 {warehouse.Code} は棚卸の実施中。棚卸を確定か中止してから。");
        }
        var last = own.Where(s => s.Status == StocktakeStatus.Confirmed).Select(s => (DateOnly?)s.CountedOn).Max();
        if (movedOn <= last)
        {
            throw new BusinessRuleException(
                $"{dateName} {movedOn:yyyy-MM-dd} は、倉庫 {warehouse.Code} の最後の棚卸日({last:yyyy-MM-dd})より後にする(棚卸で数えた後の物だけを出庫にする)。");
        }
    }

    private void EnsureInProgress()
    {
        if (Status != StocktakeStatus.InProgress)
        {
            throw new BusinessRuleException($"数える・確定・中止ができるのは実施中の棚卸だけ(今は{StatusText(Status)})。");
        }
    }

    public static string StatusText(StocktakeStatus status) => status switch
    {
        StocktakeStatus.InProgress => "実施中",
        StocktakeStatus.Confirmed => "確定",
        StocktakeStatus.Cancelled => "中止",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "棚卸の状態の表記が無い。状態を足したら、ここにも足す。"),
    };
}

/// <summary>棚卸の明細(商品ごとの帳簿の数と数えた数)。</summary>
public sealed class StocktakeLine
{
    private StocktakeLine()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    internal StocktakeLine(Product product, decimal bookQuantity)
    {
        Product = product;
        BookQuantity = bookQuantity;
    }

    public long Id { get; private set; }

    public Product Product { get; private set; } = null!;

    /// <summary>開始の時の実在庫(帳簿に無かった商品は0)。</summary>
    public decimal BookQuantity { get; private set; }

    /// <summary>数えた数(まだ数えていなければ null)。</summary>
    public decimal? CountedQuantity { get; internal set; }
}
