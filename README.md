# QBO transaction API

An ASP.NET Core 10 API for organizations, team members, QuickBooks Online companies, invoice imports, customer and invoice exports, and scheduled exports. Sign in with Intuit to activate a **30-day trial with one QBO company and unlimited monthly records**. Paid plan selections are stored as pending. Scalar provides the interactive API reference. Invoice imports support the `Invoices` sheet in the supplied US and Non-US examples.

## Prerequisites

- .NET 10 SDK (the repo's `global.json` pins the 10.0.405 feature band; `dotnet` may roll to a newer patch)
- PostgreSQL 16 or later; Docker is sufficient for local development
- An Intuit Developer app with QuickBooks Online Accounting scope, sandbox credentials, and a redirect URI matching `Qbo__RedirectUri`

The .NET 10 SDK installed locally under `.dotnet/` during development is ignored by Git. Install your own SDK or run `./.dotnet/dotnet.exe` if that directory is present.

## Run locally

### Docker Compose (recommended for local development)

Copy `.env.example` to `.env`, fill in the required values and generate a token encryption key. These commands work in Windows PowerShell 5.1 and PowerShell 7:

```powershell
Copy-Item .env.example .env
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$bytes = New-Object byte[] 32
$rng.GetBytes($bytes)
$tokenKey = [Convert]::ToBase64String($bytes)
$rng.Dispose()
"QBO_TOKEN_ENCRYPTION_KEY=$tokenKey"
```

Copy the output line into `.env`. Choose a separate `POSTGRES_PASSWORD`. Configure your Intuit sandbox app's redirect URI as `http://localhost:5000/oauth/callback`. Start the stack and check the API:

```powershell
docker compose up --build -d
Invoke-RestMethod http://localhost:5000/health
```

Leave the stack running while using the interactive page below. When finished, run `docker compose down`; it keeps the named PostgreSQL volume. The API applies migrations on startup and runs the import worker in the same container. `docker compose down -v` deletes local jobs and encrypted QBO tokens. Rebuild after code edits with `docker compose up --build -d`. PostgreSQL is also available on the host at `127.0.0.1:5433` for local database tools. Dummy QBO IDs can start the local API for health checks, but connecting a company and importing require real sandbox credentials.

### Use the interactive API page

Keep the Compose stack running and open `http://localhost:5000/` (or `http://localhost:5000/scalar/v1`). The page is available in Development only and lets you fill forms and send requests without writing a script. Its OpenAPI document is at `/openapi/v1.json`.

1. Open `/api/auth/intuit/start` in a browser with sign-in configured as described below. After Intuit sign-in, redeem the returned code at `POST /api/auth/intuit/exchange` with `{"code":"..."}`. Select **Bearer** in Scalar and enter the returned `accessToken`.
2. Create an organization using `POST /api/organizations` with `{"name":"My firm"}`. Send its ID as `X-Organization-Id`. Review `GET /api/plans` and activate the free trial with `POST /api/subscriptions/trial`. Use `GET /api/subscriptions` for active, expired, and pending records, and `GET /api/entitlements` for current access and company usage.
3. Run **Start QBO authorization**. Open the returned `authorizationUrl` and approve your sandbox company. Then list connections and copy the `realmId`. The OAuth callback links the company to the selected organization.
4. Preview a CSV or XLSX invoice file. Enter that `realmId`, choose `US` or `NonUS`, select a file, and use `Invoices` as `sheetName` for either supplied multi-sheet workbook. Leave `mappingJson` and `presetId` empty when headers already match.
5. Check every invoice's `issues` and `ignoredHeaders`, then submit selected `refNumbers` with the returned `jobId` and `previewVersion`. Check status and download results. `NeedsReview` requires checking QBO before retrying.
6. For exports, inspect `GET /api/exports/capabilities`, preview with `POST /api/exports/preview`, run `POST /api/exports`, and download `/api/exports/{jobId}/download`. Create schedules with `POST /api/schedules` using `OneTime`, `Daily`, `Weekly`, or `Monthly`. List schedules with `GET /api/schedules` and pause or resume with `PATCH /api/schedules/{id}`.

An owner or admin creates an invitation at POST /api/organizations/{id}/invitations using the Intuit email and role of the recipient. Share the returned link privately, or share the one-time code if the client URL is unconfigured. The recipient signs in with Intuit and submits the code to POST /api/invitations/accept. The client can save the invitation fragment before sign-in and submit it after exchanging the sign-in code. Acceptance joins the existing subscription. Use POST /api/companies/{realmId}/grants to grant an ordinary member access to a company.

The interactive page is an API testing tool. It does not automatically choose invoices or submit them after preview.

### Download sample files from Scalar

In Scalar, open **Sample downloads**, select **Bearer**, and enter your API access token. Run **List original workbooks, import templates, and export samples** (`GET /api/samples`), then use the download operation for the record and region you want. You can do this before creating an organization or connecting QuickBooks.

- **Original workbooks** (`/api/samples/originals/{region}`) use `us` or `non-us`. These are the complete supplied workbooks. Some worksheets cover records with no current import route.
- **XLSX import templates** (`/api/samples/imports/{entity}/{region}`) use the record and region shown in the catalog. Use `any` for records with a shared template. Replace example names, references, account IDs, and other company-specific values before uploading. Each template has one worksheet, so leave `sheetName` blank when you preview it.
- **CSV export samples** (`/api/samples/exports/{entity}`) show the default columns and example values for each supported export.

To enable the original downloads in Docker, place `Transaction_Pro_Importer_Online_Sample_Import_Files_-_US_Version.xlsx` and `Transaction_Pro_Importer_Online_Sample_Import_Files_-_Non-US_Version.xlsx` in `.samples/originals/` at the repository root. Compose mounts this directory read-only. To use a different directory under `.samples/` or outside the repository, set `SAMPLE_ORIGINALS_DIR` in `.env`. For host runs, set `Samples__OriginalsDirectory` to the full directory path. The catalog marks missing originals as unavailable.

### Current capability matrix

| Operation | Supported now |
| --- | --- |
| Import | Invoice, Bill, Sales Receipt, Credit Memo, Estimate, Purchase Order, Payment, Bill Payment, Journal Entry, Deposit, Refund Receipt, Vendor Credit, Transfer, Expense, Credit Card Credit, Time Activity, Customer, Vendor, Item, Account, Class, and Location CSV/XLSX with preview and selected submission. |
| Export | Invoice, Bill, Sales Receipt, Credit Memo, Estimate, Purchase Order, Payment, Bill Payment, Journal Entry, Deposit, Refund Receipt, Vendor Credit, Transfer, Expense, Credit Card Credit, and Time Activity CSV with transaction date filters. Customer, Vendor, Item, Account, Class, Location, Employee, and Term CSV with selected fields. |
| Delete | Immediate and one-time scheduled bulk deletion for Invoice, Bill, Sales Receipt, Credit Memo, Estimate, Purchase Order, Payment, Bill Payment, Refund Receipt, Vendor Credit, and Transfer by QuickBooks ID, with preview, confirmation, and run history. |
| Deactivate | Immediate and one-time scheduled Customer, Vendor, Item, and Account bulk deactivation by QuickBooks ID, with preview, confirmation, and per-record results. |
| Reactivate | Immediate and one-time scheduled Customer, Vendor, Item, and Account bulk reactivation by QuickBooks ID, with preview, confirmation, and run history. |
| Schedule | One-time, daily, weekly, and monthly exports and imports, with pause/resume and import run history. |
| Company | OAuth connect/reconnect, list, disconnect, member grants |
| Team | Sign in with Intuit, organization creation, single-use invitations, member removal, owner transfer |
| Trial | 30 days from activation, one company, unlimited monthly records, status endpoint |
| Paid plans | Essentials, Growth, Premium catalog and monthly or annual pending selections |

Each export has a 50,000-row technical ceiling. Transaction exports can use a narrower date range if the endpoint returns `422 export_row_limit`. Export artifacts remain downloadable for seven days and export metadata is retained for 90 days. Paid plan choices are pending until billing is implemented. Use `PUT /api/subscriptions/selection` with `{"planKey":"growth","interval":"Annual"}` to record interest, or `DELETE /api/subscriptions/selection` to withdraw it.

### Phase 2 export example

Use `GET /api/exports/capabilities/Bill` to discover fields and whether a date filter is supported. Send the same body to the preview and export endpoints, with your bearer token and `X-Organization-Id`.

```json
{
  "realmId": "<connected QBO company ID>",
  "entity": "Bill",
  "fields": ["DocNumber", "TxnDate", "VendorId", "TotalAmt"],
  "from": "2026-11-01",
  "to": "2026-11-30"
}
```

Dates are inclusive and filter on QBO's transaction date. For scheduled Invoice and Bill exports, `lookbackDays` selects a start date that many days before the run date in the schedule's timezone. The end date is the run date. Vendor, Item, and Account include active and inactive records. These exports contain one row per record, with transaction totals recorded at the header level.

### Export QBO sales receipts and credit memos

Use `GET /api/exports/capabilities/SalesReceipt` or `GET /api/exports/capabilities/CreditMemo` to see available fields. Both exports include one row per document. Sales Receipts include `DepositToAccountId`, and Credit Memos include `Balance` when QuickBooks returns it.

Send the same JSON body to `POST /api/exports/preview` or `POST /api/exports` with your bearer token and `X-Organization-Id`. Use `CreditMemo` as the entity to export credit memos.

```json
{
  "realmId": "<connected QBO company ID>",
  "entity": "SalesReceipt",
  "fields": ["DocNumber", "TxnDate", "CustomerId", "TotalAmt", "Currency"],
  "from": "2026-12-01",
  "to": "2026-12-31"
}
```

The dates are inclusive and filter on the QuickBooks transaction date. Either bound can be omitted. Download the resulting CSV from `GET /api/exports/{jobId}/download`. If no transactions match, the CSV contains the selected column headers.

### Export QBO estimates and purchase orders

Use `GET /api/exports/capabilities/Estimate` or `GET /api/exports/capabilities/PurchaseOrder` to discover the available fields. Each CSV contains one row per document. Estimate fields include `CustomerId`, `ExpirationDate`, and `TxnStatus`. Purchase Order fields include `VendorId`, `APAccountId`, and `POStatus`.

Send this request to `POST /api/exports/preview` to check the first 25 rows, then to `POST /api/exports` to create the CSV. Include the bearer token and `X-Organization-Id` header.

```json
{
  "realmId": "<connected QBO company ID>",
  "entity": "PurchaseOrder",
  "fields": ["DocNumber", "TxnDate", "VendorId", "POStatus", "TotalAmt", "Currency"],
  "from": "2026-12-01",
  "to": "2026-12-31"
}
```

The optional `from` and `to` bounds are inclusive and apply to `TxnDate`. Supply either date on its own for an open-ended range or omit both for all dates. Download the results from `GET /api/exports/{jobId}/download`. [Intuit query filters](https://static.developer.intuit.com/output_html/qbo/docs/learn/explore-the-quickbooks-online-api/data-queries.html)

### Export QBO payments and bill payments

Use `GET /api/exports/capabilities/Payment` or `GET /api/exports/capabilities/BillPayment` to discover available columns. Each CSV has one row per QuickBooks record. Payment columns include `PaymentRefNum`, `CustomerId`, `TotalAmt`, and `UnappliedAmt`. Bill Payment columns include `DocNumber`, `VendorId`, `PayType`, and the applicable funding account ID.

Send the same body to `POST /api/exports/preview` and `POST /api/exports` with your bearer token and `X-Organization-Id` header.

```json
{
  "realmId": "<connected QBO company ID>",
  "entity": "Payment",
  "fields": ["Id", "PaymentRefNum", "TxnDate", "CustomerId", "TotalAmt", "UnappliedAmt"],
  "from": "2026-12-01",
  "to": "2026-12-31"
}
```

Either date bound is optional. Inclusive filters use the QuickBooks transaction date. Download the CSV with `GET /api/exports/{jobId}/download`. [Intuit Payment API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/Payment) · [Intuit Bill Payment API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/billpayment)

### Export journal entries, deposits, refunds, vendor credits, and transfers

Use `JournalEntry`, `Deposit`, `RefundReceipt`, `VendorCredit`, or `Transfer` with the existing export endpoints. Each CSV has one row per QuickBooks transaction. Date bounds are optional and inclusive. Use `GET /api/exports/capabilities/{entity}` for the complete column list.

Transfer exports include `FromAccountId`, `ToAccountId`, and `Amount`. For `Deposit`, `DepositToAccountId` is the destination account. For `RefundReceipt`, QuickBooks uses the same field for the account funding the refund. [Intuit Transfer fields](https://static.developer.intuit.com/sdkdocs/qbv3doc/ippdotnetdevkitv3/html/b57696e0-31c9-6adb-bc91-4253163ffaed.htm) · [Intuit Deposit API](https://developer.intuit.com/docs/api/accounting/deposit) · [Intuit Refund Receipt API](https://developer.intuit.com/docs/api/accounting/refundreceipt)

Use `Class`, `Department` (Location), `Employee`, or `Term` to export reference lists. Classes and locations include their parent ID and fully qualified name. Employee exports contain the record ID, display name, and QuickBooks active flag. Terms include the due-day field for the type of term that QuickBooks returns.

### Schedule QBO transaction exports

Create a schedule with `POST /api/schedules` using your bearer token and `X-Organization-Id` header. Choose an entity from `GET /api/exports/capabilities`, set the frequency to `OneTime`, `Daily`, `Weekly`, or `Monthly`, and supply a timezone and the first run time. For date bounds or a rolling lookback, choose an entity whose capabilities show `supportsTransactionDate`.

Use inclusive `from` and `to` transaction dates for a fixed range. Either bound can be omitted. For a rolling range, supply `lookbackDays` from 1 to 365 and omit both fixed dates. The range ends on the scheduled date in the schedule's timezone and starts that many days earlier.

```json
{
  "realmId": "<connected QBO company ID>",
  "entity": "BillPayment",
  "fields": ["DocNumber", "TxnDate", "VendorId", "PayType", "TotalAmt"],
  "from": "2026-12-01",
  "to": "2026-12-31",
  "frequency": "OneTime",
  "timeZoneId": "Asia/Phnom_Penh",
  "nextRunAt": "2027-01-01T08:00:00+07:00"
}
```

For received payments, use `Payment` and select fields such as `PaymentRefNum`, `CustomerId`, and `UnappliedAmt`. Use `GET /api/exports/capabilities/{entity}` for all available fields.

Use `GET /api/schedules/{scheduleId}/runs` for history. Each entry shows the effective date range, status, and job link. A completed run includes a `downloadUrl` while its CSV is available. Use `limit` and the returned `nextBefore` cursor to page through runs. CSVs remain available for seven days and run metadata for 90 days.

### Import QBO bills

1. Upload multipart form data to `POST /api/imports/bills/preview` with `realmId`, `region` (`US` or `NonUS`), and `file`. Use `sheetName=Bills` for the supplied multi-sheet workbooks. Send your bearer token and `X-Organization-Id`.
2. Check `bills[].issues` and `ignoredHeaders`. Preview resolves references and checks for duplicates in QBO without creating bills. A bill with an error cannot be submitted.
3. Send `{"realmId":"<id>","previewVersion":1,"refNumbers":["B-100"]}` to `POST /api/imports/bills/{jobId}/submit` using the actual preview version. The response links to the shared import status endpoint. Download row results with `GET /api/imports/{jobId}/results.csv?realmId=<id>`.

```csv
RefNumber,Vendor,TxnDate,DueDate,ExpenseAccount,ExpenseDesc,ExpenseAmount,LineItem,LineQty,LineUnitPrice
B-100,Acme Supply,2026-11-01,2026-11-30,Office Supplies,Paper,25.00,,,
B-100,,,,,,,Parts,2,5.50
```

Rows with the same `RefNumber` form one bill. You can leave repeated header values blank. Use separate uploads if two vendors use the same reference number. References are matched by name against existing QBO records. Use a colon-delimited full name for an item or account under a parent. A Bill can mix expense and item lines. Amounts use a decimal point and dates use `yyyy-MM-dd` or `M/d/yyyy`.

`APAccount`, `SalesTerm`, and `PrivateNote` are optional. Non-US imports support `AmountsInclTax`, `ExpenseTaxCode`, and `LineTaxCode`. Populated currency, exchange rate, class, location, or billable fields block submission because those accounting fields are outside this release. Other unmapped values, including address columns, produce warnings and are omitted. Review a bill marked `NeedsReview` in QBO before calling `POST /api/imports/bills/{jobId}/retry/{refNumber}?realmId=<id>`. The API checks QBO again before requeuing it. Each preview accepts up to 10 MB, 5,000 rows, and 500 bills.

### Import QBO customers and vendors

1. Upload multipart form data to `POST /api/imports/customers/preview` or `POST /api/imports/vendors/preview`. Include the bearer token, `X-Organization-Id`, `realmId`, and `file`. Set `sheetName=Customers` or `sheetName=Vendors` when using the supplied multi-sheet workbooks. No region field is required.
2. Review `contacts[].issues` and `ignoredHeaders`. Each row represents one contact. A blank `DisplayName` falls back to the company name, then the person's name. Duplicate display names in the file and names already used by active or inactive QBO customers, vendors, or employees block submission. Preview does not create or update QBO records.
3. Submit to `POST /api/imports/customers/{jobId}/submit` or `POST /api/imports/vendors/{jobId}/submit` with `{"realmId":"<id>","previewVersion":1,"displayNames":["Acme Supply"]}` using the actual preview version. Follow the returned status link. For these jobs, `refNumber` in status and results CSV is the display name.

```csv
DisplayName,CompanyName,Email,PhoneNumber
Acme Supply,Acme Supply Ltd,orders@example.com,+85512345678
```

The API imports names, email, phone, website, active status, and addresses. Customers also support notes and separate billing and shipping addresses. The API reports unmapped fields. Populated unsupported settings, such as currency, sales terms, tax settings, and opening balances, block the row by default. To intentionally omit those settings, set `ignoreUnsupportedFields=true` on preview and review the warnings before submitting. Each upload accepts up to 10 MB and 500 rows.

The worker rechecks display names before creating records. A collision that appears after preview or an uncertain write is reported as `NeedsReview`. After checking QBO, you can request a retry at the matching `/{jobId}/retry` endpoint with `{"realmId":"<id>","displayName":"Acme Supply"}`. The API rechecks QBO before it requeues the attempt.

### Import QBO items and accounts

1. Upload multipart form data to `POST /api/imports/items/preview` or `POST /api/imports/accounts/preview`. Include the bearer token, `X-Organization-Id`, `realmId`, and `file`. For the supplied workbooks, set `sheetName=Products and Services` or `sheetName=Accounts`. Each upload accepts up to 10 MB and 500 rows.
2. Review `entries[].issues`. Both imports check for duplicate names in the file and in QuickBooks, including inactive records. Account imports also check for duplicate account numbers. Item SKU is informational.
3. Send `{"realmId":"<id>","previewVersion":1,"names":["Consulting"]}` to the matching `POST /api/imports/items/{jobId}/submit` or `POST /api/imports/accounts/{jobId}/submit` endpoint. Use the preview version and select names without errors. The worker rechecks duplicates before creating records. Use the response's status link or download `GET /api/imports/{jobId}/results.csv?realmId=<id>` for per-name results.
4. To retry a row that requires review after resolving the issue, send `{"realmId":"<id>","name":"Consulting"}` to the matching `POST /api/imports/items/{jobId}/retry` or `POST /api/imports/accounts/{jobId}/retry` endpoint.

Item CSV example:

```csv
Name,Type,SKU,UnitPrice,IncomeAccount,Taxable
Consulting,Service,SVC-001,125,Services,Y
```

Supported Item types are `Service`, `NonInventory`, and `Inventory`. Optional fields also include `SalesDescription`, `PurchaseDescription`, `PurchaseCost`, `ExpenseAccount`, and `Active`. `IncomeAccount`, `ExpenseAccount`, and `InvAssetAccount` reference existing active QuickBooks accounts by name or full name, such as `Parent:Child`. Purchase fields require an expense account. Inventory also requires enabled tracking, a sales income account, a cost-of-goods-sold account, `InvAssetAccount`, `QtyOnHand`, and `InvStartDate`. Provide `PurchaseCost` for a positive opening quantity. Fill in those opening fields before importing Inventory rows from the Non-US sample.

Account CSV example:

```csv
Name,AccountType,AccountSubType,AccountNumber,Description,Active
Operating Checking,Bank,Checking,00100,Operating cash account,true
```

Account imports create top-level accounts. `Name` and `AccountType` are required. QuickBooks applies company-specific account type, subtype, and number rules at creation. Store XLSX account numbers as text to preserve leading zeros. Populated unsupported accounting fields block affected rows by default. Set `ignoreUnsupportedFields=true` to omit optional settings such as `Currency` and review the warnings. Hierarchy and opening balances still block affected rows.

### Import QBO classes and locations

Send multipart `realmId`, `file`, and optional `sheetName` to `POST /api/imports/classes/preview` or `POST /api/imports/locations/preview`.

```csv
Name,ParentId
North Region,
Service Desk,51
```

Leave `ParentId` blank for a top-level record. For a child, use the ID of an active parent of the same type in the destination company. Export `Class` or `Department` to look up those IDs. To create a new parent and its children, submit the parent first and use its returned ID in a second import.

Keep `ParentId` formatted as text in Excel. When opening an export CSV in Excel, import the ID column as text to preserve all its digits.

Send `realmId`, `previewVersion`, and the selected preview `refNumbers` to the matching `/{jobId}/submit` endpoint. A root reference is its name. A child reference is `ParentId:Name`. Use the returned job URL for status and the standard import results CSV. Download a Class or Location workbook from **Sample downloads** in Scalar.

### Import QBO sales receipts and credit memos

Use `POST /api/imports/sales-receipts/preview` or `POST /api/imports/credit-memos/preview`. Send multipart form data with `realmId`, `region` (`US` or `NonUS`), and a CSV or XLSX `file`. Include `sheetName` for a workbook with multiple worksheets. Each upload supports up to 10 MB, 5,000 rows, and 500 documents.

```csv
RefNumber,Customer,TxnDate,LineItem,LineQty,LineUnitPrice,PrivateNote
SR-104,Acme,2026-12-12,Consulting,2,50,Already paid
SR-104,,,Parts,1,25,
```

- Repeat `RefNumber` for each item line. Supply the customer and date once per document, or repeat the same values. Use a fixed reference of up to 21 characters.
- Supply `LineAmount` or both `LineQty` and `LineUnitPrice`. Use positive amounts for credit memos. Optional sales fields include `LineDesc`, US `LineTaxable`, and Non-US `LineTaxCode`. When using `LineTaxCode`, provide `AmountsInclTax` as `TaxInclusive`, `TaxExcluded`, or `NotApplicable`.
- For Sales Receipts, set `DepositToAccount` to an active Bank or Other Current Asset account by name, or leave it blank for the QuickBooks default. Import a Sales Receipt to record a sale that has already been paid. [Intuit Sales Receipt API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/SalesReceipt)
- Use a single-currency QuickBooks company. Enable custom transaction numbers so the importer can preserve and check `RefNumber`. Credit Memo imports also require QuickBooks to report that automatic credit application is off. The worker rechecks these settings before writing. [Intuit company preferences](https://developer.intuit.com/docs/api/accounting/preferences) · [Automatic credit application](https://quickbooks.intuit.com/learn-support/en-us/help-article/customer-refunds-credits/create-apply-credit-memos-delayed-credits-online/L5kne9EiI_US_en_US)

Review each preview document's `issues`. Submit eligible references to the matching `POST /api/imports/sales-receipts/{jobId}/submit` or `POST /api/imports/credit-memos/{jobId}/submit` endpoint with `realmId`, `previewVersion`, and `refNumbers`. Follow the returned status URL or download `GET /api/imports/{jobId}/results.csv?realmId=<id>`. Reconcile any `NeedsReview` result in QuickBooks before submitting that reference elsewhere.

### Import QBO estimates and purchase orders

Open [Scalar API reference](http://localhost:5000/scalar/v1) and choose **Estimate imports** or **Purchase Order imports**. Call `POST /api/imports/estimates/preview` or `POST /api/imports/purchase-orders/preview` as an organization member with an active trial and company access. Send multipart form data with `realmId`, `region` (`US` or `NonUS`), and a CSV or XLSX `file`. Set `sheetName` to select an XLSX worksheet. Each file supports up to 10 MB, 5,000 rows, and 500 documents.

An Estimate requires `RefNumber`, `Customer`, `TxnDate`, `LineItem`, and either `LineAmount` or both `LineQty` and `LineUnitPrice`. Optional `ExpirationDate` must be on or after `TxnDate`. Use a single-currency company with custom sales transaction numbers enabled. [Intuit Estimate API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/Estimate)

```csv
RefNumber,Customer,TxnDate,ExpirationDate,LineItem,LineAmount,PrivateNote
EST-104,Acme,2026-12-12,2027-01-12,Consulting,100,December estimate
EST-104,,,,Parts,25,
```

A Purchase Order requires `RefNumber`, `Vendor`, `TxnDate`, an `APAccount` that resolves to an Accounts Payable account, and item lines. Use a single-currency company with purchase orders and custom purchase transaction numbers enabled. Optional fields include `PrivateNote` and `LineDesc`. For Non-US purchase orders, use `AmountsInclTax` and `LineTaxCode` for regional tax. [Intuit Purchase Order API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/PurchaseOrder)

```csv
RefNumber,Vendor,TxnDate,APAccount,LineItem,LineQty,LineUnitPrice
PO-104,Acme Supply,2026-12-12,Accounts Payable,Parts,4,12.50
PO-104,,,,Supplies,2,8.25
```

Repeat `RefNumber` on each line. Preview lists the source rows and validation issues without creating documents. Submit eligible references with `realmId`, `previewVersion`, and `refNumbers` to `POST /api/imports/estimates/{jobId}/submit` or `POST /api/imports/purchase-orders/{jobId}/submit`. Follow the returned status URL or download `GET /api/imports/{jobId}/results.csv?realmId=<id>`. The worker checks company settings and duplicate numbers again before creation. For `NeedsReview` outcomes, reconcile the reference in QuickBooks.

### Import recorded QBO payments and bill payments

Use `POST /api/imports/payments/preview` for payments received against invoices or `POST /api/imports/bill-payments/preview` for recorded bill payments funded by check or credit card, including vendor-credit applications with either funding type. Send multipart `realmId`, `file`, and optional `sheetName`. Use a single-currency QuickBooks company. Each file accepts up to 100 rows and 10 MB. [Intuit Payment API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/Payment) · [Intuit Bill Payment API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/billpayment)

```csv
RefNumber,InvoiceId,CustomerId,AccountId,TxnDate,Amount,PrivateNote
REC-104,1042,27,35,2026-12-14,25.50,Payment received
REC-104,1043,,,,14.50,
```

```csv
RefNumber,BillId,VendorId,AccountId,TxnDate,Amount,PrivateNote
CHK-204,3051,48,42,2026-12-14,80.00,Check already issued
```

- Use QuickBooks IDs from the matching exports. For Payments, `AccountId` selects an active bank or Undeposited Funds account. For Bill Payments, optional `PayType` is `Check` (the default when blank or omitted) or `CreditCard`, ignoring case. `AccountId` must select an active bank account for `Check` or an active credit card account for `CreditCard`. Preview returns the effective `payType`, and the importer uses the bill's A/P account.
- For customer Payments, use one row per invoice allocation. Rows with the same case-insensitive `RefNumber` become one Payment. Enter the customer, receiving account, date, and optional note once, or repeat the same values. Preview shows each allocation, its open balance and source row, and the payment total in `amount`. For Bill Payments, use one row per bill and repeat the case-insensitive `RefNumber` to create one payment across multiple bills. Enter `VendorId`, `AccountId`, `TxnDate`, optional `PrivateNote`, and optional `PayType` once per group or repeat matching values. Every bill in the group must share the vendor and A/P account. Each bill and each selected vendor credit may appear once per file.
- Each invoice or bill can appear once per file. Allocate all or part of its open balance with a positive amount and up to two decimal places. Use `YYYY-MM-DD` or an XLSX date cell for `TxnDate`. Download the two-invoice XLSX example in Scalar under **Sample downloads**, or at `/api/samples/imports/Payment/any`.
- To apply an existing Vendor Credit with either `PayType=Check` or `PayType=CreditCard`, fill in both `VendorCreditId` and `CreditAmount`. Leave both blank for a payment without a credit. For example, use `Amount=100.00` and `CreditAmount=25.00` to apply 100.00 to the bill with a funded remainder of 75.00. Set both amounts equal for a credit-only application. Supply an active bank account for Check or an active credit card account for CreditCard, including when the credit covers the full bill amount. Preview shows the available credit, applied credit, and net `fundedAmount`; Check-credit rows also retain `checkAmount`. The credit must belong to the same vendor and A/P account as the bill, and each credit can appear once per file. Set `TxnDate` on or after the credit date.
- QuickBooks must return the A/P account on both source transactions to verify a credit application. Under Scalar **Sample downloads**, choose **BillPaymentWithVendorCredit** for examples with and without a remaining check, or download `/api/samples/imports/BillPaymentWithVendorCredit/any`. Submit through **Bill Payment imports**. An uncertain Bill Payment write keeps all selected bills and credits reserved for reconciliation. If QuickBooks returns a payment ID, it appears in the results.
- QuickBooks duplicate checks use the customer's Payment references or the Bill Payment document number. This API also reserves each submitted reference for its company and transaction entity (`Payment` or `BillPayment`). Check and CreditCard share the BillPayment reference namespace.
- Submit eligible references with `realmId`, `previewVersion`, and `refNumbers` to `POST /api/imports/payments/{jobId}/submit` or `POST /api/imports/bill-payments/{jobId}/submit`. Follow the returned job URL or download `GET /api/imports/{jobId}/results.csv?realmId=<id>`.
- Submission reserves the target invoices while the payment is active. The worker rechecks every invoice and the receiving account before writing. Create a new preview if a balance or version changes. For `NeedsReview`, compare the reference and applications in QuickBooks before submitting another payment. When a worker is interrupted during a customer payment write, the affected invoices stay reserved for reconciliation.

These endpoints enter accounting records for payments already made. Customer Payment requests explicitly disable processing. Check-funded Bill Payments are not queued for printing. Credit-card-funded Bill Payments use the credit card ledger account without charging a card or collecting card details. Credit card rows can include `VendorCreditId` and `CreditAmount` together to apply an existing credit. The card-funded remainder is `Amount` minus `CreditAmount`.

For a credit-card-funded Bill Payment, upload this CSV to `POST /api/imports/bill-payments/preview` with `realmId`, `file`, and optional `sheetName` for XLSX:

```csv
RefNumber,BillId,VendorId,AccountId,TxnDate,Amount,PayType,PrivateNote
CARD-BPAY-001,410,201,42,2026-01-15,100.00,CreditCard,Payment already made by credit card
```

Replace the bill, vendor, and active credit card account IDs with IDs from your company. In Scalar **Sample downloads**, use **BillPaymentCreditCard**, or download the [XLSX template](/api/samples/imports/BillPaymentCreditCard/any). Both CSV and XLSX follow the same validation rules. Review the returned `payType`, `accountId`, `amount`, `fundedAmount`, and `issues`, then use the returned `jobId` in `POST /api/imports/bill-payments/{jobId}/submit`:

```json
{
  "realmId": "your-company-id",
  "previewVersion": 1,
  "refNumbers": ["CARD-BPAY-001"]
}
```

Use the `previewVersion` returned by preview. Follow the accepted response's job URL and download `/api/imports/{jobId}/results.csv?realmId=<id>`. The worker rechecks the account type, company currency, and bill snapshot before writing. Check and credit card submissions share the same bill reservation. An uncertain QuickBooks result keeps the bill reserved and requires reconciliation.

For a vendor-credit application with card funding, use the same preview and submit endpoints with these columns:

```csv
RefNumber,BillId,VendorId,AccountId,TxnDate,Amount,PayType,VendorCreditId,CreditAmount
CARD-VC-001,410,201,42,2026-01-15,100.00,CreditCard,510,25.00
CARD-VC-002,411,201,42,2026-01-15,50.00,CreditCard,511,50.00
```

The first row applies 100.00 to the bill using 25.00 of vendor credit and records a card-funded remainder of 75.00. The second applies 50.00 of credit with a zero remainder. Replace all IDs, and retain an active credit card account for both rows. Preview exposes `creditAmount`, `availableCredit`, and `fundedAmount`; it omits `checkAmount` for card rows. Download the [card-and-vendor-credit XLSX template](/api/samples/imports/BillPaymentCreditCardWithVendorCredit/any) under Scalar **Sample downloads**, then submit only the eligible references using the returned job ID and preview version.

The bill and credit must have matching vendor and source A/P accounts, sufficient balances, and valid source versions; the credit date must not be after the payment date. Bill and credit reservations are shared across Check and CreditCard jobs. Every source is rechecked before writing and retained if the write is uncertain. Card confirmation stays strict even for zero-remainder applications: omitted card details, A/P account, reference, date, or mismatched bill/credit allocations produce `NeedsReview`. Reconcile the returned QuickBooks ID and linked transactions before retrying.

#### Grouped customer Payments with Credit Memos

Upload a CSV to `POST /api/imports/payments/preview`, or use the **PaymentWithCreditMemo** workbook in Scalar **Sample downloads**. The same columns work in XLSX. Replace the sample IDs and date with open invoices, available Credit Memos, and an active receiving account from your company.

```csv
RefNumber,InvoiceId,CustomerId,AccountId,TxnDate,Amount,CreditMemoId,CreditAmount
PAY-PARTIAL,310,101,40,2026-01-15,60.00,610,15.00
PAY-PARTIAL,311,,,,40.00,611,10.00
PAY-CREDIT,312,101,,2026-01-15,20.00,612,20.00
PAY-CREDIT,313,,,,30.00,613,30.00
```

Each reference is one Payment. `Amount` on each row is the amount applied to its invoice. Supply both credit columns to use an existing Credit Memo from the same customer, or leave both blank on an invoice paid entirely in cash. Each invoice and Credit Memo may appear once per file. The payment date must be on or after the dates of the selected Credit Memos. Leave `AccountId` blank for a credit-only group. Positive cash receipts require an active bank or Undeposited Funds account.

Preview shows each invoice allocation, its Credit Memo and available credit, the group credit total, and `receivedAmount`. The example records 75.00 in cash for `PAY-PARTIAL` and 0.00 for `PAY-CREDIT`. Submit eligible references with `realmId`, `previewVersion`, and `refNumbers` to `POST /api/imports/payments/{jobId}/submit`. If a write is uncertain, the result is `NeedsReview`. Reconcile it in QuickBooks. The invoice and Credit Memo reservations remain in place after a manual check.

#### Grouped Check and CreditCard Bill Payments

Upload this CSV to `POST /api/imports/bill-payments/preview`, or select **BillPaymentGrouped** under Scalar **Sample downloads** for the [XLSX template](/api/samples/imports/BillPaymentGrouped/any). Replace the sample IDs with open bills, available credits, and active funding accounts from your QuickBooks company.

```csv
RefNumber,BillId,VendorId,AccountId,TxnDate,Amount,PayType,VendorCreditId,CreditAmount
GROUP-CHECK,410,201,40,2026-01-15,60.00,Check,510,15.00
GROUP-CHECK,411,,,,40.00,,511,10.00
GROUP-CARD,412,201,42,2026-01-15,80.00,CreditCard,512,20.00
GROUP-CARD,413,,,,20.00,,,
```

Preview returns two payments. Each applies 100.00 to its bills. The Check funds 75.00 after credits and the CreditCard funds 80.00. For each group, `billAllocations` lists the bill IDs, applied amounts, open balances, source rows, and any credit allocations. An issue on any row blocks the whole reference. Submit eligible references once each using `POST /api/imports/bill-payments/{jobId}/submit` with `realmId`, `previewVersion`, and `refNumbers`. If the write is uncertain, the result is `NeedsReview` and every bill and credit in the group stays reserved.

### Import QBO journal entries and deposits

Use `POST /api/imports/journal-entries/preview` or `POST /api/imports/deposits/preview` with multipart `realmId`, a CSV or XLSX `file`, and optional `sheetName`. Each file accepts up to 100 lines and 10 MB for a single-currency QuickBooks company. Use the QuickBooks account IDs and amounts with up to two decimal places. Rows with the same `RefNumber` form one transaction. Enter header values once per reference or repeat the same values on each line. Use `YYYY-MM-DD` or an XLSX date cell for `TxnDate`.

**Journal Entries** require positive debit and credit lines with equal totals. Use `EntityType` and `EntityId` for the customer on A/R lines and the vendor on A/P lines. `PrivateNote` and line `Description` are optional. [Intuit Journal Entry API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/journalentry)

```csv
RefNumber,TxnDate,AccountId,PostingType,Amount,Description
JE-1042,2026-12-14,51,Debit,120.00,December expense
JE-1042,,62,Credit,120.00,December offset
```

**Direct deposits** use positive lines, an active bank destination, and active source accounts that differ from the destination. Direct lines exclude Undeposited Funds, A/R, and A/P. The worker uses the import reference at the start of the QuickBooks memo to detect an earlier deposit with the same reference and date. `PrivateNote` and line `Description` are optional. [Intuit Deposit API](https://developer.intuit.com/docs/api/accounting/deposit)

```csv
RefNumber,TxnDate,DepositToAccountId,AccountId,Amount,PrivateNote
DP-1042,2026-12-14,35,74,120.00,December cash receipt
DP-1042,,,75,45.00,
```

**Linked bank deposits** group existing QuickBooks Payments and Sales Receipts that are in Undeposited Funds. Use one row per source transaction and its full positive QuickBooks amount. Enter the QuickBooks record ID in `LinkedTxnId`, and use `Payment` or `SalesReceipt` in `LinkedTxnType`. The deposit date must be on or after both source dates. Use a linked-only file and omit `AccountId` and `Description`.

```csv
RefNumber,TxnDate,DepositToAccountId,LinkedTxnType,LinkedTxnId,Amount,PrivateNote
DP-1043,2026-12-14,35,Payment,310,75.00,December bank deposit
DP-1043,,,SalesReceipt,311,25.00,
```

In Scalar, download the **LinkedDeposit** template from **Sample downloads**, or use `GET /api/samples/imports/LinkedDeposit/any`. Submit through **Deposit imports**. Linked files use manual submission. To detect deposits created outside the importer, both preview and the worker check QuickBooks deposit history. If more than 50,000 deposits must be scanned, validation stops before writing. A source reserved by a successful or uncertain import stays reserved. If a deposit is marked `NeedsReview`, check the QuickBooks deposit and its links before acting on the source transactions. [Intuit linked transaction guide](https://static.developer.intuit.com/output_html/qbo/docs/workflows/manage-linked-transactions.html)

Preview returns transaction totals, source rows, and validation issues. Submit eligible references with `realmId`, `previewVersion`, and `refNumbers` to `POST /api/imports/journal-entries/{jobId}/submit` or `POST /api/imports/deposits/{jobId}/submit`. The worker checks active references and duplicates again before writing. Follow the returned job URL or download `GET /api/imports/{jobId}/results.csv?realmId=<id>` for outcomes.

### Import recorded refunds, vendor credits, and transfers

Send a multipart `file` and `realmId` to these preview endpoints. For XLSX files with multiple worksheets, include `sheetName`. Set `region` to `US` or `NonUS` for Refund Receipts and Vendor Credits. Download an XLSX layout from `/api/samples/imports/{entity}/{region}`, using `any` as the Transfer template region.

| Entity | Preview endpoint | Required fields |
| --- | --- | --- |
| `RefundReceipt` | `POST /api/imports/refund-receipts/preview` | `RefNumber`, `Customer`, `TxnDate`, `LineItem`, `DepositToAccount`, `PaymentRefNumber`, and `LineAmount` or quantity and unit price |
| `VendorCredit` | `POST /api/imports/vendor-credits/preview` | `RefNumber`, `Vendor`, `TxnDate`, and an expense or item line with a positive amount |
| `Transfer` | `POST /api/imports/transfers/preview` | `RefNumber`, `TxnDate`, `FromAccountId`, `ToAccountId`, `Amount` |

- **Refund Receipt** records a refund already issued. Supply the active Bank or Other Current Asset account name as `DepositToAccount` and the original refund reference as `PaymentRefNumber`. The request records item lines and omits payment processing, email, and print instructions. [Intuit Refund Receipt API](https://developer.intuit.com/docs/api/accounting/refundreceipt)
- **Vendor Credit** records a standalone credit. Use `ExpenseAccount` with `ExpenseAmount`, or `LineItem` with `LineAmount` or `LineQty` and `LineUnitPrice`. You can also name an A/P account through `APAccount`. The request leaves bill links empty. [Intuit Vendor Credit API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/VendorCredit)
- **Transfer** records an existing movement between two distinct active bank accounts. Use one row per transfer and numeric QuickBooks account IDs. The importer includes the unique `RefNumber` in the QuickBooks memo and checks for the same reference and date before writing. [Intuit Transfer fields](https://static.developer.intuit.com/sdkdocs/qbv3doc/ippdotnetdevkitv3/html/b57696e0-31c9-6adb-bc91-4253163ffaed.htm)

All three imports require a single-currency company and accept `PrivateNote`. Refund Receipts and Vendor Credits also require custom transaction numbers for the corresponding sales or purchase settings. Group their lines by `RefNumber`. The preview reports populated unsupported fields, including links, currency overrides, and payment instructions. Transfers accept up to 100 rows. Refund Receipts and Vendor Credits accept up to 5,000 rows and 500 documents. The file limit is 10 MB.

After preview, post `realmId`, `previewVersion`, and the selected `refNumbers` to `/api/imports/{entity-path}/{jobId}/submit`, using the same path segment as the preview. Review the import status and CSV results through the shared `/api/imports/{jobId}` and `/api/imports/{jobId}/results.csv` endpoints with `realmId` in the query. Resolve `NeedsReview` in QuickBooks first if the write outcome is uncertain.

### Import and export recorded expenses and credit card credits

1. In Scalar, open **Expense imports** or **Credit Card Credit imports**. Send a CSV or XLSX file to `POST /api/imports/expenses/preview` or `POST /api/imports/credit-card-credits/preview`. Include `realmId`, `file`, and optionally `sheetName`. Use your bearer token and `X-Organization-Id`.
2. Review the funding account, charge or credit direction, expense category, amounts, and row issues. Submit selected references to `POST /api/imports/<route>/{jobId}/submit` with `realmId`, `previewVersion`, and `refNumbers`. Use the returned status URL and the standard import results CSV.
3. To export, use `Expense` or `CreditCardCredit` with `POST /api/exports`. You can select columns and pass inclusive `from` and `to` transaction dates. Download the CSV from the completed export job. Each export scans at most 50,000 Purchase records in the selected date range.

Both import templates use `RefNumber`, `TxnDate` (YYYY-MM-DD or an XLSX date cell), `PaymentAccountId`, `ExpenseAccountId`, and positive `Amount` values. Rows sharing a reference form one transaction. Repeat or leave shared fields blank after the first row. Expenses also require `PaymentType` (`Cash`, `Check`, or `CreditCard`). Use a bank account for cash and checks, or a credit card account for card expenses and credits. `VendorId`, `Description`, and `PrivateNote` are optional.

This import handles up to 100 account-based lines per file in a single-currency company. Use it for recorded amounts without separate tax codes. QuickBooks stores the import reference in the transaction's private note. Scalar's **Sample downloads** has XLSX templates at `/api/samples/imports/Expense/any` and `/api/samples/imports/CreditCardCredit/any` and CSV export examples at `/api/samples/exports/Expense` and `/api/samples/exports/CreditCardCredit`.

### Import and export Time Activity

Send multipart `realmId`, `file`, and optional `sheetName` to `POST /api/imports/time-activities/preview`. Use one row per non-billable activity.

```csv
RefNumber,NameOf,TxnDate,WorkerId,Hours,Minutes,Description
TIME-001,Employee,2026-12-14,51,0,35,Site visit
TIME-002,Vendor,2026-12-14,201,2,0,Consultation
```

Use the IDs from the Employee or Vendor export. Enter both duration fields as whole numbers and use minutes from 0 to 59. Use an ISO date or an XLSX date cell. Review row issues, then send `realmId`, `previewVersion`, and selected `refNumbers` to `POST /api/imports/time-activities/{jobId}/submit`. Follow the returned job URL for results. References stay in Transaction Pro and are reserved per QuickBooks company after a successful or uncertain write.

For CSV exports, use `entity: "TimeActivity"` with the standard export endpoints. Send optional inclusive `from` and `to` dates to filter by `TxnDate`. Find the import workbook and CSV export example under **Sample downloads** in Scalar. [Intuit TimeActivity API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/timeactivity)

### Bulk delete QBO transactions

An organization owner or admin with an active trial can delete up to 25 records of a single type in one job. Deletion is permanent. Use the QuickBooks `Id` column from the matching export. QuickBooks transaction IDs are strings in these requests.

1. Send `POST /api/deletes/preview` with your bearer token and `X-Organization-Id`. For example, use `{"realmId":"<id>","entity":"Transfer","ids":["1042","1043"]}`. Supported entities are `Invoice`, `Bill`, `SalesReceipt`, `CreditMemo`, `Estimate`, `PurchaseOrder`, `Payment`, `BillPayment`, `RefundReceipt`, `VendorCredit`, and `Transfer`. Preview reads QuickBooks and shows each document number, date, payee, totals, and eligibility when available. Estimates and Purchase Orders also show their QuickBooks transaction status.
2. Within 15 minutes, send `POST /api/deletes/{jobId}/confirm` as the same user with the realm and exact eligible IDs you wish to delete. For example, use `{"realmId":"<id>","ids":["1042"],"confirmation":"DELETE"}`. Repeating the same selection returns the existing job. A different selection requires a new preview once the job is confirmed.
3. Poll the `Location` URL or call `GET /api/deletes/{jobId}`. The worker verifies access and checks each selected record again before deleting it. A changed or newly linked record is skipped. Results include `Deleted`, `Skipped`, `Rejected`, and `NeedsReview`. A job marked `Completed` can have a mix of outcomes. For `NeedsReview`, verify the record directly in QuickBooks before considering another job. An interrupted job never resumes automatically.

4. Use `GET /api/deletes/runs?realmId=<id>` for confirmed run history. Follow each run's `detailsUrl` for per-record results. Use `limit` and `offset` to paginate.

For invoices, bills, sales receipts, credit memos, estimates, and purchase orders, linked transactions or existing payment or credit applications can block a row. Missing records and incomplete QuickBooks data also block a row. Sales Receipt deletion also checks for card-payment data and bank deposit links in QuickBooks. Credit Memos must still show the full amount available. [Intuit delete operations](https://static.developer.intuit.com/output_html/qbo/docs/learn/explore-the-quickbooks-online-api.html) · [Intuit deposit links](https://developer.intuit.com/docs/api/accounting/deposit)

Converted Estimates are blocked. Purchase Orders must be open in QuickBooks. Both types are blocked when QuickBooks shows a link at the document or line level. The worker rechecks eligibility and uses the QuickBooks version captured at preview to prevent deletion after an edit. [Intuit linked transactions](https://static.developer.intuit.com/output_html/qbo/docs/workflows/manage-linked-transactions.html) · [Purchase Order status](https://quickbooks.intuit.com/learn-support/en-us/help-article/purchase-orders/add-purchase-orders-expenses-bills-checks-online/L9pRK49uC_US_en_US)

Payment previews show the invoice IDs and applied amounts. Bill Payment previews show the bill IDs and applied amounts for recorded checks. Review those applications before confirming because permanently deleting the payment record removes its application from the linked invoice or bill. The worker skips records whose version or applications changed. The API blocks Payments with processing or card details or linked deposits, Bill Payments other than recorded checks, and credit or journal applications. [Intuit Payment deletion](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/Payment) · [Intuit Bill Payment deletion](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/billpayment)

Refund Receipt previews show the funding account ID and block card-processed refunds and deposit links. Vendor Credits must still have their full balance available. Transfer previews show the source and destination account IDs and block transfers linked to deposits. All three block linked or voided transactions. [Intuit Refund Receipt deletion](https://developer.intuit.com/docs/api/accounting/refundreceipt) · [Intuit Vendor Credit deletion](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/VendorCredit) · [Intuit deposit links](https://developer.intuit.com/docs/api/accounting/deposit)

The API records who confirmed each job. Unconfirmed previews are cleaned up one day after their confirmation window closes. Confirmed job results are retained in PostgreSQL.

### Schedule bulk deletion of QBO transactions

An organization owner or admin with an active trial can schedule one permanent deletion of up to 25 records of a single type. Use `Invoice`, `Bill`, `SalesReceipt`, `CreditMemo`, `Estimate`, `PurchaseOrder`, `Payment`, `BillPayment`, `RefundReceipt`, `VendorCredit`, or `Transfer`, and take the QuickBooks `Id` values from the matching export. Each scheduled deletion requires its own preview and confirmation.

1. Send `POST /api/delete-schedules/preview` with your bearer token and `X-Organization-Id`. For example, use `{"realmId":"<id>","entity":"Transfer","ids":["1042","1043"],"scheduledAt":"2027-01-15T09:00:00+07:00"}`. Use a future date and include its UTC offset. Review the returned time and eligible records.
2. Send `POST /api/delete-schedules/{jobId}/confirm` as the same user before the scheduled time and within 15 minutes of preview. Use `{"realmId":"<id>","ids":["1042"],"confirmation":"DELETE"}` to approve that exact selection. The job remains `Scheduled` until the worker claims it at or after the confirmed time.
3. Read `GET /api/delete-schedules/runs?realmId=<id>` for confirmed run history. Follow each run's `detailsUrl` or call `GET /api/delete-schedules/{jobId}` for per-record outcomes. History accepts `limit` and `offset` and returns `nextOffset` when more runs are available.
4. To cancel a confirmed job before it starts, send `DELETE /api/delete-schedules/{jobId}`. The run and its `Cancelled` result remain in history.

The worker rechecks membership, trial, company connection, QuickBooks eligibility, and the version from preview before each deletion. It skips changed records, Sales Receipts with card-payment data or deposit links, and Credit Memos with applied credit. Payment previews show their invoice or bill applications. The worker skips payments with changed applications and applies the same protections as immediate deletion, including the check-only restriction for Bill Payments. Processed Refund Receipts, applied Vendor Credits, and Transfers linked to deposits are also blocked. A job expires if it cannot start within 15 minutes of its scheduled time. Uncertain writes are marked `NeedsReview` and require checking QuickBooks. Interrupted runs are not replayed automatically.

### Bulk deactivate QBO customers, vendors, items, and accounts

An organization owner or admin with an active trial can deactivate up to 25 records of one entity per job. Deactivation marks records inactive in QuickBooks and keeps their existing historical references. Use the `Id` column from the matching export.

1. Send `POST /api/deactivations/preview` with your bearer token and `X-Organization-Id`. For example, use `{"realmId":"<id>","entity":"Customer","ids":["221","222"]}`. The entity can be `Customer`, `Vendor`, `Item`, or `Account`. Preview shows the name, active state, any available balance or stock quantity, and eligibility for each record.
2. Within 15 minutes, send `POST /api/deactivations/{jobId}/confirm` as the same user with the exact eligible IDs and the confirmation phrase. For example, use `{"realmId":"<id>","ids":["221"],"confirmation":"DEACTIVATE"}`. Repeating the same selection returns the existing job.
3. Follow the `Location` header or call `GET /api/deactivations/{jobId}` for per-record results. The worker checks access, eligibility, and the QuickBooks version again before applying a sparse `Active=false` update. Records that changed or became inactive are skipped. Verify any `NeedsReview` outcome directly in QuickBooks before considering another job.

Preview blocks inactive and missing records, customers and vendors with nonzero or unavailable balances, inventory with nonzero or unavailable stock, item categories, customer projects, and records with child records. It also blocks protected accounts, balance-sheet accounts without a confirmed zero balance, and accounts assigned to active products or services. QuickBooks may reject other dependencies when applying the update.

### Schedule bulk deactivation of QBO records

An organization owner or admin with an active trial can schedule a one-time deactivation of up to 25 records of one type. Use QuickBooks IDs from the matching export. Supported entities are `Customer`, `Vendor`, `Item`, and `Account`.

1. Send `POST /api/deactivation-schedules/preview` with your bearer token and `X-Organization-Id`. For example, use `{"realmId":"<id>","entity":"Customer","ids":["221","222"],"scheduledAt":"2027-01-15T09:00:00+07:00"}`. Choose a future date, include the UTC offset, and review the returned time and eligibility.
2. Send `POST /api/deactivation-schedules/{jobId}/confirm` as the same user before the scheduled time and within 15 minutes of preview. For example, use `{"realmId":"<id>","ids":["221"],"confirmation":"DEACTIVATE"}`. A confirmed job stays `Scheduled` until the worker claims it at or after the chosen time.
3. Read `GET /api/deactivation-schedules/runs?realmId=<id>` for confirmed runs, or follow a run's `detailsUrl` to see individual outcomes. History accepts `limit` and `offset` and returns `nextOffset` when more runs are available. Use `DELETE /api/deactivation-schedules/{jobId}` to cancel a confirmed run before it starts. Cancelled runs stay in history.

Before each update the worker rechecks access, eligibility, and the QuickBooks version from preview. Records that have changed or are already inactive are skipped, as are records that gain a balance, stock, or a protected dependency. A job expires if it cannot start within 15 minutes of its scheduled time. Uncertain writes appear as `NeedsReview` and require checking QuickBooks.

### Bulk reactivate QBO records

An organization owner or admin with an active trial can reactivate up to 25 records of one type per job. Use the QuickBooks `Id` column from the matching Customer, Vendor, Item, or Account export.

1. Send `POST /api/reactivations/preview` with your bearer token and `X-Organization-Id`. For example, use `{"realmId":"<id>","entity":"Customer","ids":["221","222"]}`. Review each record's active state and eligibility.
2. Within 15 minutes, send `POST /api/reactivations/{jobId}/confirm` as the same user with the exact selected eligible IDs. For example, use `{"realmId":"<id>","ids":["221"],"confirmation":"REACTIVATE"}`. Repeating the same selection returns the existing job.
3. Read `GET /api/reactivations/runs?realmId=<id>` for confirmed runs, or call `GET /api/reactivations/{jobId}` for individual results. History accepts `limit` and `offset` and returns `nextOffset` when more results are available.

The worker rechecks access, eligibility, and record versions before setting `Active=true`. Preview blocks already-active or missing records, inactive or missing parents, and items with unavailable or inactive linked accounts. Inventory items require a known zero quantity on hand. The API also blocks item categories and customer projects. Changed records are skipped. Verify any `NeedsReview` outcome directly in QuickBooks before starting another run. [Intuit's guidance on reactivating products and services](https://quickbooks.intuit.com/learn-support/en-us/help-article/small-business-processes/remove-merge-product-service/L3iSvRjH4_US_en_US)

### Schedule bulk reactivation of QBO records

An organization owner or admin with an active trial can schedule a one-time reactivation of up to 25 Customers, Vendors, Items, or Accounts of one type. Use the QuickBooks IDs from the matching export.

1. Send `POST /api/reactivation-schedules/preview` with your bearer token and `X-Organization-Id`. For example, use `{"realmId":"<id>","entity":"Customer","ids":["221","222"],"scheduledAt":"2027-01-15T09:00:00+07:00"}`. Choose a future date, include the UTC offset, and review the returned time and eligibility.
2. Send `POST /api/reactivation-schedules/{jobId}/confirm` as the same user within 15 minutes of preview and before the scheduled time. For example, use `{"realmId":"<id>","ids":["221"],"confirmation":"REACTIVATE"}`. The confirmed job stays `Scheduled` until the worker claims it at or after the chosen time.
3. View confirmed runs with `GET /api/reactivation-schedules/runs?realmId=<id>`. Follow the run's `detailsUrl` for individual outcomes. History accepts `limit` and `offset` and returns `nextOffset` when more runs are available. Use `DELETE /api/reactivation-schedules/{jobId}` to cancel a confirmed job before it starts. Cancelled and expired runs stay in history.

The worker applies the same eligibility checks as immediate reactivation and rechecks access and the QuickBooks version before updating each record. A run expires if it cannot start within 15 minutes of its scheduled time. Review records reported as `NeedsReview` directly in QuickBooks.

### Bulk update QBO invoices and bills

Use an organization owner or admin session with an active trial and a connected QuickBooks company. Take the QuickBooks `Id` from the Invoice or Bill export. Each request accepts one entity type, up to 25 rows, and a CSV or XLSX file up to 10 MB.

```csv
Id,DueDate,PrivateNote
221,2027-01-31,Revised due date agreed with the customer
222,,Follow up next week
```

Use `Id` and at least one of `DueDate` or `PrivateNote`. Use `YYYY-MM-DD` for dates or native date cells in Excel. A blank value keeps the current value. Remove other columns before uploading.

1. Send `POST /api/updates/preview` as multipart form data with `realmId`, `entity` (`Invoice` or `Bill`), and `file`. For a workbook with multiple sheets, include `sheetName`. Send your bearer token and `X-Organization-Id`. Review the before-and-after values and any blocked rows.
2. Within 15 minutes, send `POST /api/updates/{jobId}/confirm` as the same user. Select eligible IDs with a body such as `{"realmId":"<id>","ids":["221"],"confirmation":"UPDATE"}`. Repeating the same selection returns the existing job.
3. List confirmed runs with `GET /api/updates/runs?realmId=<id>`, or read per-row outcomes with `GET /api/updates/{jobId}`. The history supports `limit` and `offset` and returns `nextOffset` when another page is available.

The worker rechecks access and the QuickBooks record version before each sparse update. A record changed since preview is skipped. For a `NeedsReview` outcome, check QuickBooks before starting another run. [Invoice reference](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/invoice) · [Bill reference](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/bill)

### Bulk update QBO sales receipts and credit memos

Send `POST /api/updates/preview` as multipart form data with `realmId`, `entity` (`SalesReceipt` or `CreditMemo`), and a CSV or XLSX `file`. Include `sheetName` for a workbook with multiple worksheets. Use the QuickBooks `Id` from the corresponding export, with up to 25 records per file.

```csv
Id,PrivateNote,CustomerMemo
221,Reviewed by accounting,Thank you for your business
222,Checked against our records,
```

Use `PrivateNote` for the internal memo and `CustomerMemo` for the message that can appear on the customer document. The upload accepts up to 4,000 characters for the private note and 1,000 for the customer memo. Blank cells keep the current value. The preview shows before-and-after values and blocks voided documents.

Confirm eligible IDs within 15 minutes at `POST /api/updates/{jobId}/confirm` with `realmId`, `ids`, and `"confirmation":"UPDATE"`. QuickBooks versions are checked again before the worker sends the selected memo fields. View confirmed runs at `GET /api/updates/runs?realmId=<id>` and follow each run's `detailsUrl` for row outcomes. [Intuit's sparse update guidance](https://github.com/intuit/quickbooks-online-mcp-server#updates-and-deletes)

### Bulk update QBO estimates and purchase orders

Use `POST /api/updates/preview` with multipart `realmId`, `entity` (`Estimate` or `PurchaseOrder`), and a CSV or XLSX `file`. Include `sheetName` to select a worksheet. Use an organization owner or admin session with an active trial and access to the connected company. Each file accepts up to 25 rows with unique QuickBooks IDs.

| Entity | Update columns |
| --- | --- |
| `Estimate` | `PrivateNote`, `CustomerMemo`, `ExpirationDate` |
| `PurchaseOrder` | `PrivateNote` |

Include `Id` and at least one update column. A blank cell leaves the current value as-is. Estimate expiration dates use `YYYY-MM-DD` or an XLSX date cell and must be on or after the transaction date. The API blocks converted and voided Estimates. The worker sends only the approved fields. [Intuit Estimate API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/Estimate) · [Intuit sparse updates](https://github.com/intuit/quickbooks-online-mcp-server#updates-and-deletes)

```csv
Id,ExpirationDate,CustomerMemo
1042,2027-01-31,Offer extended through January
```

Preview shows the old and new values and source row numbers. Within 15 minutes, send `POST /api/updates/{jobId}/confirm` with the same `realmId`, selected eligible `ids`, and `"confirmation":"UPDATE"`. Read `GET /api/updates/runs?realmId=<id>` and follow each run's `detailsUrl` for results. The worker skips records changed since preview and records uncertain writes as `NeedsReview`.

### Bulk update QBO payments and bill payments

Send multipart `realmId`, `entity` (`Payment` or `BillPayment`), and a CSV or XLSX `file` to `POST /api/updates/preview`. Use an organization owner or admin session with an active trial and company access. Include `sheetName` to select a worksheet from an XLSX file.

```csv
Id,PrivateNote
1042,Reviewed during month-end close
```

Each upload takes up to 25 unique QuickBooks IDs and supports editing the private note of a recorded payment. Blank notes keep the current value. Notes can contain up to 4,000 characters. Preview shows the source row and before-and-after values, and blocks voided or processor-linked records. The worker sends the approved private note and record version using a sparse update. [Intuit sparse update guidance](https://github.com/intuit/quickbooks-online-mcp-server#updates-and-deletes)

Within 15 minutes, send `POST /api/updates/{jobId}/confirm` with the same `realmId`, selected eligible `ids`, and `"confirmation":"UPDATE"`. View confirmed runs at `GET /api/updates/runs?realmId=<id>` and follow each run's `detailsUrl` for per-row outcomes. The worker rechecks eligibility and skips records changed since preview. Check QuickBooks for any row marked `NeedsReview` before retrying.

### Bulk update QBO refund receipts, vendor credits, and transfers

Send multipart `realmId`, `entity`, and a CSV or XLSX `file` to `POST /api/updates/preview`. Include `sheetName` when selecting a worksheet. Each upload accepts up to 25 unique QuickBooks IDs of one entity type. Blank cells keep the current value.

| Entity | Columns besides `Id` |
| --- | --- |
| `RefundReceipt` | `PrivateNote`, `CustomerMemo` |
| `VendorCredit` | `PrivateNote` |
| `Transfer` | `PrivateNote` |

Preview blocks processed refunds, voided records, and vendor credits that are applied, linked, or missing details needed for a full update. Transfer notes retain any existing `[Ref …]` import reference. For a vendor credit, the worker reads the full record again, verifies the previewed version, and submits it with the approved note. [Intuit Vendor Credit API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/VendorCredit)

Review the before-and-after values, then send the selected eligible IDs and `"confirmation":"UPDATE"` to `POST /api/updates/{jobId}/confirm` within 15 minutes. The worker skips records that changed since preview. View results at `GET /api/updates/{jobId}` and confirmed run history at `GET /api/updates/runs?realmId=<id>`.

### Schedule bulk updates of QBO records

Use the same CSV or XLSX layout and organization access as immediate bulk updates. Each schedule runs once and takes up to 25 rows of a single entity type. Supported entities are `Invoice`, `Bill`, `SalesReceipt`, `CreditMemo`, `Estimate`, `PurchaseOrder`, `Payment`, `BillPayment`, `RefundReceipt`, `VendorCredit`, `Transfer`, `Customer`, `Vendor`, `Item`, and `Account`. Include `Id` and at least one editable column. Estimates support `PrivateNote`, `CustomerMemo`, and `ExpirationDate`. Refund Receipts support `PrivateNote` and `CustomerMemo`. Purchase Orders, Payments, Bill Payments, Vendor Credits, and Transfers support `PrivateNote`. Transfer notes preserve existing `[Ref …]` import references.

1. Send `POST /api/update-schedules/preview` as multipart form data with `realmId`, `entity`, `file`, and a future `scheduledAt` such as `2027-01-15T09:00:00+07:00`. Include `sheetName` for a workbook with multiple sheets. Review the time, before-and-after values, and any blocked rows.
2. Send `POST /api/update-schedules/{jobId}/confirm` as the same user within 15 minutes and before the scheduled time. Include `realmId`, the selected eligible `ids`, and `"confirmation":"UPDATE"`. The worker uses those previewed values when the job is due.
3. List confirmed runs with `GET /api/update-schedules/runs?realmId=<id>` and open `GET /api/update-schedules/{jobId}` for per-row outcomes. Use `DELETE /api/update-schedules/{jobId}` to cancel before the worker claims the job. Cancelled and expired runs stay in history.

The worker checks access and the QuickBooks record version again at execution. Records that changed after preview are skipped. The worker also skips records that become ineligible before execution, including converted or voided Estimates, voided or processor-linked payment records, processed refunds, applied or linked Vendor Credits, and voided Transfers. A confirmed run expires if the worker cannot claim it within 15 minutes after the scheduled time.

### Bulk update QBO customers, vendors, items, and accounts

Use the QuickBooks `Id` from the corresponding export and at least one update column from the table. Each CSV or XLSX file supports a single entity type, up to 25 rows, and up to 10 MB. A blank cell keeps the current value. Remove other columns before uploading.

| Entity | Update columns |
| --- | --- |
| `Customer` | `PrimaryEmail`, `PhoneNumber` |
| `Vendor` | `PrimaryEmail`, `PhoneNumber` |
| `Item` | `SKU`, `SalesDescription` |
| `Account` | `Description` |

```csv
Id,PrimaryEmail,PhoneNumber
221,billing@example.com,
222,,+1 555-0101
```

1. Send `POST /api/updates/preview` as multipart form data with `realmId`, `entity`, and `file`. Include `sheetName` for a workbook with multiple sheets. Use your bearer token and `X-Organization-Id` as an organization owner or admin with an active trial. Review the before-and-after values and any blocked rows.
2. Within 15 minutes, confirm eligible IDs with `POST /api/updates/{jobId}/confirm` and `{"realmId":"<id>","ids":["221"],"confirmation":"UPDATE"}`.
3. Use `GET /api/updates/runs?realmId=<id>` for confirmed run history and follow any run's `detailsUrl` for individual outcomes.

Customer projects, item categories, and item groups are blocked. The worker rechecks access and record versions before sending the selected fields to QuickBooks. Check any `NeedsReview` outcome in QuickBooks before starting another run.

### Schedule QBO imports

Use an organization owner or admin session with an active trial and a connected QuickBooks company. Include the bearer token and `X-Organization-Id` header. Clients supply files through the API, one pending upload per schedule.

1. Save a mapping with `POST /api/mappings`. Supported entities are `Invoice`, `Bill`, `SalesReceipt`, `CreditMemo`, `Estimate`, `PurchaseOrder`, `Payment`, `BillPayment`, `JournalEntry`, `Deposit`, `RefundReceipt`, `VendorCredit`, `Transfer`, `Customer`, `Vendor`, `Item`, and `Account`. Existing presets without an `entity` field are Invoice presets. Send `US` or `NonUS` for Invoice, Bill, Sales Receipt, Credit Memo, Estimate, Purchase Order, Refund Receipt, and Vendor Credit. Omit `region` or use `Any` for the other entities. Use `GET /api/mappings?realmId=<id>` to find preset IDs.
2. Create a schedule with `POST /api/import-schedules`. Set `name`, `realmId`, `entity`, `presetId`, `frequency`, `timeZoneId`, and a future `nextRunAt` in ISO 8601 format. Frequencies are `OneTime`, `Daily`, `Weekly`, and `Monthly`. The schedule saves the mapping and region from the preset as they were at creation time.
3. Send `PUT /api/import-schedules/{scheduleId}/source` as multipart form data with one `file` and an optional `sheetName`. Specify the worksheet for a workbook with multiple sheets. A new valid upload replaces the pending file. Each occurrence consumes at most one file. For recurring schedules, upload a new file before each occurrence. An occurrence without a file records `NoSource`.
4. Read `GET /api/import-schedules/{scheduleId}/runs` for history and `GET /api/import-schedules/{scheduleId}/runs/{runId}` for validation details and links to the import job and results CSV. History accepts `limit` and returns `nextBefore` for the next page. Use `PATCH /api/import-schedules/{scheduleId}` with `{"active":false}` or `{"active":true}` to pause or resume future runs, and `DELETE /api/import-schedules/{scheduleId}/source` to remove a pending file.

```json
{
  "realmId": "<connected QBO company ID>",
  "name": "Supplier bill spreadsheet",
  "entity": "Bill",
  "region": "US",
  "fields": {
    "RefNumber": "Document",
    "Vendor": "Supplier",
    "TxnDate": "Date",
    "ExpenseAccount": "Ledger",
    "ExpenseAmount": "Amount"
  }
}
```

Each file may contain up to 10 MB. Payment, Bill Payment, Journal Entry, Deposit, and Transfer files allow up to 100 rows. Other transaction files allow up to 5,000 rows and 500 documents. Customer, Vendor, Item, and Account files allow up to 500 rows. Map every populated source column to a supported field. The upload checks the file layout, and the run checks references, amounts, duplicates, and company settings through the existing previews. A validation error on any record stops the entire automatic submission. The worker records individual QuickBooks outcomes for submitted batches. `CompletedWithIssues` means at least one submitted record failed or needs review.

For scheduled Journal Entries and Deposits, map `RefNumber`, `TxnDate`, `AccountId`, and `Amount`. Also map `PostingType` for Journal Entries or `DepositToAccountId` for Deposits. The same balance, account, and duplicate checks apply as in the immediate import.

For scheduled Refund Receipts, Vendor Credits, and Transfers, use the same target columns as the [immediate imports](#import-recorded-refunds-vendor-credits-and-transfers). A mapping's values are the actual headers in your source file. For example, map `PaymentRefNumber` to `Original Payment Reference` if that is the Refund Receipt file's header. Vendor Credit mappings must describe at least one complete expense or item line. Transfer mappings require both account IDs, with one row per transfer.

For a Sales Receipt file, a mapping can use these source headers.

```json
{
  "realmId": "<connected QBO company ID>",
  "name": "Sales receipts",
  "entity": "SalesReceipt",
  "region": "US",
  "fields": {
    "RefNumber": "Receipt",
    "Customer": "Client",
    "TxnDate": "Sale date",
    "LineItem": "Product",
    "LineAmount": "Amount",
    "DepositToAccount": "Bank account"
  }
}
```

For a Credit Memo mapping, use `CreditMemo` and omit `DepositToAccount`. Both document types require a reference, customer, date, item, and either a line amount or quantity and unit price. At run time the worker checks the same QuickBooks company settings, references, taxes, and duplicates as the immediate import. A failed validation appears in run details with the document reference and source row numbers.

For an Estimate mapping, use `Estimate` with `RefNumber`, `Customer`, `TxnDate`, `LineItem`, and `LineAmount` or both `LineQty` and `LineUnitPrice`. Map `ExpirationDate` if the source includes an expiration date.

For a Purchase Order mapping, use `PurchaseOrder` with `RefNumber`, `Vendor`, `TxnDate`, `APAccount`, `LineItem`, and either `LineAmount` or both `LineQty` and `LineUnitPrice`. For example, map the canonical fields on the left to the file's headers on the right.

```json
{
  "realmId": "<connected QBO company ID>",
  "name": "Purchase order spreadsheet",
  "entity": "PurchaseOrder",
  "region": "US",
  "fields": {
    "RefNumber": "Order number",
    "Vendor": "Supplier",
    "TxnDate": "Order date",
    "APAccount": "Payables ledger",
    "LineItem": "Product",
    "LineQty": "Count",
    "LineUnitPrice": "Unit cost"
  }
}
```

A file with any Estimate or Purchase Order preview error records `ValidationFailed` and creates no documents. Valid runs submit automatically at the scheduled time. See the [Estimate and Purchase Order import rules](#import-qbo-estimates-and-purchase-orders) for company settings and accepted fields.

For a Payment schedule, send this mapping to `POST /api/mappings` and use the returned preset ID when creating the schedule. For Bill Payments, use `BillPayment` and map `BillId` and `VendorId` in place of `InvoiceId` and `CustomerId`. Both can map `PrivateNote` when present. Customer Payment schedules can map `CreditMemoId` and `CreditAmount` together to apply an existing customer credit. Bill Payment schedules can also map optional `PayType` to select `Check` or `CreditCard`; omitting it keeps the Check default. Map `VendorCreditId` and `CreditAmount` together to apply an existing credit with either funding type.

```json
{
  "realmId": "<connected QBO company ID>",
  "name": "Received payments spreadsheet",
  "entity": "Payment",
  "fields": {
    "RefNumber": "Receipt number",
    "InvoiceId": "Invoice ID",
    "CustomerId": "Customer ID",
    "AccountId": "Deposit account ID",
    "TxnDate": "Received on",
    "Amount": "Amount received"
  }
}
```

At the scheduled time, QuickBooks references, balances, and account eligibility are checked using the [recorded payment import rules](#import-recorded-qbo-payments-and-bill-payments). A file with any validation error records `ValidationFailed` and creates no payment records. Valid runs submit automatically to record payments already made.

For a Customer file with `Client` and `Inbox` headers, save this region-neutral mapping.

```json
{
  "realmId": "<connected QBO company ID>",
  "name": "Customer spreadsheet",
  "entity": "Customer",
  "fields": { "CompanyName": "Client", "Email": "Inbox" }
}
```

For Customer and Vendor mappings, include a display name, company name, or person name field. An Item mapping requires `Name`, `Type`, and `IncomeAccount`. Inventory rows also need the applicable account references, opening quantity and date, and purchase cost when required. An Account mapping requires `Name` and `AccountType`. Map `AccountNumber` to preserve and validate account numbers. For the four list entities, the results CSV uses `RefNumber` for the record name.

Source files are kept in PostgreSQL until they are replaced, removed, or processed. An occurrence missed during downtime can run when the service returns, but the scheduler skips additional missed occurrences and does not replay a consumed file.

### Configure Sign in with Intuit

Set `INTUIT_SIGNIN_CLIENT_ID`, `INTUIT_SIGNIN_CLIENT_SECRET`, `INTUIT_SIGNIN_REDIRECT_URI`, and `INTUIT_SIGNIN_SUBSCRIPTION_URL` in `.env`. Register the exact HTTPS API callback ending in `/api/auth/intuit/callback` with Intuit. Set the subscription URL to an HTTPS route on your client app, with no query or fragment. For Docker development, put the API behind a local HTTPS reverse proxy to support the browser's secure sign-in cookie. The Accounting callback remains `/oauth/callback`. For host development, use the equivalent `IntuitSignIn__*` environment variables from `compose.yaml`.

Compose defaults `INTUIT_SIGNIN_DISCOVERY_URL` to the Intuit sandbox discovery document. When running the API on the host, set `IntuitSignIn__DiscoveryUrl` explicitly. Use `https://developer.api.intuit.com/.well-known/openid_sandbox_configuration` for sandbox sign-in. Keep the Intuit client secret in your environment.

The client reads the one-time code from the redirect fragment (`#code=...`), removes it from the URL, and posts it to the exchange endpoint within two minutes. The exchange response includes `nextAction` and the user's organization IDs. To renew the API session, post the refreshToken to /api/auth/intuit/refresh. Use a same-site HTTPS client and API for reliable browser cookie handling. Existing organizations keep their original trial periods during migration. New trial activation requires a linked Intuit owner and can be used once per Intuit identity.

To inspect the Compose database in Navicat, connect to host `127.0.0.1`, port `5433`, database `transaction_pro`, user `postgres`, and the exact `POSTGRES_PASSWORD` value from `.env`. The database port is bound to the local machine only. If the PostgreSQL volume was initialized with an older password, keep using that original password or change it inside PostgreSQL; changing `.env` alone does not update an existing database user.

### Run API on the host

Start PostgreSQL, for example:

```powershell
docker run --name transaction-pro-db -e POSTGRES_PASSWORD=local-dev-only -e POSTGRES_DB=transaction_pro -p 5432:5432 -d postgres:16-alpine
```

Set environment variables in your shell. Generate a fresh token encryption key and keep it out of Git.

```powershell
$env:ConnectionStrings__Postgres = 'Host=localhost;Port=5432;Database=transaction_pro;Username=postgres;Password=local-dev-only'
$env:Qbo__ClientId = '<Intuit sandbox client ID>'
$env:Qbo__ClientSecret = '<Intuit sandbox client secret>'
$env:Qbo__RedirectUri = 'http://localhost:5000/oauth/callback'
$env:Qbo__Sandbox = 'true'
$env:Qbo__TokenEncryptionKey = '<base64 of 32 random bytes>'
dotnet run --project src/TransactionPro.Api --urls http://localhost:5000
```

The application applies EF Core migrations on startup. When upgrading to grouped Bill Payments, stop older API and worker instances before starting the new version so all instances use the same bill reservations. The migration carries forward active single-bill reservations and blocks downgrades while grouped reservations are outstanding. Use the same coordinated upgrade for customer Payment Credit Memo imports. The Credit Memo reservation migration blocks downgrades while its reservations are outstanding and expires unsubmitted Credit Memo payment previews during rollback. Persist the token encryption key across restarts; changing it makes stored QBO tokens unreadable. Use HTTPS or a TLS terminating reverse proxy outside local development.

## API workflow

Send Authorization: Bearer <accessToken> and X-Organization-Id for organization work. Sign in with Intuit is the account entry point. The separate QBO company OAuth callback validates its own one-time state.

1. `GET /api/connections/start`: receive `authorizationUrl`, visit it, and authorize a sandbox company. Intuit returns to `/oauth/callback`; then `GET /api/connections` lists connected realm IDs. Only owners and admins can start a connection.
2. `POST /api/imports/preview` as multipart form data: `realmId`, `region` (`US` or `NonUS`), `sheetName` (`Invoices` for a multi-sheet workbook), and `file`. Optional `mappingJson` maps canonical field names to source headers; alternatively provide a saved `presetId`.
3. Inspect `invoices`, their `issues`, and `ignoredHeaders` in the response. The backend groups rows with the same `RefNumber`, checks the selected realm, and stores an immutable snapshot with `jobId` and `previewVersion`. **Columns listed in `ignoredHeaders` are not sent to QBO.**
4. `POST /api/imports/{jobId}/submit` with JSON such as `{"realmId":"123","previewVersion":1,"refNumbers":["INV-1"]}`. Only selected invoices without errors are queued. Repeating the same submit does not create another attempt.
5. `GET /api/imports/{jobId}?realmId=123` reports per-invoice states. `GET /api/imports/{jobId}/results.csv?realmId=123` downloads results.
6. If a write is uncertain, the invoice becomes `NeedsReview`. Check QBO. `POST /api/imports/{jobId}/retry/{refNumber}?realmId=123` requeues it only when a document with that number is not found in QBO.

Mappings can be saved with `POST /api/mappings` (`realmId`, `name`, `region`, `fields`) and listed with `GET /api/mappings?realmId=123`.

### Supported invoice fields

The current QBO create adapter sends `RefNumber`, `Customer`, `TxnDate`, `LineItem`, `LineDesc`, `LineQty`, `LineUnitPrice` or `LineAmount`, US `LineTaxable`, and Non-US `LineTaxCode` and `AmountsInclTax`. Preview reports all other source columns as ignored. The importer does not email invoices, create missing QBO records, or update existing invoices. A file can partially succeed; every selected invoice gets its own result.

## Verification

```powershell
dotnet restore TransactionPro.sln
dotnet build TransactionPro.sln --no-restore
dotnet test TransactionPro.sln --no-restore
dotnet list src/TransactionPro.Infrastructure package --vulnerable --include-transitive
```

Integration tests use PostgreSQL Testcontainers and require Docker. Two local compatibility tests also read the supplied workbooks at their original Downloads paths when those files are present. No live QBO sandbox call runs without developer credentials; the QBO adapter must be smoke tested against a sandbox before production use.

## Scope and safety

Raw uploads are parsed in memory for preview and discarded after the snapshot is saved. The database stores normalized invoice data and result records. Use a private database, restrict its backups, and set an operational retention period for import jobs. The worker uses a conservative one-invoice-per-second delay, and uncertain writes stay in `NeedsReview` until explicitly reconciled. REA is a development research tool for observing authorized product behavior; it is not a runtime dependency.
