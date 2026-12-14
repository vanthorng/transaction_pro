# Clean Architecture and Local Docker Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Refactor the invoice importer into clear inward dependencies and make the existing API and PostgreSQL runnable with local Docker Compose.

**Architecture:** Domain owns invoice rules; Application owns workflows and external ports; Infrastructure implements PostgreSQL, file, OAuth, and QBO adapters; API hosts HTTP and the existing worker. Compose runs API and PostgreSQL only.

**Tech Stack:** .NET 10, ASP.NET Core, EF Core/Npgsql, ClosedXML, Intuit Accounting SDK, PostgreSQL 16, Docker Compose.

**Spec:** `docs/superpowers/specs/2026-12-09-clean-architecture-local-docker-design.md`

## Global Constraints

- Preserve existing API routes, response shapes, migrations, database contents, and the single operator model.
- Preserve atomic submit/claim/retry and `NeedsReview` handling; never automatically replay uncertain QBO writes.
- Docker is for local development; API and background worker remain in one process, PostgreSQL in a second container.
- Use .NET 10 SDK and ASP.NET Core runtime images, PostgreSQL 16, container port 8080, host port 5000, and `http://localhost:5000/oauth/callback`.
- Keep `.env` ignored, never commit working credentials, and persist the PostgreSQL volume and QBO token encryption key across restarts.
- Do not add a mediator framework, message broker, distributed scheduler, or generic CRUD repository for architecture style.

## File map

- `src/TransactionPro.Domain/{InvoiceModels,InvoiceRules}.cs`: invoice value types and deterministic grouping/validation, no external packages.
- `src/TransactionPro.Application/{InvoicePreflight,InvoiceMap,PreviewInvoices,ImportWorkflow,ImportPorts,ImportContracts}.cs`: mapping, preflight, preview, submit/retry/run-one, and workflow-specific external contracts.
- `src/TransactionPro.Infrastructure/{TabularReader,ImportDbContext,EfImportStore,QboGateway,IntuitInvoiceFactory}.cs`: parsing, EF persistence, QBO and OAuth adapters; retain migrations here.
- `src/TransactionPro.Api/{Program,ApiRoutes,InvoiceImportWorker}.cs`: HTTP, DI, startup migrations, background hosting only.
- Existing test projects: update references and retain behavior tests; add boundary and Docker smoke checks where useful.
- Root `Dockerfile`, `compose.yaml`, `.dockerignore`, `.env.example`, `README.md`: local stack and documentation.

## Review Focus

1. A duplicate submit under concurrent requests should still create one queued attempt; cover in Task 3 with an explicit concurrent integration test.
2. A worker crash after a possible QBO write should still lead to `NeedsReview`; cover in Task 3 by retaining the expired-working integration test.
3. A workbook with excessive expanded content should be rejected before ClosedXML loads it; cover in Task 2 by retaining the ZIP budget unit test.
4. A missing or malformed token encryption key should fail container startup with a clear error; cover in Task 4's configuration smoke check.
5. A persisted database should survive `docker compose down` and restart without losing migration history; cover in Task 4's Compose smoke check.

---

### Task 1: Extract the dependency-free invoice domain

**Files:** Create `src/TransactionPro.Domain/TransactionPro.Domain.csproj`, `src/TransactionPro.Domain/InvoiceModels.cs`, `src/TransactionPro.Domain/InvoiceRules.cs`; modify solution and project references; remove moved types from `src/TransactionPro.Core/InvoiceModels.cs`; update unit test imports.

**Interfaces:** Produce `InvoiceNormalizer.Normalize(IEnumerable<SourceRow> rows, Region region): IReadOnlyList<InvoiceCandidate>` and existing invoice records/enums in `TransactionPro.Domain`; `SourceRow` is a plain domain input record. No external package reference in Domain.

- [ ] **Step 1: Write an architecture test** asserting Domain has no references to Application, Infrastructure, API, ClosedXML, EF Core, or Intuit SDK; retain `InvoiceWorkflowTests` for behavior.
- [ ] **Step 2: Run the architecture and invoice workflow tests**; expect the new boundary test to fail before extraction.
- [ ] **Step 3: Move the exact invoice models and normalizer to Domain**, update project references and namespaces, and keep all issue codes and grouping behavior unchanged.
- [ ] **Step 4: Run `dotnet build TransactionPro.sln` and `dotnet test tests/TransactionPro.UnitTests`**; expect a clean build and all unit tests green.
- [ ] **Step 5: Commit** `refactor: extract invoice domain`.

### Task 2: Move parsing and preview orchestration behind ports

**Files:** Create `src/TransactionPro.Application/TransactionPro.Application.csproj`, `ImportPorts.cs`, `InvoicePreflight.cs`, `InvoiceMap.cs`, `PreviewInvoices.cs`, `ImportContracts.cs`; move `TabularReader.cs` to Infrastructure and place the pure `InvoiceMap` plus `TabularDocument` contract in Application; modify `src/TransactionPro.Api/ApiRoutes.cs`, project references, and related tests; retire Core project after its last type moves.

