using System.Net;
using System.Net.Http.Json;
using SalesCore.Application;

namespace SalesCore.Integration.Tests;

/// <summary>
/// API の権限の実効性(2026-12-01 本人の決定)。API の全経路を、本物のログインのトークン(表の見出しの役割それぞれ・役割の無い利用者)と未ログインで呼び、
/// 業務ルール集の「役割」の表のとおりに 403・401・通る になることを確かめる。期待は表をそのまま読む(<see cref="RoleTable"/>)。
/// 経路はプログラムから列挙するので、経路を足してここに書き忘れると落ちる。
/// <para>
/// 「通る」は 401・403 以外(検査を通り、無い id・入力の誤りで 404・400 になる)。経路が無い・本文が読めない時も 404・400 になるが、
/// 拒むはずの利用者が 403・401 にならないので分かる。
/// </para>
/// </summary>
public sealed class ApiPermissionMatrixTests : ApiTest
{
    private const string Password = "correct horse battery"; // テスト用の値(12文字以上)
    private const long NoSuchId = 999_999_999;
    private static readonly DateOnly Day = new(2026, 10, 27);

    public ApiPermissionMatrixTests(DatabaseFixture fixture) : base(fixture) => User = null;

    // 役割の表の行 → 経路と、呼ぶ本文。経路の {…} には無い id などを入れて呼ぶ(何も変わらない)
    private static readonly Dictionary<string, (string Route, string Path, object? Body)[]> RoutesByRow = new()
    {
        ["受注・出荷・請求書の参照"] =
        [
            ("GET /sales-orders/{id:long}", $"/sales-orders/{NoSuchId}", null),
            ("GET /shipments/{id:long}", $"/shipments/{NoSuchId}", null),
            ("GET /invoices/{id:long}", $"/invoices/{NoSuchId}", null),
        ],
        ["見積・入金・売掛金の残高の参照"] =
        [
            ("GET /quotations/", "/quotations", null),
            ("GET /quotations/{id:long}", $"/quotations/{NoSuchId}", null),
            ("GET /receipts/", "/receipts", null),
            ("GET /receipts/{id:long}", $"/receipts/{NoSuchId}", null),
            ("GET /monthly-closings/", "/monthly-closings", null),
            ("GET /monthly-closings/{year:int}/{month:int}", "/monthly-closings/2026/1", null),
            ("GET /receivable-balances/{billingCustomerCode}", "/receivable-balances/NO-SUCH", null),
            ("GET /payable-balances/{supplierCode}", "/payable-balances/NO-SUCH", null),
        ],
        ["見積の登録・変更・提出・失注・受注化"] =
        [
            ("POST /quotations/", "/quotations", new CreateQuotation("NO-SUCH", Day, Day, [])),
            ("POST /quotations/{id:long}/lines/{lineId:long}", $"/quotations/{NoSuchId}/lines/{NoSuchId}", new ChangeQuotationLine(1m, 1m)),
            ("POST /quotations/{id:long}/submit", $"/quotations/{NoSuchId}/submit", null),
            ("POST /quotations/{id:long}/lost", $"/quotations/{NoSuchId}/lost", null),
            ("POST /quotations/{id:long}/order", $"/quotations/{NoSuchId}/order", null),
        ],
        ["受注の登録・取消"] =
        [
            ("POST /sales-orders/", "/sales-orders", new CreateSalesOrder("NO-SUCH", Day, [])),
            ("POST /sales-orders/{id:long}/cancel", $"/sales-orders/{NoSuchId}/cancel", null),
        ],
        ["受注の承認（税抜合計100万円未満）"] =
        [
            ("POST /sales-orders/{id:long}/approve", $"/sales-orders/{NoSuchId}/approve", null),
        ],
        ["出荷の指示・確定・取消"] =
        [
            ("POST /sales-orders/{id:long}/shipments", $"/sales-orders/{NoSuchId}/shipments", new InstructShipment("NO-SUCH", [])),
            ("POST /shipments/{id:long}/confirm", $"/shipments/{NoSuchId}/confirm", new ConfirmShipment(Day)),
            ("POST /shipments/{id:long}/cancel", $"/shipments/{NoSuchId}/cancel", null),
        ],
        ["締め請求"] =
        [
            ("POST /invoices/", "/invoices", new CloseInvoice("NO-SUCH", Day)),
        ],
        ["入金の登録・取消"] =
        [
            ("POST /receipts/", "/receipts", new RegisterReceipt("NO-SUCH", Day, 1m)),
            ("POST /receipts/{id:long}/cancel", $"/receipts/{NoSuchId}/cancel", null),
        ],
        ["月次締め"] =
        [
            ("POST /monthly-closings/", "/monthly-closings", new CloseMonth(0, 1)),
            ("GET /monthly-closings/next", "/monthly-closings/next", null),
        ],
        // 段階4の API は発注から(2026-12-11。仕入先・在庫・棚卸は画面だけ)
        ["仕入先・仕入単価・在庫・棚卸・発注・入荷・仕入・仕入先の請求書・支払・買掛金の残高の参照"] =
        [
            ("GET /purchase-orders/", "/purchase-orders", null),
            ("GET /purchase-orders/{id:long}", $"/purchase-orders/{NoSuchId}", null),
            ("GET /purchase-orders/{id:long}/receipts", $"/purchase-orders/{NoSuchId}/receipts", null),
            ("GET /goods-receipts/{id:long}", $"/goods-receipts/{NoSuchId}", null),
            ("GET /purchase-records/{id:long}", $"/purchase-records/{NoSuchId}", null),
            ("GET /supplier-invoices/", "/supplier-invoices", null),
            ("GET /supplier-invoices/{id:long}", $"/supplier-invoices/{NoSuchId}", null),
            ("GET /payments/", "/payments", null),
            ("GET /payments/{id:long}", $"/payments/{NoSuchId}", null),
        ],
        ["支払の登録・取消"] =
        [
            ("POST /payments/", "/payments", new RegisterPayment("NO-SUCH", Day, 1m)),
            ("POST /payments/{id:long}/cancel", $"/payments/{NoSuchId}/cancel", null),
        ],
        ["仕入先の請求書の登録・照合"] =
        [
            ("POST /supplier-invoices/", "/supplier-invoices", new RegisterSupplierInvoice("NO-SUCH", "X", Day, [])),
            ("POST /supplier-invoices/{id:long}/rematch", $"/supplier-invoices/{NoSuchId}/rematch", null),
            ("POST /supplier-invoices/{id:long}/cancel", $"/supplier-invoices/{NoSuchId}/cancel", null),
        ],
        ["入荷・検収"] =
        [
            ("POST /purchase-orders/{id:long}/receipts", $"/purchase-orders/{NoSuchId}/receipts", new ReceiveGoods(Day, [])),
            ("POST /goods-receipts/{id:long}/inspect", $"/goods-receipts/{NoSuchId}/inspect", new InspectGoods(Day, [])),
        ],
        ["仕入の取消"] =
        [
            ("POST /purchase-records/{id:long}/cancel", $"/purchase-records/{NoSuchId}/cancel", null),
        ],
        ["発注の登録・取消"] =
        [
            ("POST /purchase-orders/", "/purchase-orders", new CreatePurchaseOrder("NO-SUCH", "NO-SUCH", Day, [])),
            ("POST /purchase-orders/{id:long}/cancel", $"/purchase-orders/{NoSuchId}/cancel", null),
        ],
    };

