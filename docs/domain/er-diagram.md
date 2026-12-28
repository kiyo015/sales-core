# ER図（販売・購買・請求の基幹システム）

全段階（1〜5）で使うテーブルの構造。**段階ごとに作るのは、その段階で使う表だけ**（先に全部は作らない）。各表の見出しに、作り始める段階を書いている。

- 図は領域ごとに分けている。領域をまたぐ関係は「0. 全体」で見る
- 属性は主キー（PK）・外部キー（FK）・一意キー（UK）と、業務上の要になる列だけを載せる。全列の定義はマイグレーションが正とする
- 型は仮置き。金額・数量の桁と端数処理は業務ルール集（`docs/domain/business-rules.md`、Day16で作成）で確定させる

## この形にした業務上の決定（2026-09-18）

| 論点 | 決定 | 構造への影響 |
|---|---|---|
| 請求の方式 | **締め請求**。出荷先と**請求先を分ける**（支店に出荷し、本社に請求する） | `customers`が請求先を自己参照する。請求書は請求先・締め日の単位で作る |
| 分納 | **あり**（1件の受注を複数回に分けて出荷する） | 受注明細に出荷済み数量を持ち、出荷明細が受注明細を参照する |
| 倉庫 | **複数** | 在庫を「商品×倉庫」で持つ |
| 販売単価 | **得意先別単価あり**（期間つき） | `customer_prices`。受注時の単価は受注明細に写して残す（後で単価表が変わっても過去の受注は変わらない） |

## 段階1で作った表（2026-10-07・Day25）

最初の業務の表は、マイグレーション `AddStageOneTables` で作った。SQL は `docs/migrations/2026-10-07-AddStageOneTables.sql`。

| 作った表 | 後で作るもの |
|---|---|
| customers・products・tax_categories・tax_rates・warehouses・sales_orders・sales_order_lines・shipments・shipment_lines・sales_records・sales_record_lines・audit_logs、**invoices・invoice_tax_summaries と sales_records.invoice_id（2026-10-16・Day31、マイグレーション `AddInvoices`）**、**receipts・receipt_allocations と invoices.allocated_amount（2026-11-20・Day55、マイグレーション `AddReceipts`）** | invoices.due_date の値（回収条件を作る段階3。それまでは NULL）／繰越（invoices.previous_balance・received_amount・carried_over。入金を作る段階3。それまでは 0）／sales_records.reverses_id（赤伝を使う段階）／~~sales_orders.quotation_id~~（2026-11-18・Day53、マイグレーション `AddSalesOrderQuotation`）／customers.collection_terms（段階3）・products.standard_cost（段階4）／receipts.bank_statement_line_id（銀行データを取り込む段階5）と入金の方法（手形・相殺を扱う時。2026-11-20 本人の決定で、今は振込だけ）／audit_logs.user_id の users への外部キー（ユーザーを作る段階2。それまでは操作した人が無いので NULL を許す） |

**外部キーはすべて `ON DELETE RESTRICT`。** 取引データを物理削除しない決まりを、DBでも守る（親を消すと子が黙って消える `CASCADE` は使わない）。子のある親を消そうとすると、DB が SQLSTATE `23001` で止める（結合テストで確認）。

