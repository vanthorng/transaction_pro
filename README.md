# QBO transaction API

An ASP.NET Core 10 API for organizations, team members, QuickBooks Online companies, invoice imports, customer and invoice exports, and scheduled exports. Sign in with Intuit to activate a **30-day trial with one QBO company and unlimited monthly records**. Paid plan selections are stored as pending. Scalar provides the interactive API reference. Invoice imports support the `Invoices` sheet in the supplied US and Non-US examples.

## Prerequisites

- .NET 10 SDK (the repo's `global.json` pins the 10.0.405 feature band; `dotnet` may roll to a newer patch)
- PostgreSQL 16 or later; Docker is sufficient for local development
- An Intuit Developer app with QuickBooks Online Accounting scope, sandbox credentials, and a redirect URI matching `Qbo__RedirectUri`

The .NET 10 SDK installed locally under `.dotnet/` during development is ignored by Git. Install your own SDK or run `./.dotnet/dotnet.exe` if that directory is present.

## Run locally

### Docker Compose (recommended for local development)

Copy `.env.example` to `.env`, fill in all five values, and generate separate API and encryption keys. These commands work in Windows PowerShell 5.1 and PowerShell 7:

```powershell
Copy-Item .env.example .env
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$bytes = New-Object byte[] 32
$rng.GetBytes($bytes)
$apiKey = [BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant()
$rng.GetBytes($bytes)
$tokenKey = [Convert]::ToBase64String($bytes)
$rng.Dispose()
"OPERATOR_API_KEY=$apiKey"
"QBO_TOKEN_ENCRYPTION_KEY=$tokenKey"
```

Copy the two output lines into `.env`. Choose a separate `POSTGRES_PASSWORD`. Configure your Intuit sandbox app's redirect URI as `http://localhost:5000/oauth/callback`. Start the stack and check the API:

```powershell
docker compose up --build -d
Invoke-RestMethod http://localhost:5000/health
```

Leave the stack running while using the interactive page below. When finished, run `docker compose down`; it keeps the named PostgreSQL volume. The API applies migrations on startup and runs the import worker in the same container. `docker compose down -v` deletes local jobs and encrypted QBO tokens. Rebuild after code edits with `docker compose up --build -d`. PostgreSQL is also available on the host at `127.0.0.1:5433` for local database tools. Dummy QBO IDs can start the local API for health checks, but connecting a company and importing require real sandbox credentials.

### Use the interactive API page

Keep the Compose stack running and open `http://localhost:5000/` (or `http://localhost:5000/scalar/v1`). The page is available in Development only and lets you fill forms and send requests without writing a script. Its OpenAPI document is at `/openapi/v1.json`.

1. Open `/api/auth/intuit/start` in a browser with sign-in configured as described below. After Intuit sign-in, redeem the returned code at `POST /api/auth/intuit/exchange` with `{"code":"..."}`. Select **Bearer** in Scalar and enter the returned `accessToken`. Existing password accounts can still sign in at `POST /api/auth/login`.
2. Create an organization using `POST /api/organizations` with `{"name":"My firm"}`. Send its ID as `X-Organization-Id`. Review `GET /api/plans` and activate the free trial with `POST /api/subscriptions/trial`. Use `GET /api/subscriptions` for active, expired, and pending records, and `GET /api/entitlements` for current access and company usage.
3. Run **Start QBO authorization**. Open the returned `authorizationUrl` and approve your sandbox company. Then list connections and copy the `realmId`. The OAuth callback links the company to the selected organization.
4. Preview a CSV or XLSX invoice file. Enter that `realmId`, choose `US` or `NonUS`, select a file, and use `Invoices` as `sheetName` for either supplied multi-sheet workbook. Leave `mappingJson` and `presetId` empty when headers already match.
5. Check every invoice's `issues` and `ignoredHeaders`, then submit selected `refNumbers` with the returned `jobId` and `previewVersion`. Check status and download results. `NeedsReview` requires checking QBO before retrying.
6. For exports, inspect `GET /api/exports/capabilities`, preview with `POST /api/exports/preview`, run `POST /api/exports`, and download `/api/exports/{jobId}/download`. The first exporter supports `Invoice` and `Customer`. Create schedules with `POST /api/schedules` using `OneTime`, `Daily`, `Weekly`, or `Monthly`; view them with `GET /api/schedules` and pause or resume with `PATCH /api/schedules/{id}`.

To add a team member, the owner or admin creates a code with `POST /api/organizations/{id}/invitations` (`email`, `role`). The recipient registers, logs in, and calls `POST /api/invitations/accept` with that single-use code. Grant access to a QBO company with `POST /api/companies/{realmId}/grants` (`userId`). Share the invitation code through a private channel; local development does not send email. `DELETE /api/companies/{realmId}` disconnects a company, erases locally stored QBO tokens, and pauses its schedules. Reconnect through the QBO authorization flow in the same organization. Moving a QBO company to another organization is not yet supported.

The interactive page is an API testing tool. It does not automatically choose invoices or submit them after preview.

### Current capability matrix

| Operation | Supported now |
| --- | --- |
| Import | Invoice CSV/XLSX, US and Non-US, preview and selected submit |
| Export | Invoice and Customer CSV, selected fields; invoice date filter |
| Schedule | One-time, daily, weekly, and monthly exports; pause/resume |
| Company | OAuth connect/reconnect, list, disconnect, member grants |
| Team | Register/login, organization create, single-use invitation codes, remove member, transfer owner |
| Trial | 30 days from activation, one company, unlimited monthly records, status endpoint |
| Paid plans | Essentials, Growth, Premium catalog and monthly or annual pending selections |

Each export has a 50,000-row technical ceiling. Narrow the invoice date range if you reach it. Export artifacts remain downloadable for seven days and export metadata is retained for 90 days. Paid plans have no prices or checkout and do not grant access. Use `PUT /api/subscriptions/selection` with `{"planKey":"growth","interval":"Annual"}` to record interest, or `DELETE /api/subscriptions/selection` to withdraw it.

### Configure Sign in with Intuit

Set `INTUIT_SIGNIN_CLIENT_ID`, `INTUIT_SIGNIN_CLIENT_SECRET`, `INTUIT_SIGNIN_REDIRECT_URI`, and `INTUIT_SIGNIN_SUBSCRIPTION_URL` in `.env`. Register the exact HTTPS API callback ending in `/api/auth/intuit/callback` with Intuit. Set the subscription URL to an HTTPS route on your client app, with no query or fragment. For Docker development, put the API behind a local HTTPS reverse proxy to support the browser's secure sign-in cookie. The Accounting callback remains `/oauth/callback`. For host development, use the equivalent `IntuitSignIn__*` environment variables from `compose.yaml`.

The client reads the one-time code from the redirect fragment (`#code=...`), removes it from the URL, and posts it to the exchange endpoint within two minutes. The exchange response includes `nextAction` and the user's organization IDs. An existing user can call `POST /api/auth/intuit/link` with their bearer token, then navigate to the returned `authorizationUrl` in the same browser. Use a same-site HTTPS client and API for reliable browser cookie handling. Existing organizations keep their original trial periods during migration. New trial activation requires a linked Intuit owner and can be used once per Intuit identity.

To inspect the Compose database in Navicat, connect to host `127.0.0.1`, port `5433`, database `transaction_pro`, user `postgres`, and the exact `POSTGRES_PASSWORD` value from `.env`. The database port is bound to the local machine only. `OPERATOR_API_KEY` is for the HTTP API's `X-Api-Key` header; it is not the database password. If the PostgreSQL volume was initialized with an older password, keep using that original password or change it inside PostgreSQL; changing `.env` alone does not update an existing database user.

### Run API on the host

Start PostgreSQL, for example:

```powershell
docker run --name transaction-pro-db -e POSTGRES_PASSWORD=local-dev-only -e POSTGRES_DB=transaction_pro -p 5432:5432 -d postgres:16-alpine
```

Set environment variables in your shell. Generate fresh random values for the API key and token encryption key. Do not commit either value.

```powershell
$env:ConnectionStrings__Postgres = 'Host=localhost;Port=5432;Database=transaction_pro;Username=postgres;Password=local-dev-only'
$env:Operator__ApiKey = '<random-secret>'
$env:Qbo__ClientId = '<Intuit sandbox client ID>'
$env:Qbo__ClientSecret = '<Intuit sandbox client secret>'
$env:Qbo__RedirectUri = 'http://localhost:5000/oauth/callback'
$env:Qbo__Sandbox = 'true'
$env:Qbo__TokenEncryptionKey = '<base64 of 32 random bytes>'
dotnet run --project src/TransactionPro.Api --urls http://localhost:5000
```

The application applies EF Core migrations on startup. Persist the token encryption key across restarts; changing it makes stored QBO tokens unreadable. Use HTTPS or a TLS terminating reverse proxy outside local development.

## API workflow

New API callers use `Authorization: Bearer <accessToken>` and select an organization with `X-Organization-Id`. The old `X-Api-Key` works only in Development for legacy data migration. To claim existing `admin` data locally, call `POST /api/bootstrap/code` with the operator key and `{"email":"owner@example.com"}`; the owner then registers, logs in, and posts the returned code to `/api/bootstrap/claim`. The code expires after 30 minutes and works once. The claim gives that organization a fresh 30-day trial. The OAuth callback validates a one-time state parameter and needs no API key.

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