**Interfaces:** `ITabularReader.Read(Stream input, string fileName, string? sheetName, int maxRows = 50000): TabularDocument`; `IQboGateway` retains existing methods; `IImportStore` exposes realm authorization, preset lookup, and preview snapshot save operations as application contracts. `PreviewInvoices.ExecuteAsync(...)` returns the existing preview response data (`jobId`, `previewVersion`, `sheetNames`, `headers`, `mapping`, `ignoredHeaders`, `invoices`). Infrastructure implements reader and store using existing limits/schema; API binds multipart input and maps application errors to current HTTP results.

- [ ] **Step 1: Write a preview route test** that verifies unchanged JSON fields, ignored headers, and realm checks, and retain the oversized workbook test.
- [ ] **Step 2: Run focused preview and reader tests**; expect the new boundary or route assertion to fail before the move.
- [ ] **Step 3: Add Application contracts and preview use case**, move parser to Infrastructure, and replace preview route orchestration with the use case without changing file limits, hash, or stored snapshot.
- [ ] **Step 4: Run unit and preview integration tests**; expect the same 19 baseline unit cases and preview behavior to pass.
- [ ] **Step 5: Commit** `refactor: isolate preview application workflow`.

### Task 3: Isolate import workflow and persistence operations

**Files:** Create `src/TransactionPro.Application/ImportWorkflow.cs`; create/extend `src/TransactionPro.Infrastructure/EfImportStore.cs`; modify `ImportService.cs`, `ApiRoutes.cs`, `InvoiceImportWorker.cs`, project references, persistence tests; remove retired Core files/project from solution.

**Interfaces:** `ImportWorkflow.SubmitAsync(...)`, `RetryAsync(...)`, and `RunOneAsync(CancellationToken)` keep current commands and results. Extend `IImportStore` with workflow-level atomic operations for submit, pending claim, outcome save, expired-working reconciliation, retry claim, job/status/result lookup, mapping storage, and connection listing. Expose OAuth begin/complete through an Application-facing `IConnectionService` port implemented by the existing Infrastructure OAuth adapter. Infrastructure owns EF transactions, conditional updates, unique violation handling, migrations, and audit writes. Application owns state transitions and QBO-call decisions, using `IQboGateway` and `IImportStore`; API and hosted worker call Application.

- [ ] **Step 1: Add a true concurrent submit integration test** using separate scopes/contexts and assert exactly one attempt and one submit audit event; keep the expired-working and retry tests.
- [ ] **Step 2: Run focused persistence tests**; expect the new concurrent case to expose any current race or to pass as a baseline, and record which.
- [ ] **Step 3: Move workflow decisions to Application and EF operations to `EfImportStore`**, keeping `NeedsReview`, failed reservation release, idempotent submit, and atomic retry behavior exactly as before; move direct API EF reads/writes behind Application operations.
- [ ] **Step 4: Run full `dotnet build` and explicit unit/integration test projects**; expect all existing plus new tests to pass, with no schema migration generated.
- [ ] **Step 5: Commit** `refactor: isolate import workflow and persistence`.

### Task 4: Add a reproducible local Docker stack

**Files:** Create root `Dockerfile`, `compose.yaml`, `.dockerignore`, `.env.example`; modify `src/TransactionPro.Api/Program.cs`, `ApiRoutes.cs` only as needed for readiness and clear configuration failure; update `README.md` and `.gitignore` if needed.

**Interfaces:** Host `/health` stays available; optional `/health/ready` verifies DB connectivity. Compose services are `db` and `api`; API listens on `8080` in container and `5000` on host. Required local configuration is `OPERATOR_API_KEY`, `QBO_CLIENT_ID`, `QBO_CLIENT_SECRET`, `QBO_TOKEN_ENCRYPTION_KEY`, `POSTGRES_PASSWORD`, and localhost OAuth redirect. Database data uses a named volume.

- [ ] **Step 1: Add a configuration/startup check** for missing or malformed encryption key and missing operator key; verify it fails clearly before accepting requests.
- [ ] **Step 2: Run the focused startup check** and record the failure before container wiring.
- [ ] **Step 3: Add multistage Dockerfile, Compose, ignore rules, example environment and instructions**; wait for `pg_isready`, run as non-root, and preserve the database volume on normal shutdown.
- [ ] **Step 4: With local placeholder sandbox values, run `docker compose config`, `docker compose build`, `docker compose up -d`, query health/readiness, inspect successful migrations, then `docker compose down` and restart without `-v`**; expect data/migration history to remain. Do not make live QBO calls.
- [ ] **Step 5: Run full solution build, explicit unit and integration suites, and package audit**, then commit `feat: add local Docker Compose stack`.

## Final verification

- Confirm dependency edges are inward and Core is retired from the solution.
- Confirm no new EF migration or changed API contract; check Git diff and clean status.
- Report local Docker start command and the remaining live QBO sandbox gate.