**DB で止めている業務の決まり**（ドメインでも止めている）:
- 番号（`number`）とコード（`code`）は必須で重複しない
- 受注・出荷・売上の番号は、DB のシーケンスで振る通し番号（`SO-000001`・`SH-000001`・`SR-000001`）。保存が失敗するとその番号は飛ぶ（欠番あり。2026-10-15 決定）。シーケンスの上限は 999999 で、超えるとシーケンスのエラーで保存が失敗する（番号は重ならない。桁を増やすときは、マイグレーションで上限と形を変える）
- **得意先別単価は、同じ得意先・商品で、有効な行の期間が重ならない**（排他制約 `ex_customer_prices_no_overlap`。無効の行は外す。末日は初日より前にできない `ck_customer_prices_valid_period`。2026-11-16・Day51、マイグレーション `AddCustomerPrices`）
- 税率は、同じ税区分で期間が重ならない（排他制約 `ex_tax_rates_no_overlap`。`btree_gist` 拡張を使う）。終了日は開始日より前にできない（`ck_tax_rates_valid_period`）
- 税区分と税率は、マイグレーション `SeedTaxCategories` で入れる（`STD` 標準 10%・`RED` 軽減 8%、どちらも 2019-10-01 から。本人の決定 2026-11-02）。税区分の登録の操作は無い。税率が変わる時は、新しいマイグレーションで今の期間を閉じ、次の期間を足す
- 1回の出荷に、同じ受注明細は1行
- **見積の有効期限は見積日より前にできない**（`ck_quotations_valid_period`）。番号は `QT-000001` の通し番号（見積専用のシーケンス `quotation_number_seq`。2026-11-17・Day52、マイグレーション `AddQuotations`）
- **同じ見積から受注は1つだけ**（`sales_orders.quotation_id` の一意インデックス。見積から作っていない受注は NULL で、何件でもよい。同時に2人が受注にしても1つだけ。受注を取り消しても見積は受注済のままで、作り直さない。2026-11-18・Day53、マイグレーション `AddSalesOrderQuotation`）
- **入金の割当の合計は入金額を、請求書への割当の合計は請求書の今回分（今回売上＋消費税）を超えない**（`receipts.allocated_amount` の `ck_receipts_allocated`、`invoices.allocated_amount` の `ck_invoices_allocated`。割当を足すたびに入金と請求書の行も更新するので、同じ請求書に2人が同時に充てると版数で止まる）。打ち消しの入金は元の入金を1つだけ指す（`receipts.reverses_id` の一意インデックス）。入金の番号は `RC-000001`（`receipt_number_seq`）。2026-11-20・Day55、マイグレーション `AddReceipts`
- 請求書は、同じ請求先・同じ締め日に1枚（一意インデックス）。番号は `IN-000001` の通し番号（受注などと同じ仕組みの、請求書専用のシーケンス `invoice_number_seq`）
- 売上は1枚の請求書にしか入らない（`sales_records.invoice_id`。入っていれば二重に請求しない。ドメインでも止め、同時に締めた場合は売上の版数で止まる）

締め日（5・10・15・20・25・31）や「出荷済み数量 ≤ 受注数量」などの CHECK 制約は付けていない。ドメインとテストで守っていて、DB にも同じ規則を書くと二重に直す必要が出るため（2026-10-07 のレビューで検討して見送り）。DBに直接書き込む別の入口ができたら見直す。

## 全表に共通する列（図では省略）

| 列 | 目的 |
|---|---|
| `created_at` / `created_by` / `updated_at` / `updated_by` | 誰がいつ作成・更新したか（`created_by`などは`users`への参照） |
| `row_version` | 楽観ロック（同時更新の衝突検知） |

2026-10-09（Day27）にマイグレーション `AddCommonColumns` で、`audit_logs` 以外の全表に足した。

| 列 | 型 | 値を入れるところ |
|---|---|---|
| `created_at`・`updated_at` | `timestamptz NOT NULL`（既定値 `now()`） | 保存のときに `SalesCoreDbContext` が入れる。既定値は、マイグレーションを当てた時点で既にあった行のため |
| `created_by`・`updated_by` | `varchar(100)`（NULL を許す） | 同上。ユーザーを作る段階2までは操作した人が無いので NULL。`users` への外部キーも段階2 |
| `row_version` | `integer NOT NULL`（既定値 0） | 更新のたびに1上げる。受注明細が変わったときは受注（集約の根）の版数も上げる |

`row_version` に PostgreSQL の `xmin`（行ごとに付く内部の番号）を使わないのは、同じトランザクションの中では値が変わらず、トランザクションを取り消す結合テストで衝突を再現できないため。

**物理削除はしない。** マスタは`is_active`で無効化し、取引データ（受注・売上・請求・入金など）の取消は、状態の変更か**赤黒**（打ち消しの伝票を立てる）で表す。2026-10-09 から次の3段で止めている: DB の外部キー（RESTRICT。子のある親）、保存のとき（`SalesCoreDbContext` が削除の印の付いた行を拒む。子の無い行も）、アーキテクチャテスト（`src` のコードに EF Core の削除の呼び出しと `DELETE FROM` の SQL が無い）。

---

## 0. 全体（領域をまたぐ主要な関係）

