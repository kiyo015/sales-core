using Microsoft.EntityFrameworkCore;
using Npgsql;
using SalesCore.Application;
using SalesCore.Domain;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 仕入先と仕入単価の登録・無効化(業務ルール集「5. 購買」2026-12-07 本人の決定: 締め日と支払条件は得意先と同じ形、期間は得意先別単価と同じ)。
/// 支払条件と期間の重なりは、Domain と DB(検査制約・排他制約)の両方で止める。日付は 2030 年(書いた日・実行する日と重ならない)。
/// </summary>
public class SupplierTests(DatabaseFixture fixture) : DatabaseTest(fixture)
{
    private static readonly TestUser Admin = TestUser.With(Roles.Admin);

    private static DateOnly D(int month, int day) => new(2030, month, day);

    private MasterUseCases Masters() => new(Sessions(Admin), Admin);

    private async Task SeedAsync()
    {
        await new TestScenario(Db).SeedMastersAsync();
        await Masters().RegisterSupplierAsync(new RegisterSupplier("S001", "部品メーカー", 31));
    }

    // 当月(0)は EF が「値なし」と見なしやすい値。DB の既定値で翌月にならず、送った値で保存されることを確かめる(得意先の 2026-11-25 と同じ)
    [Fact]
    public async Task 仕入先を登録すると_締め日と支払条件が保存され_一覧に出る()
    {
        await Masters().RegisterSupplierAsync(new RegisterSupplier("S002", "資材商社", 20, 0, 25));
        await Masters().RegisterSupplierAsync(new RegisterSupplier("S001", "部品メーカー", 31));

        Assert.Equal(
            [new SupplierView("S001", "部品メーカー", 31, 1, 31, true), new SupplierView("S002", "資材商社", 20, 0, 25, true)],
            await Masters().ListSuppliersAsync());
        var saved = await Db.Suppliers.AsNoTracking().SingleAsync(s => s.Code == "S002");
        Assert.Equal((0, 25), (saved.PaymentMonths, saved.PaymentDay));
    }

    [Fact]
    public async Task 同じコードの仕入先は_409の理由で拒む()
    {
        await SeedAsync();

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Masters().RegisterSupplierAsync(new RegisterSupplier("S001", "別の会社", 31)));

