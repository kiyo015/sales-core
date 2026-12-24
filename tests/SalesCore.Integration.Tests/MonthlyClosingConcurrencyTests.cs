using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using SalesCore.Application;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 月次締めと、締めの間に書けない表に書く操作を、別々の接続で本当に重ねる(Day77)。
/// ほかの結合テストは1つの接続とトランザクションを分け合うので、待ち合い・デッドロック・締めが確定した後のトリガーは起こせない。
/// ここではデータを確定する。共有の表に残さないように、使い捨てのスキーマ(<see cref="ConcurrencySchema"/>)を使う。
/// 月次締めがロックする順は、書く側が表に書く順に合わせてある(2026-12-23 本人の決定)。書く順は EF が決めるので、
/// 操作を足したり書く表を変えたりした時に逆順になれば、ここで落ちる(操作の一覧は <see cref="ClosingWriters"/>。足し忘れると、その操作のほかの結合テストが落ちる)。
/// 今日は日本時間の 2030-07-01 0:30。6月を締める。
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class MonthlyClosingConcurrencyTests(ConcurrencySchema schema) : IClassFixture<ConcurrencySchema>, IAsyncLifetime
{
    private const string Closer = "monthly-closing";
    private const string Writer = "writer";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private static readonly DateOnly June30 = new(2030, 6, 30);
    private readonly FixedClock _clock = new(new DateTimeOffset(2030, 7, 1, 0, 30, 0, TimeSpan.FromHours(9)));
    private readonly TestUser _admin = TestUser.With(Roles.Admin);

    /// <summary>月次締めがロックする表に書く操作のうち、デッドロックにならないもの(照合し直しのほか全部)。</summary>
    public static TheoryData<string> Writers => new(ClosingWriters.Operations.Keys.Where(o => o != ClosingWriters.Rematch));

    // 一覧に無い操作が月次締めのロックする表に書けば、名前と表を出して落ちる(足し忘れの見つけ方が壊れていないこと)
    [Fact]
    public async Task 一覧に無い操作が月次締めのロックする表に書くと_テストが落ちる()
    {
        await using (var db = Context("seed")) await new TestScenario(db).SeedMastersAsync();
        var unlisted = Receipts(new TestSessions(() => Context(Writer), listed: []));

        await unlisted.RegisterAsync(new RegisterReceipt("C001", June30, 100m));

        var error = Assert.ThrowsAny<Xunit.Sdk.XunitException>(ClosingWriters.EnsureNoneUnlisted);
        Assert.Contains("ReceiptUseCases.RegisterAsync は、月次締めがロックする表(receipts)に書く", error.Message);
    }

    // 書く側が先に始めて、最初の表に書いたところで月次締めが始まる。月次締めは待ち、書く側は最後まで通る(どちらもデッドロックで止まらない)
    [Theory]
    [MemberData(nameof(Writers))]
    public async Task 書いている途中で月次締めが始まっても_書く側は通り_月次締めは待つ(string operation)
    {
        var write = await PrepareAsync(operation);
        Task<Exception?>? closing = null;
        var waited = false;
        var interrupted = new AfterFirstWrite(async () =>
        {
            closing = Record.ExceptionAsync(() => CloseAsync());
            waited = await WaitForLockAsync(Closer, closing);
        });

        var error = await Record.ExceptionAsync(() => write(Sessions(Writer, interrupted)));
        var closingError = await closing!.WaitAsync(Limit);

        Assert.Null(error);
        Assert.True(waited, "月次締めが、書く側の終わりを待たなかった");
        // 書いた結果で月次締めの条件を満たさなくなった時(未請求の売上など)は、業務の理由で止まる。それ以外では止まらない
        Assert.True(closingError is null or BusinessRuleException, closingError?.ToString());
    }

    // 月次締めが読み終えて保存する直前に、別の人が6月の日付で書く。書く側は月次締めの終わりを待ち、締めた月の日付になったので 409 で止まる。
    // 締めの前に確かめた時は開いていた月なので、止めるのは DB のトリガー(請求の締めと、仕入先の請求書の登録・取消は、残っていると6月を締められないので、この場面が無い)
    [Theory]
    [InlineData("入金の登録")]
    [InlineData("検収")]
    [InlineData("支払の登録")]
    public async Task 月次締めの間に締める月の日付で書くと_終わるのを待ってから409になる(string operation)
    {
        var write = await PrepareAsync(operation);
        Task<Exception?>? writing = null;
        var waited = false;

        await CloseAsync(new BeforeSave(async () =>
        {
            writing = Record.ExceptionAsync(() => write(Sessions(Writer)));
            waited = await WaitForLockAsync(Writer, writing);
        }));
        var error = await writing!.WaitAsync(Limit);

        Assert.True(waited, "書く側が、月次締めの終わりを待たなかった");
        Assert.Equal(new OperationError(409, "月次締めした月の日付になった。読み直してからやり直す。"), OperationError.From(error!));
    }

    // 締める月の後の日付なら、待たされるだけで通る(取り消した日＝7/1 の日付になる)
    [Theory]
    [InlineData("入金の取消")]
    [InlineData("仕入の取消")]
    [InlineData("支払の取消")]
    public async Task 月次締めの間に翌月の日付で書くと_終わるのを待ってから通る(string operation)
    {
        var write = await PrepareAsync(operation);
        Task<Exception?>? writing = null;
        var waited = false;

        await CloseAsync(new BeforeSave(async () =>
        {
            writing = Record.ExceptionAsync(() => write(Sessions(Writer)));
            waited = await WaitForLockAsync(Writer, writing);
        }));

        Assert.Null(await writing!.WaitAsync(Limit));
        Assert.True(waited, "書く側が、月次締めの終わりを待たなかった");
    }

    // 照合し直しだけは、仕入 → 仕入先の請求書の順に書く(登録は逆)ので、月次締めのロックの順と逆になる(2026-12-23 本人の決定で受け入れた)。
    // 本当にデッドロックになり、PostgreSQL が片方を止める。止まった方は 409 で「やり直す」と出て、やり直せば通る。
    // 止まるのは、待ち始めて deadlock_timeout(既定は1秒)で調べた時に互いに待っていた方。先に待つ月次締めが普通は止まり、
    // 照合し直しがその時間より後に待ち始めると、照合し直しが止まる。機械が重いと前者が後者になるので、前者はどちらが止まってもよい形で確かめる
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 照合し直しの途中で月次締めが始まるとデッドロックになり_止まった方は409で_やり直せば通る(bool afterDeadlockCheck)
    {
        var write = await PrepareAsync(ClosingWriters.Rematch);
        // 待つ長さは DB の設定から決める(設定が既定の1秒でない DB でも、照合し直しが止まる場面を作る)
        var beforeNextWrite = afterDeadlockCheck ? await DeadlockTimeoutAsync() + TimeSpan.FromSeconds(1) : TimeSpan.Zero;
        Task<Exception?>? closing = null;
        var interrupted = new AfterFirstWrite(async () =>
        {
            closing = Record.ExceptionAsync(() => CloseAsync());
            await WaitForLockAsync(Closer, closing);
            await Task.Delay(beforeNextWrite);
        });

        var writeError = await Record.ExceptionAsync(() => write(Sessions(Writer, interrupted)));
        var closingError = await closing!.WaitAsync(Limit);

        var rematchStopped = writeError is not null;
        if (afterDeadlockCheck) Assert.True(rematchStopped, "照合し直しが止まる場面を作れていない");
        var stopped = rematchStopped ? writeError : closingError;
        Assert.Equal(PostgresErrorCodes.DeadlockDetected, (stopped?.GetBaseException() as PostgresException)?.SqlState);
        Assert.Equal(new OperationError(409, "ほかの操作と重なった。やり直す。"), OperationError.From(stopped!));
        if (rematchStopped)
        {
            Assert.IsAssignableFrom<BusinessRuleException>(closingError); // 照合し直しが取り消されたので、月次締めは照合待ちの仕入で止まる
            await write(Sessions(Writer));
        }
        await CloseAsync();
    }

    // 一覧はロックを取らずに読む。月と残高を別の SQL で読むと、間に新しい月が締められた時、締めてある月の残高まで全部 0円になった(PR #51 の AIレビューの Minor 2)
    [Fact]
    public async Task 一覧を読んでいる間に次の月が締められても_締めてある月の残高は変わらない()
    {
        await using (var db = Context("seed")) await new TestScenario(db).SeedMastersAsync();
        await Receipts(Sessions("seed")).RegisterAsync(new RegisterReceipt("C003", new DateOnly(2030, 5, 1), 100m)); // 前受なので残高は −100円
        await new MonthlyClosingUseCases(Sessions("seed"), _clock, _admin).CloseAsync(2030, 5);

        var list = await new MonthlyClosingUseCases(Sessions("reader", new AfterFirstRead(() => CloseAsync())), _clock, _admin).ListAsync();

        Assert.Equal([new MonthlyClosingSummary(2030, 5, -100m, 0m)], list);
        Assert.Equal(2, (await new MonthlyClosingUseCases(Sessions("reader"), _clock, _admin).ListAsync()).Count); // 間に6月が締まっている
    }

    /// <summary>操作の前のデータを確定して、操作を返す。操作は渡したセッションで1回だけ行う。</summary>
    private async Task<Func<IDbContextFactory<SalesCoreDbContext>, Task>> PrepareAsync(string operation)
    {
        await using var db = Context("seed");
        var scenario = new TestScenario(db);
        var m = await scenario.SeedMastersAsync();
        var supplier = new Supplier("S001", "部品メーカー", 31);
        db.Add(supplier);
        await db.SaveChangesAsync();
        // 6月に取引が無いと締められないので、どの操作でも入金を1件入れておく(請求書の無い請求先なので、前受になる)
        await Receipts(Sessions("seed")).RegisterAsync(new RegisterReceipt("C003", new DateOnly(2030, 6, 1), 1m));
        switch (operation)
        {
            case "入金の登録":
                await scenario.AddInvoiceAsync(m, June30, 10m);
                return s => Receipts(s).RegisterAsync(new RegisterReceipt("C001", June30, 100m));
            case "入金の取消":
                await scenario.AddInvoiceAsync(m, June30, 10m);
                var receipt = await Receipts(Sessions("seed")).RegisterAsync(new RegisterReceipt("C001", June30, 100m));
                return s => Receipts(s).CancelAsync(receipt.Id);
            case "請求の締め":
                await ShipAsync(confirm: true);
                await Receipts(Sessions("seed")).RegisterAsync(new RegisterReceipt("C001", June30, 100m)); // 前受。締めた時に充たるので、入金にも書く
                return s => new InvoiceUseCases(s, _clock, _admin).CloseAsync(new CloseInvoice("C001", June30));
            case "出荷の確定":
                var shipmentId = await ShipAsync(confirm: false);
                return s => Orders(s).ConfirmShipmentAsync(shipmentId, new ConfirmShipment(June30));
            case "検収":
                var order = new PurchaseOrder(supplier, m.Warehouse, new DateOnly(2030, 6, 10), [new PurchaseOrderLine(m.StandardProduct, 10m, 80m)], June30);
                var goods = order.Receive(June30, [new PurchaseLineQuantity(order.Lines[0], 10m)], June30);
                db.AddRange(order, goods);
                await db.SaveChangesAsync();
                return s => Purchasing(s).InspectAsync(goods.Id, new InspectGoods(June30, goods.Lines.Select(l => new InspectGoodsLine(l.Id, l.Quantity)).ToList()));
            case "仕入の取消":
                await scenario.AddSupplierInvoiceAsync(supplier, m.Warehouse, m.StandardProduct, June30, 10m);
                var purchase = await db.PurchaseRecords.SingleAsync();
                return s => Purchasing(s).CancelPurchaseRecordAsync(purchase.Id);
            case "仕入先の請求書の登録":
                await scenario.AddPurchaseAsync(supplier, m.Warehouse, m.StandardProduct, new DateOnly(2030, 6, 20), 10m);
                return s => SupplierInvoices(s).RegisterAsync(JuneInvoice);
            case "仕入先の請求書の取消":
                var mistaken = await SupplierInvoices(Sessions("seed")).RegisterAsync(JuneInvoice); // 仕入が無いので不一致。取り消せるのは不一致だけ
                return s => SupplierInvoices(s).CancelAsync(mistaken.Id);
            case ClosingWriters.Rematch:
                var unmatched = await SupplierInvoices(Sessions("seed")).RegisterAsync(JuneInvoice); // 仕入がまだ無いので不一致
                await scenario.AddPurchaseAsync(supplier, m.Warehouse, m.StandardProduct, new DateOnly(2030, 6, 20), 10m);
                return s => SupplierInvoices(s).RematchAsync(unmatched.Id);
            case "支払の登録":
                await scenario.AddSupplierInvoiceAsync(supplier, m.Warehouse, m.StandardProduct, June30, 10m);
                return s => Payments(s).RegisterAsync(new RegisterPayment("S001", June30, 100m));
            case "支払の取消":
                await scenario.AddSupplierInvoiceAsync(supplier, m.Warehouse, m.StandardProduct, June30, 10m);
                var payment = await Payments(Sessions("seed")).RegisterAsync(new RegisterPayment("S001", June30, 100m));
                return s => Payments(s).CancelAsync(payment.Id);
            default:
                throw new ArgumentException(operation);
        }

        async Task<long> ShipAsync(bool confirm)
        {
            var orders = Orders(Sessions("seed"));
            var created = await orders.CreateAsync(new CreateSalesOrder("C001", new DateOnly(2030, 6, 10), [new CreateSalesOrderLine("P001", 10m)]));
            var approved = await orders.ApproveAsync(created.Id);
            var shipment = await orders.InstructShipmentAsync(approved.Id, new InstructShipment("W01", [new ShipmentLineRequest(approved.Lines[0].Id, 10m)]));
            if (confirm) await orders.ConfirmShipmentAsync(shipment.Id, new ConfirmShipment(new DateOnly(2030, 6, 20)));
            return shipment.Id;
        }
    }

    private static RegisterSupplierInvoice JuneInvoice => new("S001", "INV-0630", June30, [new SupplierInvoiceTaxLineInput(10m, 800m, 80m)]);

    private Task CloseAsync(params IInterceptor[] interceptors) => new MonthlyClosingUseCases(Sessions(Closer, interceptors), _clock, _admin).CloseAsync(2030, 6);

    private ReceiptUseCases Receipts(IDbContextFactory<SalesCoreDbContext> sessions) => new(sessions, _admin, _clock);

    private PaymentUseCases Payments(IDbContextFactory<SalesCoreDbContext> sessions) => new(sessions, _admin, _clock);

    private SupplierInvoiceUseCases SupplierInvoices(IDbContextFactory<SalesCoreDbContext> sessions) => new(sessions, _admin, _clock);

    private PurchaseOrderUseCases Purchasing(IDbContextFactory<SalesCoreDbContext> sessions) => new(sessions, _admin, _clock);

    private SalesOrderUseCases Orders(IDbContextFactory<SalesCoreDbContext> sessions) => new(sessions, _admin, _clock, ApprovalThreshold.Default);

    // 1文ずつ送る(MaxBatchSize)。まとめて送ると、1つ目の表に書いた所で止められない
    private SalesCoreDbContext Context(string name, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<SalesCoreDbContext>()
            .UseNpgsql(schema.ConnectionString(name), npgsql => npgsql.MaxBatchSize(1)).AddInterceptors(interceptors).Options, _admin);

    private TestSessions Sessions(string name, params IInterceptor[] interceptors) => new(() => Context(name, interceptors));

    private async Task<TimeSpan> DeadlockTimeoutAsync()
    {
        await using var connection = new NpgsqlConnection(schema.ConnectionString("watcher"));
        await connection.OpenAsync();
        await using var setting = new NpgsqlCommand("SELECT setting::int FROM pg_settings WHERE name = 'deadlock_timeout'", connection); // ミリ秒
        return TimeSpan.FromMilliseconds((int)(await setting.ExecuteScalarAsync())!);
    }

    /// <summary>その名前の接続がロックを待つまで待つ。待たずに終わったら false。</summary>
    private async Task<bool> WaitForLockAsync(string name, Task task)
    {
        await using var connection = new NpgsqlConnection(schema.ConnectionString("watcher"));
        await connection.OpenAsync();
        await using var waiting = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE application_name = @name AND wait_event_type = 'Lock')", connection);
        waiting.Parameters.AddWithValue("name", name);
        for (var until = DateTime.UtcNow + Limit; DateTime.UtcNow < until; await Task.Delay(20))
        {
            if (await waiting.ExecuteScalarAsync() is true) return true;
            if (task.IsCompleted) return false;
        }
        throw new TimeoutException($"{name} がロックを待たず、終わりもしない");
    }

    public Task InitializeAsync() => schema.ClearAsync();

    public Task DisposeAsync()
    {
        ClosingWriters.EnsureNoneUnlisted();
        return Task.CompletedTask;
    }

    /// <summary>最初の問い合わせを DB が返し始めた直後に、1回だけ割り込む。</summary>
    private sealed class AfterFirstRead(Func<Task> action) : DbCommandInterceptor
    {
        private bool _done;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await action();
            }
            return result;
        }
    }

    /// <summary>月次締めがロックする表のどれかに最初に書いた直後(トランザクションの途中)に、1回だけ割り込む。</summary>
    private sealed class AfterFirstWrite(Func<Task> action) : DbCommandInterceptor
    {
        private static readonly Regex Write = new($@"(INSERT INTO|UPDATE) ({string.Join('|', ClosingWriters.Tables)})\b");
        private bool _done;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!_done && Write.IsMatch(command.CommandText))
            {
                _done = true;
                await action();
            }
            return result;
        }
    }
}