```mermaid
erDiagram
    customers ||--o{ sales_orders : "受注する"
    sales_orders ||--o{ shipments : "分納で複数回出荷"
    shipments ||--o{ sales_records : "出荷確定で売上計上"
    invoices ||--o{ sales_records : "締めでまとめる"
    customers ||--o{ invoices : "請求先として受け取る"
    invoices ||--o{ receipt_allocations : "消し込まれる"
    receipts ||--o{ receipt_allocations : "入金を割り当てる"
    suppliers ||--o{ purchase_orders : "発注される"
    purchase_orders ||--o{ goods_receipts : "分割で入荷"
    goods_receipts ||--o{ purchase_records : "検収で仕入計上"
    payments ||--o{ payment_allocations : "支払を割り当てる"
    supplier_invoices ||--o{ payment_allocations : "照合済の請求書が支払われる(2026-12-17)"
    products ||--o{ stock_movements : "入出庫"
    warehouses ||--o{ stock_movements : "入出庫"
    shipments ||--o{ stock_movements : "出庫を起こす"
    purchase_records ||--o{ stock_movements : "検収の入庫・赤伝の出庫(2026-12-14)"
```

---

## 1. マスタ（段階1：得意先・商品・税率・倉庫／段階3：得意先別単価／段階4：仕入先）

倉庫は出荷が参照するので段階1で作る（1件だけ登録して使う。複数倉庫で在庫を動かすのは段階4）。段階1の受注は商品の標準単価を使い、得意先別単価は段階3で足す。受注明細は受注時点の単価を写すので、後から単価表を足しても過去の受注は変わらない。

```mermaid
erDiagram
    customers ||--o{ customers : "請求先になる"
    customers ||--o{ customer_prices : "専用単価を持つ"
    products ||--o{ customer_prices : "専用単価がある"
    products }o--|| tax_categories : "税区分"
    tax_categories ||--o{ tax_rates : "期間ごとの税率"
    suppliers ||--o{ supplier_prices : "仕入単価を持つ"
    products ||--o{ supplier_prices : "仕入単価がある"

    customers {
        bigint id PK
        varchar code UK "得意先コード"
        varchar name "得意先名"
        bigint billing_customer_id FK "請求先。自分自身ならNULL"
        integer closing_day "締め日。請求先のときだけ意味を持つ(31=月末)"
        integer collection_months "回収月。0=当月・1=翌月・2=翌々月・3=3か月後(2026-11-25)"
        integer collection_day "回収日。5・10・15・20・25・31(月末)(2026-11-25)"
        boolean is_active
    }
    products {
        bigint id PK
        varchar code UK "商品コード"
        varchar name
        varchar unit "単位(個・箱など)"
        bigint tax_category_id FK
        numeric standard_price "標準販売単価"
        numeric standard_cost "標準原価。段階4では作らない(2026-12-03)"
        boolean is_active
    }
    tax_categories {
        bigint id PK
        varchar code UK "標準・軽減・非課税など"
        varchar name
    }
    tax_rates {
        bigint id PK
        bigint tax_category_id FK
        numeric rate "10.00 / 8.00"
        date valid_from "税率改定に備えて期間で持つ"
        date valid_to
    }
    customer_prices {
        bigint id PK
        bigint customer_id FK "請求先(支店には登録しない)"
        bigint product_id FK
        numeric unit_price "numeric(15,2)"
        date valid_from "初日を含む"
        date valid_to "末日を含む。NULLなら無期限"
        boolean is_active "誤りは無効にする(物理削除しない)"
    }
    suppliers {
        bigint id PK
        varchar code UK "仕入先コード"
        varchar name
        integer closing_day "仕入先の締め日(31は月末)"
        int payment_months "支払月(0=当月〜3=3か月後。2026-12-07)"
        int payment_day "支払日(31は月末)"
        boolean is_active
    }
    supplier_prices {
        bigint id PK
        bigint supplier_id FK
        bigint product_id FK
        numeric unit_cost "numeric(15,2)"
        date valid_from "初日を含む"
        date valid_to "末日を含む。NULLなら無期限"
        boolean is_active "誤りは無効にする(物理削除しない)"
    }
```

---

## 2. 販売（段階1：受注・出荷・売上・請求／段階2：承認／段階3：見積・入金・消込・月次締め）

