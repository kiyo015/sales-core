using Microsoft.AspNetCore.Diagnostics;
using SalesCore.Application;

var builder = WebApplication.CreateBuilder(args);

// 接続文字列は user-secrets に置く(リポジトリに書かない)。無ければ、何をすればよいかを示して止める
var connectionString = builder.Configuration.GetConnectionString("SalesCore")
    ?? throw new InvalidOperationException(
        "接続文字列 ConnectionStrings:SalesCore が設定されていない。CLAUDE.md の「DBの準備」に従って user-secrets に設定すること。");
builder.Services.AddSalesCore(connectionString);
builder.Services.AddSalesCoreApiIdentity(); // ログインしてトークンを受け取り、以降の要求に付ける
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();
// 承認の基準額の設定(SalesCore:ApprovalThreshold)の誤りを、最初の受注の登録でなく起動の時に止める
_ = app.Services.GetRequiredService<ApprovalThreshold>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// 例外を HTTP の状態コードにする(業務の判断はしない)。扱いは画面と同じ OperationError で決め、業務の誤りだけ理由を返す。
// 標準の ArgumentException・InvalidOperationException は EF Core や LINQ も投げ、内部のメッセージが見えるので 500 にする
app.UseExceptionHandler(handler => handler.Run(async context =>
{
    var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var (status, detail) = error switch
    {
        BadHttpRequestException e => (e.StatusCode, e.Message), // JSON の形の誤りなど(API だけ)
        not null when OperationError.From(error) is { } known => (known.Status, known.Message),
        _ => (StatusCodes.Status500InternalServerError, "サーバーで問題が起きた。"),
    };
    await Problem(context, status, detail).ExecuteAsync(context);
}));

app.UseHttpsRedirection();
// トークンから利用者を読むだけ。拒むかどうかは、ユースケースの入口(Permissions.Require)の1か所で決める。
// 書かなくても WebApplication が先頭に差し込む(2026-10-28 の対照実験で、外してもテストが通った)。どこで読むかを見えるように書く
app.UseAuthentication();

var account = app.MapGroup("/account").WithTags("ログイン");
// 規則は画面と同じ(AccountUseCases)。成功したら、トークンは Identity が応答に書く
account.MapPost("/login", async (LoginRequest request, AccountUseCases useCases, HttpContext context) =>
    await useCases.SignInAsync(request.UserName, request.Password) switch
    {
        SignInOutcome.Succeeded => Results.Empty,
        SignInOutcome.LockedOut => Problem(context, StatusCodes.Status401Unauthorized, $"続けて間違えたため、ロックしている。{AccountUseCases.LockoutDuration.TotalMinutes}分たってからやり直す。"),
        // 利用者名が無いのか、パスワードが違うのか、無効なのかは区別しない(業務ルール集「8. 利用者とログイン」)
        _ => Problem(context, StatusCodes.Status401Unauthorized, "利用者名かパスワードが違う。"),
    });

var orders = app.MapGroup("/sales-orders").WithTags("受注");
orders.MapPost("/", async (CreateSalesOrder request, SalesOrderUseCases useCases) =>
{
    var order = await useCases.CreateAsync(request);
    return Results.Created($"/sales-orders/{order.Id}", order);
});
orders.MapGet("/{id:long}", (long id, SalesOrderUseCases useCases) => useCases.GetAsync(id));
orders.MapPost("/{id:long}/approve", (long id, SalesOrderUseCases useCases) => useCases.ApproveAsync(id));
orders.MapPost("/{id:long}/cancel", (long id, SalesOrderUseCases useCases) => useCases.CancelAsync(id));
orders.MapPost("/{id:long}/shipments", async (long id, InstructShipment request, SalesOrderUseCases useCases) =>
{
    var shipment = await useCases.InstructShipmentAsync(id, request);
    return Results.Created($"/shipments/{shipment.Id}", shipment);
});

var shipments = app.MapGroup("/shipments").WithTags("出荷");
shipments.MapGet("/{id:long}", (long id, SalesOrderUseCases useCases) => useCases.GetShipmentAsync(id));
shipments.MapPost("/{id:long}/confirm", (long id, ConfirmShipment request, SalesOrderUseCases useCases) => useCases.ConfirmShipmentAsync(id, request));
shipments.MapPost("/{id:long}/cancel", (long id, SalesOrderUseCases useCases) => useCases.CancelShipmentAsync(id));

