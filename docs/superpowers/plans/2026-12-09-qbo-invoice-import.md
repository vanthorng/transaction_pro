# QBO Invoice Import Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Deliver a .NET backend that previews and safely imports invoices from the supplied US and Non-US Excel templates or a mapped CSV into a selected QBO company.

**Architecture:** One ASP.NET Core API hosts an isolated background worker, with PostgreSQL holding connections, mapping presets, immutable import snapshots, and per-invoice write state. Parsing and invoice normalization are independent of Intuit SDK types; an adapter contains OAuth and QBO calls.

**Tech Stack:** .NET 10 LTS, ASP.NET Core, EF Core with Npgsql, PostgreSQL, official Intuit .NET SDK packages, ClosedXML, CsvHelper, xUnit, Testcontainers for PostgreSQL.

**Spec:** `docs/superpowers/specs/2026-12-09-qbo-invoice-import-design.md`

## Global Constraints

- Support the supplied US and Non-US `Invoices` worksheets as examples; accept other headers through an explicit map.
- Require preview and explicit submit before every QBO write; never execute workbook formulas or macros.
- Scope every connection, job, file, mapping, and QBO operation to a realm and authorized operator.
- Do not create missing QBO references, email invoices, update invoices, or import other entity types in this release.
- Store rotated OAuth refresh tokens encrypted and exclude tokens and raw spreadsheet values from routine logs.
- QBO writes must tolerate partial success, throttling, duplicate document numbers, and uncertain responses without silent duplicate creation.
- Target `net10.0`; the local machine currently has only .NET SDK 9.0.102, so install or locate .NET 10 before build verification. [Microsoft support policy](https://dotnet.microsoft.com/en-us/platform/support/policy) lists .NET 10 LTS as supported.
- The workspace is not a Git repository. Initialize it when execution begins; commit the approved spec and plan with the first deliverable.

## Review Focus

- An XLSX with formulas or malicious-looking cell content remains inert and is parsed only as values; covered in Task 2.
- A duplicate `RefNumber` whose invoice header fields conflict reports both source rows and does not write; covered in Task 3.
- A US workbook pointed at a Non-US company, or vice versa, reports tax incompatibility before submit; covered in Task 4.
- Two simultaneous submits for the same job produce one write intent per invoice; covered in Task 6.
- A lost QBO response followed by retry reconciles by realm and document number, yielding success or manual review without a second create; covered in Task 6.

---

## File map

- `src/TransactionPro.Api/Program.cs`: composition, auth, routes, health, OpenAPI.
- `src/TransactionPro.Api/Connections/*`: OAuth route handlers and realm access.
- `src/TransactionPro.Api/Imports/*`: upload, map, preview, submit, status, result routes.
- `src/TransactionPro.Core/Files/*`: header, worksheet, and CSV value parsing.
- `src/TransactionPro.Core/Mappings/*`: mapping definitions and application.
- `src/TransactionPro.Core/Invoices/*`: row grouping, normalization, validation.
- `src/TransactionPro.Core/Imports/*`: job state transitions and write ledger.
- `src/TransactionPro.Infrastructure/Persistence/*`: EF model, migrations, repositories.
- `src/TransactionPro.Infrastructure/Qbo/*`: Intuit SDK adapter and OAuth token handling.
- `src/TransactionPro.Infrastructure/Storage/*`: private upload/result storage.
- `src/TransactionPro.Api/Worker/*`: durable job polling and per-realm throttling.
- `tests/TransactionPro.UnitTests/*` and `tests/TransactionPro.IntegrationTests/*`: domain, API, persistence, and SDK adapter tests.

### Task 1: Foundation and durable realm model

**Files:** Create `TransactionPro.sln`, `global.json`, `Directory.Packages.props`, `.gitignore`, `src/TransactionPro.Api/TransactionPro.Api.csproj`, `src/TransactionPro.Core/TransactionPro.Core.csproj`, `src/TransactionPro.Infrastructure/TransactionPro.Infrastructure.csproj`, `tests/TransactionPro.UnitTests/TransactionPro.UnitTests.csproj`, `tests/TransactionPro.IntegrationTests/TransactionPro.IntegrationTests.csproj`, `src/TransactionPro.Api/Program.cs`, `src/TransactionPro.Infrastructure/Persistence/ImportDbContext.cs`, `src/TransactionPro.Infrastructure/Persistence/Entities.cs`, migration, `README.md`.

**Interfaces:** Produce `ImportDbContext(DbContextOptions<ImportDbContext>)`, entities `RealmConnection`, `MappingPreset`, `ImportJob`, `InvoiceAttempt`, and `AuditEvent`, all with realm-scoped keys. Later tasks use these names. The API requires an authenticated operator ID and realm membership through `IRealmAccess.AuthorizeAsync(operatorId, realmId, ct)`.

- [ ] Write integration tests `migration_creates_realm_scoped_tables` and `cross_realm_job_lookup_is_denied` using PostgreSQL Testcontainers.
- [ ] Run `dotnet test` and verify the tests fail because the schema and access interface are absent.
- [ ] Initialize Git, scaffold the solution, implement EF model/migration, operator auth seam, realm access checks, configuration, and health endpoint. Include the approved spec and plan in the first commit.
- [ ] Run `dotnet test`; expect these tests to pass and `dotnet build` to pass.
- [ ] Commit `feat: establish invoice import backend foundation`.

### Task 2: Safe file ingestion and mapping

**Files:** Create `src/TransactionPro.Core/Files/TabularReader.cs`, `src/TransactionPro.Core/Files/TabularDocument.cs`, `src/TransactionPro.Core/Mappings/InvoiceMap.cs`, `src/TransactionPro.Core/Mappings/InvoiceMapper.cs`, `src/TransactionPro.Infrastructure/Storage/PrivateFileStore.cs`, `src/TransactionPro.Api/Imports/UploadEndpoints.cs`, `src/TransactionPro.Api/Imports/MappingEndpoints.cs`, `tests/TransactionPro.UnitTests/FilesAndMappingTests.cs`, `tests/TransactionPro.UnitTests/Fixtures/InvoiceWorkbookFactory.cs`.

**Interfaces:** `ITabularReader.ReadAsync(Stream input, string fileName, string? sheetName, CancellationToken ct) -> TabularDocument`; `InvoiceMapper.Map(TabularDocument source, InvoiceMap map) -> IReadOnlyList<MappedInvoiceRow>`. `TabularDocument` carries sheet names, headers, typed displayed values, and original row numbers. `InvoiceMap` is a versioned mapping plus region (`US`/`NonUS`).

- [ ] Write self-contained tests with small generated workbooks using the supplied sheets' exact header sets and representative multiline rows; assert selected sheet, headers, source row numbers, duplicate-header rejection, inert formulas, and mapped renamed-header CSV. Add an opt-in local compatibility test for the two full files at their supplied paths; do not copy full workbooks with unrelated personal fields into the repository.
- [ ] Run `dotnet test --filter FilesAndMappingTests`; expect failure.
- [ ] Implement strict XLSX/CSV value readers, configurable file and row limits, mapping validation, private file storage, upload/list-sheet/map/preset endpoints. Never evaluate formula cells or trust file extensions alone.
- [ ] Run focused tests and `dotnet build`; expect pass.
- [ ] Commit `feat: ingest invoice files and map columns`.

### Task 3: Invoice grouping and normalization

**Files:** Create `src/TransactionPro.Core/Invoices/InvoiceCandidate.cs`, `src/TransactionPro.Core/Invoices/InvoiceNormalizer.cs`, `src/TransactionPro.Core/Invoices/InvoiceIssue.cs`, `tests/TransactionPro.UnitTests/InvoiceNormalizerTests.cs`.

**Interfaces:** `InvoiceNormalizer.Normalize(IReadOnlyList<MappedInvoiceRow> rows) -> IReadOnlyList<InvoiceCandidate>`; each candidate has `RefNumber`, source rows, header fields, lines, and issues. `InvoiceIssue` has severity, code, message, and source row numbers.

- [ ] Write tests for the samples' repeated `RefNumber` creating one multi-line invoice; conflicting customer/date across a group; blank ref number; decimal/date parsing; invalid or missing line values.
- [ ] Run `dotnet test --filter InvoiceNormalizerTests`; expect failure.
- [ ] Implement grouping and normalized immutable candidates with deterministic source order. Reject header conflicts and unrepresentable invoice lines before QBO access.
- [ ] Run focused tests; expect pass.
- [ ] Commit `feat: normalize invoice rows into candidates`.

### Task 4: Realm-aware preflight and preview

**Files:** Create `src/TransactionPro.Core/Invoices/InvoicePreflight.cs`, `src/TransactionPro.Infrastructure/Qbo/IQboGateway.cs`, `src/TransactionPro.Api/Imports/PreviewEndpoints.cs`, `tests/TransactionPro.UnitTests/InvoicePreflightTests.cs`, `tests/TransactionPro.IntegrationTests/PreviewApiTests.cs`.

**Interfaces:** `IQboGateway.GetCompanyProfileAsync`, `ResolveReferencesAsync`, `FindInvoiceByDocNumberAsync`, and `CreateInvoiceAsync` take a realm ID and cancellation token. `InvoicePreflight.CheckAsync(realmId, region, candidates, gateway, ct) -> ImportPreview`; preview stores an immutable map/file fingerprint and normalized candidate snapshot.

- [ ] Write tests for missing/ambiguous customer and item, existing invoice number, invalid tax code, US/Non-US tax mismatch, and realm change after map; verify issues identify invoice and source rows.
- [ ] Run focused tests; expect failure.
- [ ] Implement realm-scoped reference lookup, company region/tax capability checks, duplicate lookup, preview persistence and endpoints; block submission when errors exist for a candidate while allowing valid candidates to be selected.
- [ ] Run focused tests; expect pass.
- [ ] Commit `feat: preview and validate invoices against QBO realm`.

### Task 5: OAuth and official SDK adapter

**Files:** Create `src/TransactionPro.Infrastructure/Qbo/IntuitOAuthClient.cs`, `src/TransactionPro.Infrastructure/Qbo/IntuitQboGateway.cs`, `src/TransactionPro.Infrastructure/Qbo/EncryptedTokenStore.cs`, `src/TransactionPro.Api/Connections/ConnectionEndpoints.cs`, `tests/TransactionPro.IntegrationTests/ConnectionTests.cs`, `tests/TransactionPro.UnitTests/QboAdapterTests.cs`.

**Interfaces:** Implement Task 4's `IQboGateway`; `IConnectionService.BeginAsync(operatorId, ct) -> authorizationUri`; `CompleteAsync(operatorId, state, code, realmId, ct) -> connection`; `GetAccessTokenAsync(realmId, ct) -> token` rotates and persists refresh tokens atomically.

- [ ] Write tests for state validation, realm isolation, encrypted storage, refresh-token rotation, revoked token response, SDK fault translation, and no token leakage in API responses/logs.
- [ ] Run focused tests; expect failure.
- [ ] Implement OAuth start/callback/disconnect and SDK-backed query/create adapter. Pin compatible official SDK packages; keep SDK entity types inside infrastructure. Use sandbox and production configuration separately.
- [ ] Run focused tests and build; expect pass. Run sandbox smoke check only with developer credentials.
- [ ] Commit `feat: connect QBO realms through Intuit SDK`.

### Task 6: Safe submission and background worker

**Files:** Create `src/TransactionPro.Core/Imports/ImportStateMachine.cs`, `src/TransactionPro.Infrastructure/Persistence/ImportJobRepository.cs`, `src/TransactionPro.Api/Imports/SubmitEndpoints.cs`, `src/TransactionPro.Api/Worker/InvoiceImportWorker.cs`, `tests/TransactionPro.UnitTests/ImportStateTests.cs`, `tests/TransactionPro.IntegrationTests/ImportWorkerTests.cs`.

**Interfaces:** `IImportService.SubmitAsync(operatorId, realmId, jobId, selectedRefNumbers, expectedPreviewVersion, ct) -> ImportJobStatus`; worker claims durable `InvoiceAttempt` rows; `ImportJobStatus` includes per-invoice `Pending`, `Succeeded`, `Failed`, or `NeedsReview` and QBO ID when known.

- [ ] Write tests for repeated and simultaneous submit, partial success, validation fault, 429/backoff, revoked connection, timeout after successful QBO create, safe reconciliation, and stale preview version.
- [ ] Run focused tests; expect failure.
- [ ] Implement atomic job/attempt claiming, per-realm rate limit, bounded retries, pre-create duplicate recheck, write intent ledger, uncertain-response reconciliation, status endpoint, and audit events. Do not retry `NeedsReview` automatically.
- [ ] Run focused tests; expect pass.
- [ ] Commit `feat: submit invoices with durable safe retries`.

### Task 7: Results, end-to-end verification, and operator guide

**Files:** Create `src/TransactionPro.Api/Imports/ResultEndpoints.cs`, `src/TransactionPro.Core/Imports/ResultCsvWriter.cs`, `tests/TransactionPro.IntegrationTests/InvoiceImportFlowTests.cs`; update `README.md`, `src/TransactionPro.Api/Program.cs`.

**Interfaces:** `ResultCsvWriter.WriteAsync(ImportJobStatus status, Stream output, ct)` writes invoice ref, source rows, state, QBO ID, and safe error code/message. `GET /imports/{jobId}/results.csv` requires realm access.

- [ ] Write end-to-end tests for both regional workbook fixtures through upload, mapping, preview, submit, and result CSV with a fake QBO gateway; assert no source workbook mutation and no cross-realm result access. Run the opt-in local test against the full supplied files.
- [ ] Run focused tests; expect failure.
- [ ] Implement result export, OpenAPI descriptions, setup instructions, sandbox runbook, configuration/retention notes, and sample requests. Review the entire spec against shipped endpoints.
- [ ] Run `dotnet test` and `dotnet build`; expect pass. If credentials exist, run and record a sandbox smoke test; otherwise state that it was unavailable.
- [ ] Commit `feat: expose invoice import results and document workflow`.

## Final verification

- [ ] Confirm every acceptance criterion in the spec has an automated assertion or documented sandbox evidence.
- [ ] Review the diff for secrets, raw spreadsheet data, and unintended files; run `git status --short` and ensure the working tree is clean.
- [ ] Ask for a fresh whole-branch review according to the chosen execution method, address findings, and report any unverified live QBO behavior.