```mermaid
erDiagram
    customers ||--o{ quotations : "見積を受け取る"
    quotations ||--o{ quotation_lines : "明細"
    quotations |o--o| sales_orders : "見積から受注(1つだけ)"
    customers ||--o{ sales_orders : "受注する"
    sales_orders ||--|{ sales_order_lines : "明細"
    sales_orders ||--o{ sales_order_approvals : "承認の記録"
    sales_orders ||--o{ shipments : "分納"
    warehouses ||--o{ shipments : "出荷元"
    shipments ||--|{ shipment_lines : "明細"
    sales_order_lines ||--o{ shipment_lines : "分納で複数回"
    shipments ||--o{ sales_records : "売上計上"
    sales_records ||--|{ sales_record_lines : "明細"
    sales_records |o--o| sales_records : "赤伝が元伝を打ち消す"
    invoices ||--o{ sales_records : "締めでまとめる"
    invoices ||--|{ invoice_tax_summaries : "税率ごとの集計"
    customers ||--o{ invoices : "請求先"
    customers ||--o{ receipts : "入金元(請求先)"
    receipts ||--o{ receipt_allocations : "割当"
    receipts |o--o| receipts : "打ち消しの入金が元の入金を指す"
    invoices ||--o{ receipt_allocations : "消込"
    customers ||--o{ receivable_balances : "月次の残高"
    monthly_closings ||--o{ receivable_balances : "締めた月の残高"

    quotations {
        bigint id PK
        varchar number UK "見積番号"
        bigint customer_id FK
        date quoted_on
        date valid_until
        varchar status "作成中・提出済・受注済・失注"
    }
    quotation_lines {
        bigint id PK
        bigint quotation_id FK
        bigint product_id FK
        numeric quantity
        numeric unit_price "見積日の単価を写す"
        numeric tax_rate "見積日の税率を写す(受注にする時は受注日の税率で決め直す)"
    }
    sales_orders {
        bigint id PK
        varchar number UK "受注番号"
        bigint customer_id FK "受注先(出荷先)"
        bigint quotation_id FK,UK "見積から作った場合(同じ見積から1つだけ)"
        date ordered_on
        varchar status "受付・承認待ち・承認済・一部出荷・出荷済・取消"
    }
    sales_order_lines {
        bigint id PK
        bigint sales_order_id FK
        bigint product_id FK
        numeric quantity "受注数量"
        numeric shipped_quantity "出荷済み数量(分納)。返品しても減らない"
        numeric returned_quantity "返品数量の累計"
        numeric unit_price "受注時点の単価を写す"
        numeric tax_rate "受注時点の税率を写す"
    }
    sales_order_approvals {
        bigint id PK
        bigint sales_order_id FK
        bigint approver_id FK "users"
        varchar decision "承認・却下"
        timestamp decided_at
        varchar comment
    }
    shipments {
        bigint id PK
        varchar number UK "出荷番号"
        bigint sales_order_id FK
        bigint warehouse_id FK
        date shipped_on "確定した日。指示の段階ではNULL"
        varchar status "指示・確定・取消"
    }
    shipment_lines {
        bigint id PK
        bigint shipment_id FK
        bigint sales_order_line_id FK
        numeric quantity
    }
    sales_records {
        bigint id PK
        varchar number UK "売上番号"
        bigint shipment_id FK "計上した出荷。返品の売上はNULL"
        bigint customer_id FK
        bigint billing_customer_id FK "計上時点の請求先を写す"
        bigint invoice_id FK "締めで請求書に入るまでNULL"
        bigint reverses_id FK "赤伝のとき元の売上。使う段階で作る"
        date recorded_on "売上日"
    }
    sales_record_lines {
        bigint id PK
        bigint sales_record_id FK
        bigint sales_order_line_id FK "もとの受注明細。返品は出荷明細を持たないので受注明細を指す"
        numeric quantity
        numeric unit_price
        numeric tax_rate
        numeric amount "税抜金額"
    }
    invoices {
        bigint id PK
        varchar number UK "請求書番号"
        bigint billing_customer_id FK
        date closing_date "締め日"
        date period_from
        date period_to
        numeric previous_balance "前回請求額"
        numeric received_amount "入金額。まだどの請求書にも数えていない入金(2026-11-25)"
        numeric carried_over "繰越額"
        numeric sales_amount "今回売上(税抜)"
        numeric tax_amount "消費税(税率ごとに1回端数処理した合計)"
        numeric total_amount "今回請求額"
        date due_date "支払期限。請求先の回収条件から決める。2026-11-25 より前の請求書はNULL"
        numeric allocated_amount "消し込んだ額。0以上、今回売上＋消費税まで"
        varchar status "確定・発行済・取消"
    }
    invoice_tax_summaries {
        bigint id PK
        bigint invoice_id FK
        numeric tax_rate
        numeric taxable_amount "税率ごとの対象額"
        numeric tax_amount "税率ごとに1回だけ端数処理"
    }
    receipts {
        bigint id PK
        varchar number UK "入金番号"
        bigint billing_customer_id FK
        date received_on
        numeric amount "打ち消しの入金は負"
        numeric allocated_amount "割当の合計。amount と同じ符号で、絶対値は amount 以下"
        bigint reverses_id FK "打ち消しの入金だけ。元の入金(一意)"
        boolean is_cancelled "打ち消された元の入金"
    }
    receipt_allocations {
        bigint id PK
        bigint receipt_id FK
        bigint invoice_id FK
        numeric amount "この請求に充てた額。打ち消しは負"
    }
    monthly_closings {
        bigint id PK
        date month UK "締めた月(1日)。前の月を締めないと次は締められない(2026-11-26)"
    }
    receivable_balances {
        bigint id PK
        bigint monthly_closing_id FK "monthly_closing_id と billing_customer_id で一意"
        bigint billing_customer_id FK
        numeric opening "期首(前の月の期末)"
        numeric sales "売上(税抜。売上日がその月)"
        numeric tax "消費税(締め日がその月の請求書)"
        numeric received "入金(入金日がその月。打ち消しは負)"
        numeric closing "期末 = opening + sales + tax - received(検査制約)"
    }
```

