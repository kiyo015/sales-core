namespace SalesCore.Domain.Tests;

/// <summary>
/// 仕入先(締め日と支払条件)と仕入単価(期間つき)。業務ルール集「5. 購買」(2026-12-07 本人の決定: 得意先と同じ形、得意先別単価と同じ期間)。
/// 期間は初日と末日を含み、末日が空なら無期限。日付は境目(初日の前日・初日・末日・翌日)を必ず入れる。
/// </summary>
public class SupplierTests
{
    private static readonly TaxCategory Standard = new("STD", "標準");
    private static readonly Product Bolt = new("P001", "ボルト", "箱", Standard, 100m);
    private static readonly Product Nut = new("P002", "ナット", "箱", Standard, 50m);
    private static readonly Supplier Maker = new("S001", "部品メーカー", 31);
    private static readonly Supplier Other = new("S002", "別の仕入先", 20);

    private static DateOnly D(int month, int day) => new(2030, month, day);

    private static SupplierPrice Register(decimal cost, DateOnly from, DateOnly? to, params SupplierPrice[] existing) =>
        SupplierPrice.Register(Maker, Bolt, cost, from, to, existing).Registered;

    [Fact]
    public void 支払条件を省くと_月末締め翌月末払い()
    {
        var supplier = new Supplier("S009", "仕入先", 31);

        Assert.Equal((31, 1, 31, true), (supplier.ClosingDay, supplier.PaymentMonths, supplier.PaymentDay, supplier.IsActive));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public void 締め日は_5_10_15_20_25_月末から選ぶ(int closingDay)
    {
        Assert.Throws<InvalidInputException>(() => new Supplier("S009", "仕入先", closingDay));
    }

    [Theory]
    [InlineData(-1, 31)]
    [InlineData(4, 31)] // 3か月後まで
    [InlineData(1, 30)] // 支払日は締め日と同じ選択肢
    [InlineData(0, 31)] // 月末締め当月末払いは、期限が締め日と同じ日になる
    public void 支払条件の誤りは拒む(int months, int day)
    {
        Assert.Throws<InvalidInputException>(() => new Supplier("S009", "仕入先", 31, months, day));
    }

    [Fact]
    public void 当月払いは_支払日が締め日より後なら選べる()
    {
        Assert.Equal(25, new Supplier("S009", "仕入先", 20, 0, 25).PaymentDay);
        Assert.Throws<InvalidInputException>(() => new Supplier("S009", "仕入先", 20, 0, 20));
    }

    [Theory]
    [InlineData("", "仕入先")]
    [InlineData(" S009", "仕入先")] // コードの前後に空白は入れられない
    [InlineData("S009", "")]
    public void コードと名前の誤りは拒む(string code, string name)
    {
        Assert.Throws<InvalidInputException>(() => new Supplier(code, name, 31));
    }

    // 仕入先の請求書の締め日(2026-12-16 本人の決定)と、登録の画面の締め日の初期値(今日以前で最も近い締め日)。
    // 得意先と同じ計算(PR #46 の AIレビューの Minor。2026-12-17 に Domain のテストを足した)
    [Theory]
    [InlineData(31, "2030-06-30", true)]
    [InlineData(31, "2030-06-29", false)]
    [InlineData(31, "2030-02-28", true)] // 月末締めの2月
    [InlineData(20, "2030-06-20", true)]
    [InlineData(20, "2030-06-30", false)] // 20日締めの月末は締め日でない
    public void 締め日に合う日付か(int closingDay, string date, bool expected)
    {
        Assert.Equal(expected, new Supplier("S009", "仕入先", closingDay).IsClosingDate(DateOnly.Parse(date)));
    }

    [Theory]
    [InlineData(31, "2030-07-01", "2030-06-30")]
    [InlineData(31, "2030-06-30", "2030-06-30")] // 締め日の当日
    [InlineData(20, "2030-06-25", "2030-06-20")] // 今月の締め日を過ぎていれば今月
    [InlineData(20, "2030-06-19", "2030-05-20")] // まだなら前の月
    [InlineData(31, "2030-03-15", "2030-02-28")] // 月末締めの2月
    [InlineData(5, "2030-01-04", "2029-12-05")] // 年をまたぐ
    public void 最近の締め日は_今日以前で最も近い締め日(int closingDay, string today, string expected)
    {
        Assert.Equal(DateOnly.Parse(expected), new Supplier("S009", "仕入先", closingDay).LatestClosingDate(DateOnly.Parse(today)));
    }

    // 支払期限 = 締め日の月から支払月だけ後の月の支払日(その月に無い日は末日)。得意先の支払期限と同じ計算
    [Theory]
    [InlineData(31, 1, 31, 1, 31, 2030, 2, 28)] // 月末締め翌月末払い。2月は28日
    [InlineData(20, 1, 10, 1, 20, 2030, 2, 10)] // 20日締め翌月10日払い
    [InlineData(31, 2, 31, 12, 31, 2031, 2, 28)] // 年をまたぐ
    [InlineData(15, 0, 31, 4, 15, 2030, 4, 30)] // 15日締め当月末払い
    public void 支払期限は_締め日の月から支払月だけ後の支払日(int closingDay, int months, int day, int closingMonth, int closingDate, int year, int month, int dueDay)
    {
        var supplier = new Supplier("S009", "仕入先", closingDay, months, day);

        Assert.Equal(new DateOnly(year, month, dueDay), supplier.DueDateFor(new DateOnly(2030, closingMonth, closingDate)));
    }

    [Fact]
    public void 仕入単価を期間つきで登録できる()
    {
        var price = Register(70m, D(4, 1), D(9, 30));

        Assert.Equal((70m, D(4, 1), (DateOnly?)D(9, 30), true), (price.UnitCost, price.ValidFrom, price.ValidTo, price.IsActive));
        Assert.Same(Maker, price.Supplier);
    }

    [Fact]
    public void 末日は初日より前にできず_同じ日ならよい()
    {
        Assert.Throws<InvalidInputException>(() => Register(70m, D(4, 1), D(3, 31)));
        Assert.Equal(D(4, 1), Register(70m, D(4, 1), D(4, 1)).ValidTo);
    }

    [Theory]
    [InlineData("-0.01")]
    [InlineData("70.001")]
    [InlineData("10000000000000")]
    public void 仕入単価は0以上_小数2桁まで_整数部13桁まで(string cost)
    {
        Assert.Throws<InvalidInputException>(() => Register(decimal.Parse(cost), D(4, 1), null));
    }

    [Fact]
    public void 改定すると_無期限の前の単価を新しい初日の前日で閉じる()
    {
        var before = Register(70m, D(4, 1), null);

        var after = Register(65m, D(10, 1), null, before);

        Assert.Equal((D(9, 30), (DateOnly?)null), (before.ValidTo, after.ValidTo));
    }

    [Theory]
    [InlineData(9, 30, 70)] // 閉じた前の単価の末日
    [InlineData(10, 1, 60)] // 特価の初日
    [InlineData(10, 31, 60)] // 特価の末日
    [InlineData(11, 1, 70)] // 特価の翌日から前の単価に戻る
    public void 末日つきで登録すると_前の無期限の単価を翌日から続ける(int month, int day, int expected)
    {
        var before = Register(70m, D(4, 1), null);

        var (special, continued) = SupplierPrice.Register(Maker, Bolt, 60m, D(10, 1), D(10, 31), [before]);

        Assert.Equal((70m, D(11, 1), (DateOnly?)null), (continued!.UnitCost, continued.ValidFrom, continued.ValidTo));
        Assert.Equal(expected, SupplierPrice.UnitCostFor(Maker, Bolt, D(month, day), [before, special, continued]));
    }

    [Theory]
    [InlineData(9, 30, null, null)] // 前の単価の末日から始まる
    [InlineData(3, 1, 4, 1)] // 前の単価の初日に末日が重なる
    public void 期間を決めた単価と重なる登録は_理由を付けて拒む(int month, int day, int? toMonth, int? toDay)
    {
        var before = Register(70m, D(4, 1), D(9, 30));

        var error = Assert.Throws<BusinessRuleException>(
            () => Register(65m, D(month, day), toMonth is null ? null : D(toMonth.Value, toDay!.Value), before));

        Assert.Contains("2030-04-01〜2030-09-30", error.Message);
    }

    [Fact]
    public void 期間を決めた単価の翌日からならよい_別の仕入先と別の商品とは重ならない()
    {
        var before = Register(70m, D(4, 1), D(9, 30));

        Assert.Equal(D(10, 1), Register(65m, D(10, 1), null, before).ValidFrom);
        Assert.Equal(D(4, 1), SupplierPrice.Register(Other, Bolt, 65m, D(4, 1), null, [before]).Registered.ValidFrom);
        Assert.Equal(D(4, 1), SupplierPrice.Register(Maker, Nut, 65m, D(4, 1), null, [before]).Registered.ValidFrom);
    }

    [Fact]
    public void 無効にした単価は重なりから外し_もう一度は無効にできない()
    {
        var wrong = Register(700m, D(4, 1), null);
        wrong.Invalidate();

        var right = Register(70m, D(4, 1), null, wrong);

        Assert.Equal((false, (DateOnly?)null), (wrong.IsActive, wrong.ValidTo));
        Assert.Equal(70m, SupplierPrice.UnitCostFor(Maker, Bolt, D(4, 1), [wrong, right]));
        Assert.Throws<BusinessRuleException>(wrong.Invalidate);
    }

    // 発注の単価は、明細で指定 → 発注日に有効な仕入単価。標準の原価は持たない(段階4では作らない)ので、どちらも無ければ決まらない
    [Theory]
    [InlineData(3, 31, null)] // 初日の前日
    [InlineData(4, 1, 70)] // 初日
    [InlineData(9, 30, 70)] // 末日
    [InlineData(10, 1, null)] // 翌日
    public void 発注の単価は_発注日に有効な仕入単価_無ければ決まらない(int month, int day, int? expected)
    {
        var price = Register(70m, D(4, 1), D(9, 30));

        Assert.Equal(expected, SupplierPrice.UnitCostFor(Maker, Bolt, D(month, day), [price]));
    }

    [Fact]
    public void 明細で指定した単価が先_別の仕入先と別の商品の単価は使わない()
    {
        var price = Register(70m, D(4, 1), null);

        Assert.Equal(55m, SupplierPrice.UnitCostFor(Maker, Bolt, D(4, 1), [price], specified: 55m));
        Assert.Null(SupplierPrice.UnitCostFor(Other, Bolt, D(4, 1), [price]));
        Assert.Null(SupplierPrice.UnitCostFor(Maker, Nut, D(4, 1), [price]));
    }

    [Fact]
    public void 別に読み込んだ同じコードの仕入先と商品でも_単価を見つける()
    {
        var price = Register(70m, D(4, 1), null);

        Assert.Equal(70m, SupplierPrice.UnitCostFor(new Supplier("S001", "部品メーカー", 31), new Product("P001", "ボルト", "箱", Standard, 100m), D(4, 1), [price]));
    }
}