// 見積(2026-11-18・Day53)。受注にすると、作った受注を返す
var quotations = app.MapGroup("/quotations").WithTags("見積");
quotations.MapPost("/", async (CreateQuotation request, QuotationUseCases useCases) =>
{
    var quotation = await useCases.CreateAsync(request);
    return Results.Created($"/quotations/{quotation.Id}", quotation);
});
quotations.MapGet("/", (QuotationUseCases useCases) => useCases.ListAsync());
quotations.MapGet("/{id:long}", (long id, QuotationUseCases useCases) => useCases.GetAsync(id));
quotations.MapPost("/{id:long}/lines/{lineId:long}", (long id, long lineId, ChangeQuotationLine request, QuotationUseCases useCases) =>
    useCases.ChangeLineAsync(id, lineId, request));
quotations.MapPost("/{id:long}/submit", (long id, QuotationUseCases useCases) => useCases.SubmitAsync(id));
quotations.MapPost("/{id:long}/lost", (long id, QuotationUseCases useCases) => useCases.MarkLostAsync(id));
quotations.MapPost("/{id:long}/order", async (long id, QuotationUseCases useCases) =>
{
    var order = await useCases.OrderAsync(id);
    return Results.Created($"/sales-orders/{order.Id}", order);
});

var invoices = app.MapGroup("/invoices").WithTags("請求");
invoices.MapPost("/", async (CloseInvoice request, InvoiceUseCases useCases) =>
{
    var invoice = await useCases.CloseAsync(request);
    return Results.Created($"/invoices/{invoice.Id}", invoice);
});
invoices.MapGet("/{id:long}", (long id, InvoiceUseCases useCases) => useCases.GetAsync(id));

var receipts = app.MapGroup("/receipts").WithTags("入金");
receipts.MapPost("/", async (RegisterReceipt request, ReceiptUseCases useCases) =>
{
    var receipt = await useCases.RegisterAsync(request);
    return Results.Created($"/receipts/{receipt.Id}", receipt);
});
receipts.MapGet("/", (ReceiptUseCases useCases) => useCases.ListAsync());
receipts.MapGet("/{id:long}", (long id, ReceiptUseCases useCases) => useCases.GetAsync(id));
// 取消は打ち消しの入金を新しく立てるので、それを 201 で返す
receipts.MapPost("/{id:long}/cancel", async (long id, ReceiptUseCases useCases) =>
{
    var reversal = await useCases.CancelAsync(id);
    return Results.Created($"/receipts/{reversal.Id}", reversal);
});

var monthlyClosings = app.MapGroup("/monthly-closings").WithTags("月次締め");
monthlyClosings.MapPost("/", async (CloseMonth request, MonthlyClosingUseCases useCases) =>
{
    var closing = await useCases.CloseAsync(request.Year, request.Month);
    return Results.Created($"/monthly-closings/{closing.Year}/{closing.Month}", closing);
});
monthlyClosings.MapGet("/", (MonthlyClosingUseCases useCases) => useCases.ListAsync());
// 取引がまだ無ければ、次に締める月は無い(204)
monthlyClosings.MapGet("/next", async (MonthlyClosingUseCases useCases) =>
    await useCases.NextAsync() is { } next ? Results.Ok(next) : Results.NoContent());
monthlyClosings.MapGet("/{year:int}/{month:int}", (int year, int month, MonthlyClosingUseCases useCases) => useCases.GetAsync(year, month));
// 発注(2026-12-11)。承認は無く、取消は入荷が1件も無い時だけ
var purchaseOrders = app.MapGroup("/purchase-orders").WithTags("発注");
purchaseOrders.MapPost("/", async (CreatePurchaseOrder request, PurchaseOrderUseCases useCases) =>
{
    var order = await useCases.CreateAsync(request);
    return Results.Created($"/purchase-orders/{order.Id}", order);
});
purchaseOrders.MapGet("/", (PurchaseOrderUseCases useCases) => useCases.ListAsync());
purchaseOrders.MapGet("/{id:long}", (long id, PurchaseOrderUseCases useCases) => useCases.GetAsync(id));
purchaseOrders.MapPost("/{id:long}/cancel", (long id, PurchaseOrderUseCases useCases) => useCases.CancelAsync(id));
purchaseOrders.MapPost("/{id:long}/receipts", async (long id, ReceiveGoods request, PurchaseOrderUseCases useCases) =>
{
    var receipt = await useCases.ReceiveAsync(id, request);
    return Results.Created($"/goods-receipts/{receipt.Id}", receipt);
});
purchaseOrders.MapGet("/{id:long}/receipts", (long id, PurchaseOrderUseCases useCases) => useCases.ListReceiptsAsync(id));