---

## 3. 購買（段階4）

発注と発注明細は 2026-12-11（Day69）に作った（マイグレーション `AddPurchaseOrders`）。承認は無く、入荷する倉庫は発注に1つ、納期は持たない（2026-12-11 本人の決定）。番号は `PO-000001` の通し番号（`purchase_order_number_seq`）。入荷の累計は発注の数量まで（`ck_purchase_order_lines_received`: 0 ≤ 入荷済み数量 ≤ 数量。Domain でも止める）。明細の税率は持たない（仕入の明細に検収日の税率を写す）。

入荷・検収と仕入は 2026-12-14（Day70）に作った（マイグレーション `AddGoodsReceiptsAndPurchaseRecords`）。入荷の倉庫は発注の倉庫なので、入荷に倉庫の列は持たない。入荷の取消は作らない。仕入日は検収日で、仕入の明細は入荷明細と商品を指す。取消は赤伝（`reverses_id` は一意。元の仕入に `is_cancelled`）。番号は `GR-000001`・`PU-000001`。合格の数は 0 以上・入荷数以下（`ck_goods_receipt_lines_quantity`）。仕入明細の数は 0 でなく、金額は 0 か数と同じ符号（黒伝は正、赤伝は負。`ck_purchase_record_lines_sign`。2026-12-15、PR #44 の AIレビューの Minor 3。マイグレーション `AddSignCheckToPurchaseRecordLines`）。