        Assert.Equal(409, OperationError.From(error)!.Status);
        Assert.Contains("仕入先コード S001 は既に登録されている", error.Message);
    }

    [Theory]
    [InlineData(30, 1, 31, "締め日")]
    [InlineData(31, 4, 31, "支払月")]
    [InlineData(31, 1, 30, "支払日")]
    [InlineData(20, 0, 20, "当月の支払日")]
    public async Task 締め日と支払条件の誤りは_400の理由で拒む(int closingDay, int months, int day, string expected)
    {
        var error = await Assert.ThrowsAsync<InvalidInputException>(() => Masters().RegisterSupplierAsync(new RegisterSupplier("S009", "仕入先", closingDay, months, day)));

        Assert.Equal(400, OperationError.From(error)!.Status);
        Assert.Contains(expected, error.Message);
    }

    // Domain を通らずに書いても、DB の検査制約が止める(当月払いで支払日が締め日以前)
    [Theory]
    [InlineData(20, 0, 20)]
    [InlineData(31, 4, 31)]
    [InlineData(30, 1, 31)]
    public async Task 支払条件の誤りは_DBの検査制約でも止まる(int closingDay, int months, int day)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => Db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO suppliers (code, name, closing_day, payment_months, payment_day, is_active, row_version) VALUES ('S009', '仕入先', {closingDay}, {months}, {day}, true, 0)"));

        Assert.Equal(("23514", "ck_suppliers_payment"), (error.SqlState, error.ConstraintName));
    }

    [Fact]
    public async Task 改定すると_前の無期限の単価が前日で閉じて保存され_一覧に両方出る()
    {
        await SeedAsync();
        await Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 70m, D(4, 1), null));

        var result = await Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 65m, D(10, 1), null));

        Assert.Equal((D(4, 1), (DateOnly?)D(9, 30)), (result.Closed!.ValidFrom, result.Closed.ValidTo));
        Assert.Equal(
            [("S001", "P001", 70m, D(4, 1), (DateOnly?)D(9, 30), true), ("S001", "P001", 65m, D(10, 1), null, true)],
            (await Masters().ListSupplierPricesAsync()).Select(p => (p.SupplierCode, p.ProductCode, p.UnitCost, p.ValidFrom, p.ValidTo, p.IsActive)));
    }

    [Fact]
    public async Task 特価を登録すると_前の単価が特価の翌日から続いて保存される()
    {
        await SeedAsync();
        await Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 70m, D(4, 1), null));

        var result = await Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 60m, D(10, 1), D(10, 31)));

        Assert.Equal((70m, D(11, 1), (DateOnly?)null), (result.Continued!.UnitCost, result.Continued.ValidFrom, result.Continued.ValidTo));
        Assert.Equal(
            [(70m, D(4, 1), (DateOnly?)D(9, 30)), (60m, D(10, 1), D(10, 31)), (70m, D(11, 1), null)],
            (await Masters().ListSupplierPricesAsync()).Select(p => (p.UnitCost, p.ValidFrom, p.ValidTo)));
    }

    [Theory]
    [InlineData("NO-SUCH", "P001", "仕入先コード NO-SUCH")]
    [InlineData("S001", "NO-SUCH", "商品コード NO-SUCH")]
    [InlineData("", "P001", "仕入先を選ぶ")]
    [InlineData("S001", "", "商品を選ぶ")]
    public async Task 仕入単価の入力の誤りは_400の理由で拒む(string supplierCode, string productCode, string expected)
    {
        await SeedAsync();

        var error = await Assert.ThrowsAsync<InvalidInputException>(
            () => Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice(supplierCode, productCode, 70m, D(4, 1), null)));

        Assert.Equal(400, OperationError.From(error)!.Status);
        Assert.Contains(expected, error.Message);
    }

    // 無効化の操作はまだ無い(ほかのマスタと同じ)ので、DB で無効にする。作った日に、ここで拒むことが効いている(PR #38 の AIレビュー)
    [Theory]
    [InlineData("UPDATE suppliers SET is_active = false WHERE code = 'S001'", "仕入先コード S001")]
    [InlineData("UPDATE products SET is_active = false WHERE code = 'P001'", "商品コード P001")]
    public async Task 無効な仕入先と商品には_仕入単価を登録できない(string invalidate, string expected)
    {
        await SeedAsync();
        await Db.Database.ExecuteSqlRawAsync(invalidate);

        var error = await Assert.ThrowsAsync<InvalidInputException>(
            () => Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 70m, D(4, 1), null)));

        Assert.Equal(400, OperationError.From(error)!.Status);
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task 期間を決めた単価と重なる登録は_409の理由で拒む()
    {
        await SeedAsync();
        await Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 70m, D(4, 1), D(9, 30)));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 65m, D(9, 30), null)));

        Assert.Equal(409, OperationError.From(error)!.Status);
        Assert.Contains("2030-04-01〜2030-09-30", error.Message);
    }

    // Domain の確かめは、読んだ時点の単価しか見ない。2人が同時に登録した場面を、確かめを通った2つの単価を一度に保存して再現する
    [Fact]
    public async Task 同時に登録して期間が重なっても_DBの排他制約が止めて409にする()
    {
        var masters = await new TestScenario(Db).SeedMastersAsync();
        var supplier = new Supplier("S001", "部品メーカー", 31);
        Db.AddRange(
            SupplierPrice.Register(supplier, masters.StandardProduct, 70m, D(4, 1), null, []).Registered,
            SupplierPrice.Register(supplier, masters.StandardProduct, 65m, D(10, 1), null, []).Registered);

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => Db.SaveChangesAsync());

        Assert.Equal((409, true), (OperationError.From(error)!.Status, OperationError.From(error)!.Message.Contains("仕入単価と期間が重なる")));
    }

    [Fact]
    public async Task 無効の行はDBの排他制約でも重なりに数えない()
    {
        var masters = await new TestScenario(Db).SeedMastersAsync();
        var supplier = new Supplier("S001", "部品メーカー", 31);
        var invalid = SupplierPrice.Register(supplier, masters.StandardProduct, 700m, D(4, 1), null, []).Registered;
        invalid.Invalidate();
        Db.AddRange(invalid, SupplierPrice.Register(supplier, masters.StandardProduct, 70m, D(4, 1), null, []).Registered);

        await Db.SaveChangesAsync();

        Assert.Equal(2, await Db.SupplierPrices.CountAsync());
    }

    // 同じ無期限の単価を、2人が同じ版を読んで改定した。先の方が前の単価を閉じたので、後の方は止まって 409 になる
    [Fact]
    public async Task 同じ無期限の単価を2人が同時に改定すると_後の方は止まる()
    {
        await SeedAsync();
        await Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 70m, D(4, 1), null));
        await using var other = CreateAnotherSession();
        var mine = await Db.SupplierPrices.Include(p => p.Supplier).Include(p => p.Product).ToListAsync();
        var theirs = await other.SupplierPrices.Include(p => p.Supplier).Include(p => p.Product).ToListAsync();

        other.Add(SupplierPrice.Register(theirs[0].Supplier, theirs[0].Product, 65m, D(10, 1), null, theirs).Registered);
        await other.SaveChangesAsync();
        Db.Add(SupplierPrice.Register(mine[0].Supplier, mine[0].Product, 60m, D(11, 1), null, mine).Registered);

        var error = await Assert.ThrowsAnyAsync<DbUpdateException>(() => Db.SaveChangesAsync());
        Assert.Equal(409, OperationError.From(error)!.Status);
        Assert.Equal(
            [(70m, D(4, 1), (DateOnly?)D(9, 30)), (65m, D(10, 1), null)],
            (await Masters().ListSupplierPricesAsync()).Select(p => (p.UnitCost, p.ValidFrom, p.ValidTo)));
    }

    [Fact]
    public async Task 無効にした単価は一覧で無効になり_同じ期間で登録し直せる()
    {
        await SeedAsync();
        var wrong = (await Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 700m, D(4, 1), null))).Registered;

        await Masters().InvalidateSupplierPriceAsync(wrong.Id);
        await Masters().RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 70m, D(4, 1), null));

        Assert.Equal([(700m, false), (70m, true)], (await Masters().ListSupplierPricesAsync()).Select(p => (p.UnitCost, p.IsActive)));
        Assert.Equal(404, OperationError.From(await Assert.ThrowsAsync<NotFoundException>(() => Masters().InvalidateSupplierPriceAsync(999_999_999)))!.Status);
    }
}