var goodsReceipts = app.MapGroup("/goods-receipts").WithTags("入荷・検収");
goodsReceipts.MapGet("/{id:long}", (long id, PurchaseOrderUseCases useCases) => useCases.GetReceiptAsync(id));
goodsReceipts.MapPost("/{id:long}/inspect", (long id, InspectGoods request, PurchaseOrderUseCases useCases) => useCases.InspectAsync(id, request));

var purchaseRecords = app.MapGroup("/purchase-records").WithTags("仕入");
purchaseRecords.MapGet("/{id:long}", (long id, PurchaseOrderUseCases useCases) => useCases.GetPurchaseRecordAsync(id));
purchaseRecords.MapPost("/{id:long}/cancel", async (long id, PurchaseOrderUseCases useCases) =>
{
    var reversal = await useCases.CancelPurchaseRecordAsync(id);
    return Results.Created($"/purchase-records/{reversal.Id}", reversal);
});

// 仕入先の請求書(2026-12-16)。登録すると照合し、一致しなければ不一致で残して差額を理由に出す
var supplierInvoices = app.MapGroup("/supplier-invoices").WithTags("仕入先の請求書");
supplierInvoices.MapPost("/", async (RegisterSupplierInvoice request, SupplierInvoiceUseCases useCases) =>
{
    var invoice = await useCases.RegisterAsync(request);
    return Results.Created($"/supplier-invoices/{invoice.Id}", invoice);
});
supplierInvoices.MapGet("/", (SupplierInvoiceUseCases useCases) => useCases.ListAsync());
supplierInvoices.MapGet("/{id:long}", (long id, SupplierInvoiceUseCases useCases) => useCases.GetAsync(id));
supplierInvoices.MapPost("/{id:long}/rematch", (long id, SupplierInvoiceUseCases useCases) => useCases.RematchAsync(id));
supplierInvoices.MapPost("/{id:long}/cancel", (long id, SupplierInvoiceUseCases useCases) => useCases.CancelAsync(id));

// 支払(2026-12-17)。照合済の請求書に、負の請求書を先に、次に締め日の古い順に充てる。取消は打ち消しの支払を 201 で返す
var payments = app.MapGroup("/payments").WithTags("支払");
payments.MapPost("/", async (RegisterPayment request, PaymentUseCases useCases) =>
{
    var payment = await useCases.RegisterAsync(request);
    return Results.Created($"/payments/{payment.Id}", payment);
});
payments.MapGet("/", (PaymentUseCases useCases) => useCases.ListAsync());
payments.MapGet("/{id:long}", (long id, PaymentUseCases useCases) => useCases.GetAsync(id));
payments.MapPost("/{id:long}/cancel", async (long id, PaymentUseCases useCases) =>
{
    var reversal = await useCases.CancelAsync(id);
    return Results.Created($"/payments/{reversal.Id}", reversal);
});

app.MapGet("/receivable-balances/{billingCustomerCode}", (string billingCustomerCode, MonthlyClosingUseCases useCases) =>
    useCases.GetHistoryAsync(CodeInPath(billingCustomerCode))).WithTags("月次締め");
app.MapGet("/payable-balances/{supplierCode}", (string supplierCode, MonthlyClosingUseCases useCases) =>
    useCases.GetPayableHistoryAsync(CodeInPath(supplierCode))).WithTags("月次締め");

app.Run();

// パスに入れたコード。サーバーは「/」(%2F)だけを戻さずに渡すので、画面(Blazor)と同じに戻す。
// 「%2F」の3文字を含むコードとは見分けられず、「A%2F1」を開くと「A/1」を探す(画面と同じ。2026-12-22 本人の決定)
static string CodeInPath(string value) => value.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);

// 401 には、求める認証の方式(Bearer のトークン)を付ける(HTTP の決まり)
static IResult Problem(HttpContext context, int status, string detail)
{
    if (status == StatusCodes.Status401Unauthorized) context.Response.Headers.WWWAuthenticate = "Bearer";
    return Results.Problem(detail: detail, statusCode: status);
}

// 結合テスト(WebApplicationFactory)から参照するため
public partial class Program;

internal sealed record LoginRequest(string? UserName, string? Password);