```mermaid
erDiagram
    suppliers ||--o{ purchase_orders : "発注先"
    warehouses ||--o{ purchase_orders : "入荷先(2026-12-11)"
    purchase_orders ||--|{ purchase_order_lines : "明細"
    purchase_orders ||--o{ goods_receipts : "分割で入荷"
    goods_receipts ||--|{ goods_receipt_lines : "明細"
    purchase_order_lines ||--o{ goods_receipt_lines : "分割で複数回"
    goods_receipts ||--o{ purchase_records : "検収で仕入計上"
    purchase_records ||--|{ purchase_record_lines : "明細"
    purchase_records |o--o| purchase_records : "赤伝が元伝を打ち消す"
    suppliers ||--o{ supplier_invoices : "請求してくる"
    supplier_invoices ||--|{ supplier_invoice_tax_lines : "税率ごとの額(2026-12-16)"
    supplier_invoices |o--o{ purchase_records : "照合済の時だけ照合した仕入"
    suppliers ||--o{ payments : "支払先"
    payments ||--o{ payment_allocations : "割当"
    supplier_invoices ||--o{ payment_allocations : "支払われる"
    suppliers ||--o{ payable_balances : "月次の残高"
    monthly_closings ||--o{ payable_balances : "締めた月の買掛金の残高(2026-12-18)"

    purchase_orders {
        bigint id PK
        varchar number UK "発注番号"
        bigint supplier_id FK
        bigint warehouse_id FK "入荷する倉庫(発注に1つ)"
        date ordered_on "日本時間の今日まで"
        varchar status "発注済・一部入荷・入荷済・取消"
    }
    purchase_order_lines {
        bigint id PK
        bigint purchase_order_id FK
        bigint product_id FK
        numeric quantity
        numeric received_quantity "入荷済み数量(分割入荷。仕入の累計から数量まで)"
        numeric purchased_quantity "仕入の数量の累計(合格 − 取り消した仕入。0以上。金額の累計差分に使う)"
        numeric unit_cost "明細で指定 → 発注日の仕入単価を写す"
    }
    goods_receipts {
        bigint id PK
        varchar number UK "入荷番号 GR-000001"
        bigint purchase_order_id FK "倉庫は発注の倉庫"
        date received_on "発注日から日本時間の今日まで"
        date inspected_on "検収日(=仕入日)。検収するまで NULL"
        varchar status "入荷(検収待ち)・検収済"
    }
    goods_receipt_lines {
        bigint id PK
        bigint goods_receipt_id FK
        bigint purchase_order_line_id FK
        numeric quantity "入荷数"
        numeric accepted_quantity "検収で合格した数。検収するまで NULL。不合格は発注の残りに戻す"
    }
    purchase_records {
        bigint id PK
        varchar number UK "仕入番号 PU-000001"
        bigint goods_receipt_id FK
        bigint supplier_id FK "発注の仕入先"
        bigint reverses_id FK "赤伝のとき元の仕入(一意)"
        date recorded_on "仕入日(検収日。赤伝は取り消した日。照合では赤伝を元の仕入日で数える)"
        boolean is_cancelled "赤伝で打ち消された"
        bigint supplier_invoice_id FK "照合済の仕入先の請求書。未照合は NULL(2026-12-16)"
    }
    purchase_record_lines {
        bigint id PK
        bigint purchase_record_id FK
        bigint goods_receipt_line_id FK
        bigint product_id FK
        numeric quantity "0でない。赤伝は負"
        numeric unit_cost "発注明細の単価"
        numeric tax_rate "検収日の税率"
        numeric amount "税抜。発注明細の仕入の累計で決める累計差分(0か数と同じ符号。赤伝は負)"
    }
    supplier_invoices {
        bigint id PK
        bigint supplier_id FK
        varchar number UK "自社の番号 SI-000001"
        varchar supplier_invoice_number "仕入先が付けた請求書番号(仕入先ごとに一意。取り消したものも含む)"
        date closing_date "仕入先の締め日"
        numeric total_amount "請求額(税率ごとの税抜額と消費税の合計)"
        date due_date "支払期限(登録の時に仕入先の支払条件から決める。2026-12-17)"
        numeric paid_amount "支払った額(割当の合計)。照合済だけ・請求額と同じ符号・請求額以下(ck_supplier_invoices_paid)"
        varchar status "照合済・不一致・取消(支払済の状態は持たず未払の額で表す。2026-12-17)。同じ仕入先・締め日は取消を除き1枚"
    }
    supplier_invoice_tax_lines {
        bigint id PK
        bigint supplier_invoice_id FK
        numeric tax_rate "請求書の税率(1枚に同じ税率は1行)"
        numeric taxable_amount "請求書の税抜額"
        numeric tax_amount "請求書の消費税"
    }
    payments {
        bigint id PK
        varchar number UK "支払番号 PY-000001"
        bigint supplier_id FK
        date paid_on "日本時間の今日まで。打ち消しは取り消した日"
        numeric amount "0でない。打ち消しは負。いつも割当の合計と同じ(前払は持たない)"
        bigint reverses_id FK "打ち消しのとき元の支払(一意)"
        boolean is_cancelled "打ち消された"
    }
    payment_allocations {
        bigint id PK
        bigint payment_id FK
        bigint supplier_invoice_id FK "照合済の請求書にだけ充てる"
        numeric amount "負の請求書への割当と打ち消しは負"
    }
    payable_balances {
        bigint id PK
        bigint monthly_closing_id FK "monthly_closing_id と supplier_id で一意(2026-12-18)"
        bigint supplier_id FK
        numeric opening "期首(前の月の期末)"
        numeric purchases "仕入(税抜。仕入日がその月。赤伝は取り消した日の月に負)"
        numeric tax "消費税(締め日がその月の照合済の仕入先の請求書)"
        numeric paid "支払(支払日がその月。打ち消しは負)"
        numeric closing "期末 = opening + purchases + tax - paid(検査制約)"
    }
```

---

## 4. 在庫（倉庫マスタのみ段階1、それ以外は段階4）

在庫の数は**入出庫の履歴（`stock_movements`）を正**とし、`stocks`はその集計を持つだけ（すぐ引けるように保持する写し）。数が合わなくなったら履歴から作り直せる。
引当済み（`stocks.allocated_quantity`）は、指示のままの出荷の明細の数の合計の写し（引当の表は作らない。2026-12-09 に作った）。

