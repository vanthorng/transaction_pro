# Credit-card-funded Bill Payments Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal:** Record credit-card-funded Bill Payments through CSV/XLSX preview and selected submission, with Scalar samples and regression tests.

**Architecture:** Extend the existing BillPayment import with optional PayType, defaulting to Check. Persist the funding type in JSON payloads, validate accounts in preview and worker execution, and build/confirm the matching Intuit SDK funding detail while reusing existing bill reservations.

**Tech Stack:** .NET 10, C#, Intuit SDK, EF Core/PostgreSQL, ClosedXML, xUnit, WebApplicationFactory and Testcontainers.

**Spec:** docs/superpowers/specs/2026-12-23-credit-card-bill-payments-design.md (approved by user).

## Global Constraints

- Missing or blank means Check. Accept Check and CreditCard case-insensitively and return canonical names.
- Customer Payment imports continue using their existing schema; they do not accept PayType.
- For this release, reject CreditCard rows containing either vendor-credit field with a clear row issue.
- No new database table or migration is expected because prepared payloads are JSON.
- Use existing libraries, authorization, single-currency, row limits, reservations, and uncertain-write behavior.

## Review Focus

- Old JSON payloads without PayType must deserialize as Check (Task 1).
- Two funding types using the same AccountId must have independent eligibility cache entries (Task 1).
- Explicit unknown or numeric funding types must be row errors, never silently default (Task 1).
- A card response with Check details, omitted PayType/date, or incorrect allocation must require review (Task 2).
- A card payment and Check payment for one bill must contend across preview jobs, including after uncertainty (Task 3).

### Task 1: Import contract, validation, and worker account checks

**Files:** Modify src/TransactionPro.Application/PaymentImport.cs, src/TransactionPro.Application/ImportWorkflow.cs, src/TransactionPro.Infrastructure/IntuitPaymentImportGateway.cs, tests/TransactionPro.IntegrationTests/PaymentImportApiTests.cs. Create tests/TransactionPro.UnitTests/CreditCardBillPaymentTests.cs.

**Interfaces:** Add BillPaymentPayType { Check, CreditCard }; optional trailing PreparedPayment.PayType default Check; optional PaymentPreviewRow.PayType string; extend IPaymentImportGateway.IsPaymentAccountEligibleAsync with BillPaymentPayType payType before CancellationToken. Gateway, preview, worker, and fakes consume the same signature.

- [x] Write tests for defaults, case-insensitive parsing, invalid type, bank/card mismatch and inactive account, mixed-cache keys, card/vendor-credit rejection, Payment schema rejection, and BillPayment mapping acceptance. Use real TabularReader with CSV and XLSX, a captured preview store, and an account-type fake.
- [x] Run `.dotnet/dotnet test tests/TransactionPro.UnitTests --filter FullyQualifiedName~CreditCardBillPaymentTests`; expect failures before implementation.
- [x] Implement the contract and validation: append defaulted enum member with string JSON representation; expose canonical PayType only on BillPayment preview rows; cache by (AccountId, PayType); pass type into gateway from both preview and worker. Keep mapping support derived from MappingSchema.
- [x] Update gateway eligibility to require Bank for Check and CreditCard for CreditCard, retaining customer Payment bank/UndepositedFunds rules. Update existing gateway fakes.
- [x] Run new unit tests and existing payment tests; expect all passing. Commit scoped implementation and tests.

### Task 2: SDK request and confirmation

**Files:** Modify src/TransactionPro.Infrastructure/IntuitPaymentImportGateway.cs, tests/TransactionPro.UnitTests/IntuitPaymentImportTests.cs.

**Interfaces:** BuildRecordedPayment(PaymentImportEntity, PreparedPayment) returns Transaction; MatchesBillPayment(BillPayment, PreparedPayment) returns bool. Consume Task 1 PayType.

- [x] Add serialization test asserting PayType=CreditCard, CreditCardPayment.CCAccountRef, requested header fields, and exact Bill link; assert no CheckPayment or processing information. Add response mutation tests for wrong or missing type, account, funding detail, date, vendor, A/P, total, reference and allocation. Preserve Check and vendor-credit tests.
- [x] Run `.dotnet/dotnet test tests/TransactionPro.UnitTests --filter FullyQualifiedName~IntuitPaymentImportTests`; expect card assertions to fail.
- [x] Build matching SDK funding detail; enforce card header/date/account confirmation without applying zero-dollar Check exceptions. Reuse MatchesPaymentAllocations and existing QboUnconfirmedCreateException flow.
- [x] Run SDK and new import unit tests; expect all passing. Commit scoped SDK changes.

### Task 3: API workflow, Scalar samples, and documentation

**Files:** Modify tests/TransactionPro.IntegrationTests/PaymentImportApiTests.cs, SampleApiTests.cs, ApiDocumentationTests.cs; src/TransactionPro.Application/ImportSamples.cs; src/TransactionPro.Api/PaymentImportRoutes.cs, ApiDocumentation.cs; README.md.

**Interfaces:** Existing POST /api/imports/bill-payments/preview and /{jobId}/submit; GET /api/samples/imports/BillPaymentCreditCard/any; PaymentUploadForm multipart upload and PaymentImportPreview response.

- [x] Add CSV/XLSX integration coverage for card preview, selected-only submit, invalid selection, stale account/bill prevention, Check/card reservation conflict, uncertain write retention, persisted PayType and results CSV. Extend saved mapping integration coverage with PayType for BillPayment.
- [x] Add catalog/download assertions for BillPaymentCreditCard XLSX content; add OpenAPI assertions for binary PaymentUploadForm and card funding documentation and preview/submit schemas.
- [x] Run payment/sample/documentation integration tests; expect new sample/docs assertions and card behavior tests to fail where not implemented.
- [x] Add sample, route descriptions and binary upload schema fix. Document copyable CSV and existing preview/submit flow with account requirements and vendor-credit restriction in README.
- [x] Run `.dotnet/dotnet test tests/TransactionPro.IntegrationTests --filter "FullyQualifiedName~PaymentImportApiTests|FullyQualifiedName~SampleApiTests|FullyQualifiedName~ApiDocumentationTests"`; expect all passing. Commit scoped API/docs/tests.

## Final verification

- [x] Run `.dotnet/dotnet test TransactionPro.sln` with output saved under .superpowers; require zero failures.
- [x] Run git diff --check, review the full feature diff in a fresh reviewer context, resolve significant findings with regression tests, and record final results.

## Execution record

The user explicitly approved the design and requested planning plus implementation in this turn. Execute natively in the existing feature checkout; do not introduce another approval pause. Track task progress in .superpowers/sdd/2026-12-23-credit-card-bill-payments/progress.md.

## Verification results

- Fresh unit suite: 141 passed; targeted PostgreSQL payment/sample/Scalar suite: 12 passed.
- Full solution: 337 passed (141 unit + 196 integration), zero failures. Command: `.dotnet/dotnet test TransactionPro.sln --no-build --settings .superpowers/card-suite.runsettings --verbosity normal`; unit tests were also rebuilt and rerun after final application changes. Test parallelism was capped at four integration collections.
- Fresh independent review: no Critical, Important, or Minor findings. `git diff --check` passed.
- Work was executed in the existing feature checkout. Live QuickBooks posting was not exercised; SDK serialization and fake-gateway API tests cover the local behavior. Unexpected service confirmation details retain the bill reservation for reconciliation.