    // 役割を問わない経路
    private static readonly string[] RoutesWithoutPermission = ["POST /account/login"];

    // 役割は表の見出しから作る(PermissionTests と同じ)。最後は役割の無い利用者
    private static readonly string[][] RolesOfUsers = [.. RoleTable.Roles().Select(role => new[] { role }), []];

    [Fact]
    public async Task 全経路と役割の組み合わせが_業務ルール集の表のとおりに許され_拒まれる()
    {
        var table = RoleTable.Read();
        var api = Api();
        var mismatches = new List<string>();
        var checkedCount = 0;

        foreach (var (roles, index) in RolesOfUsers.Select((roles, index) => (roles, index)))
        {
            var userName = $"user{index}"; // 利用者名は英数字だけ
            await CreateUserAsync(userName, Password, roles);
            Assert.Equal(HttpStatusCode.OK, (await LoginAsync(api, userName, Password)).StatusCode);
            await CheckAllAsync(roles.Length == 0 ? "役割なし" : string.Join("・", roles), row => table[row].Any(roles.Contains) ? null : HttpStatusCode.Forbidden);
        }
        api.DefaultRequestHeaders.Authorization = null;
        await CheckAllAsync("未ログイン", _ => HttpStatusCode.Unauthorized);

        Assert.Empty(mismatches);
        Assert.Equal(RoutesByRow.Values.Sum(v => v.Length) * (RolesOfUsers.Length + 1), checkedCount);

        // 期待が null なら「通る」(401・403 以外)
        async Task CheckAllAsync(string who, Func<string, HttpStatusCode?> expectedOf)
        {
            foreach (var (row, routes) in RoutesByRow)
            {
                Assert.True(table.ContainsKey(row), $"業務ルール集の表に「{row}」の行が無い");
                foreach (var (route, path, body) in routes)
                {
                    var expected = expectedOf(row);
                    var response = route.StartsWith("GET", StringComparison.Ordinal) ? await api.GetAsync(path) : await api.PostAsJsonAsync(path, body);
                    checkedCount++;
                    var matches = expected is { } status
                        ? response.StatusCode == status
                        : response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.InternalServerError);
                    if (!matches) mismatches.Add($"{who} × {route}(「{row}」): 期待 {expected?.ToString() ?? "通る"}、実際 {response.StatusCode}");
                }
            }
        }
    }

    // 承認待ちの受注(税抜100万円以上)の承認は、経路は同じでも表の別の行(管理者だけ)
    [Fact]
    public async Task 承認待ちの受注の承認は_表のとおり管理者のトークンだけが通る()
    {
        await new TestScenario(Db).SeedMastersAsync();
        var api = Api();
        foreach (var role in Roles.All) await CreateUserAsync(NameOf(role), Password, role);
        await LoginAsync(api, NameOf(Roles.Sales), Password);
        var order = await CreateOrder(api, new CreateSalesOrderLine("P001", 1m, 1_000_000m));
        Assert.Equal("PendingApproval", order.Status);
        var allowed = RoleTable.Read()["受注の承認（税抜合計100万円以上）"];

        foreach (var role in Roles.All.OrderBy(allowed.Contains)) // 通る役割を後に(承認すると承認待ちでなくなる)
        {
            await LoginAsync(api, NameOf(role), Password);
            var response = await api.PostAsJsonAsync<object?>($"/sales-orders/{order.Id}/approve", null);
            Assert.Equal(allowed.Contains(role) ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        }
        Assert.Equal([Roles.Admin], allowed);

        static string NameOf(string role) => $"user{Roles.All.ToList().IndexOf(role)}"; // 利用者名は英数字だけ
    }

    // 経路を足したのに、表のどの行に当たるかを決めていない、を止める
    [Fact]
    public void 経路は_すべて表のどれかの行に対応している()
    {
        _ = Api();

        Assert.Equal(Routes().Order(), RoutesByRow.Values.SelectMany(v => v).Select(r => r.Route).Concat(RoutesWithoutPermission).Order());
    }
}