```mermaid
erDiagram
    products ||--o{ stocks : "倉庫ごとの在庫"
    warehouses ||--o{ stocks : "商品ごとの在庫"
    products ||--o{ stock_movements : "入出庫"
    warehouses ||--o{ stock_movements : "入出庫"
    warehouses ||--o{ stocktakes : "棚卸"
    stocktakes ||--|{ stocktake_lines : "明細"
    products ||--o{ stocktake_lines : "数える商品"
    stocktake_lines |o--o| stock_movements : "差の調整"
    shipment_lines |o--o| stock_movements : "出荷の確定の出庫"
    purchase_record_lines |o--o| stock_movements : "仕入の入庫・赤伝の出庫"

    warehouses {
        bigint id PK
        varchar code UK "倉庫コード"
        varchar name
        boolean is_active
    }
    stocks {
        bigint id PK
        bigint product_id FK
        bigint warehouse_id FK
        numeric on_hand_quantity "実在庫(履歴の集計)。0以上(検査制約)"
        numeric allocated_quantity "引当済み(指示のままの出荷の数)。0以上・実在庫以下(検査制約 ck_stocks_allocated)"
    }
    stock_movements {
        bigint id PK
        bigint product_id FK
        bigint warehouse_id FK
        numeric quantity "入庫は正、出庫は負。0にしない(検査制約)"
        varchar reason "棚卸の調整・出荷・仕入・仕入の取消"
        bigint shipment_line_id FK "出荷の確定によるとき"
        bigint purchase_record_line_id FK "仕入(検収)・赤伝によるとき(2026-12-14)"
        bigint stocktake_line_id FK "棚卸調整によるとき"
        date moved_on "入出庫の日(出荷は出荷日、棚卸調整は棚卸日)"
    }
    stocktakes {
        bigint id PK
        bigint warehouse_id FK
        date counted_on "棚卸日(開始した日)"
        varchar status "実施中・確定・中止。実施中は倉庫ごとに1つ(部分一意インデックス)"
    }
    stocktake_lines {
        bigint id PK
        bigint stocktake_id FK
        bigint product_id FK
        numeric book_quantity "帳簿上の数(開始の時の実在庫。帳簿に無い商品は0)"
        numeric counted_quantity "実際に数えた数(数えるまで NULL)"
    }
```

---

## 5. 帳票と外部連携（段階5）

> 2026-12-28（Day80）に、本人の決定（`docs/decisions/2026-12-25.md`・`2026-12-28.md`）に合わせて段階1の案を描き直した。**まだどの表も作っていない**（作る日は段階5の設計 `docs/specs/2026-12-28-stage5-documents-and-integration-design.md` の「作るもの」）。作る日に、その日の決定と合わせて直す。

```mermaid
erDiagram
    invoices ||--o| issued_documents : "請求書"
    shipments ||--o| issued_documents : "納品書"
    purchase_orders ||--o| issued_documents : "発注書"
    issued_documents ||--|{ document_issues : "発行と再発行"
    bank_statement_imports ||--|{ bank_statement_lines : "明細"
    bank_statement_lines |o--o| receipts : "入金として登録"
    customers ||--o{ bank_payer_names : "依頼人名を覚えた請求先"

    company_profiles {
        bigint id PK "1行だけ"
        varchar name "会社名"
        varchar registration_number "登録番号(Tと13桁)"
        varchar address
        varchar phone
        varchar bank_account "振込先"
    }
    issued_documents {
        bigint id PK
        varchar document_type "請求書・納品書・発注書"
        bigint invoice_id FK "3つのうち1つだけ(一意)"
        bigint shipment_id FK "同上"
        bigint purchase_order_id FK "同上"
        bytea content "最初に発行した PDF の本体。監査ログには写さない"
    }
    document_issues {
        bigint id PK
        bigint issued_document_id FK
        integer issue_number "何回目か(文書ごとに一意)"
        varchar issued_by "利用者の Id"
        timestamp issued_at
    }
    journal_exports {
        bigint id PK
        char year_month UK "対象月。同じ月を2回出さない"
        bytea content "出力したファイル"
        varchar exported_by "利用者の Id"
        timestamp exported_at
    }
    bank_statement_imports {
        bigint id PK
        varchar file_name
        varchar file_hash UK "同じファイルの二重の取り込みを防ぐ"
        timestamp imported_at
    }
    bank_statement_lines {
        bigint id PK
        bigint import_id FK
        date transaction_date
        numeric amount
        varchar payer_name_kana "振込依頼人名(カナ)"
        varchar match_status "未照合・自動・手動"
        bigint receipt_id FK "入金にした場合(一意)"
    }
    bank_payer_names {
        bigint id PK
        varchar payer_name_kana "振込依頼人名(カナ)"
        bigint billing_customer_id FK
    }
```

段階1の案から変えた所:
- 発行した PDF の本体（`issued_documents`）と、発行の履歴（`document_issues`）を分けた。ハッシュだけでは、再発行で同じ内容を出せないため
- 仕訳の明細の表（`journal_lines`）は作らず、出力したファイルを残す。仕訳は、締めた月の伝票から同じものを作り直せるため
- 依頼人名と請求先の対応（`bank_payer_names`）と、自社の情報（`company_profiles`）を足した

---

## 6. 権限と監査（段階1：監査ログ／段階2：ユーザー・役割）

ユーザーと役割はASP.NET Core Identityの表（`AspNetUsers`・`AspNetRoles`・`AspNetUserRoles`）を使う。ここでは業務側から参照する形だけを示す。

**2026-10-23（Day36）に作った形:**
- Identity の表は、業務の DbContext（`SalesCoreDbContext`）とは別の `SalesCoreIdentityDbContext` に置く。
  - 理由: 業務の保存の決まりが Identity には合わない。業務の保存では、削除を拒み、変更前後を JSON で監査ログに残し、全表に共通の列を足す。そのまま当てると、パスワードのハッシュが監査ログに写り、役割を外す操作が止められる。
  - マイグレーションは `Persistence/IdentityMigrations`、履歴の表は `__identity_migrations_history`。
- 表と列の名前は Identity の既定（`AspNetUsers`・`PasswordHash` など、snake_case ではない）のままにする。名前を変えると、Identity の更新のたびに対応づけを直すことになるため。足した2列だけ snake_case にする。
  - `display_name`（`varchar(100)`、NOT NULL）
  - `is_active`（`boolean`、NOT NULL、既定 true）
- `audit_logs.user_id` と、業務の表の `created_by`・`updated_by` は、`AspNetUsers.Id` の値を入れる（Day37）。DbContext が別なので外部キーは張らない。

```mermaid
erDiagram
    users ||--o{ user_roles : "持つ"
    roles ||--o{ user_roles : "割り当てられる"
    users ||--o{ audit_logs : "操作した"

    users {
        varchar id PK "Identityのユーザー"
        varchar user_name UK
        varchar display_name
        boolean is_active
    }
    roles {
        varchar id PK
        varchar name UK "営業・経理・購買・管理者"
    }
    user_roles {
        varchar user_id FK
        varchar role_id FK
    }
    audit_logs {
        bigint id PK
        varchar user_id FK
        varchar entity_type "対象の表"
        bigint entity_id
        varchar action "作成・更新・状態変更・取消"
        jsonb before_values
        jsonb after_values
        timestamp occurred_at
    }
```

---

## 業務上の決定（2026-09-24・Day16で確定）

詳細は`business-rules.md`が唯一の定義元。構造に効くものだけをここに再掲する。

| 決定 | 構造への影響 |
|---|---|
| 金額は円単位、単価は小数2桁、数量は小数3桁 | `numeric(15,0)` / `numeric(15,2)` / `numeric(15,3)` |
| 端数は四捨五入。消費税は**税率ごとに1回だけ** | `invoice_tax_summaries`で税率ごとに持つ |
| 売上は**出荷基準**（出荷確定日に計上） | `sales_records.recorded_on`＝出荷確定日。検収の受け取りは持たない |
| 締め日は得意先ごとに選ぶ（5/10/15/20/25/月末） | `customers.closing_day` |
| 締め後の訂正は**翌月に赤黒** | `sales_records.reverses_id`。確定した請求書は変えない |
| 承認は税抜100万円以上（基準額は設定で持つ） | `sales_order_approvals` |
| 買掛金は売掛金と同じ月次締めで確定する（2026-12-18） | `payable_balances`（`monthly_closings` の子。売掛金の `receivable_balances` と同じ形）。締めた月の日付の仕入・支払・仕入先の請求書は、トリガー `reject_closed_month` でも止める |
| **仕入先請求書と照合してから支払う** | `supplier_invoices`と`supplier_invoice_tax_lines`を追加し、照合した仕入に `purchase_records.supplier_invoice_id` を付ける（2026-12-16。販売の請求書と売上と同じ形。`supplier_invoice_matches` は作らなかった）。支払は照合済みの請求書に割り当てる |

## まだ決めていないこと

- 値引き・返品の入力方法（赤黒で表す方針は決定済み）
- 与信限度額のチェック
- 倉庫間の在庫移動の承認
- 締め日を途中で変更した場合の扱い
