# Card-funded Bill Payment Vendor Credits Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal:** Apply existing vendor credits to card-funded Bill Payments through CSV/XLSX preview and selected submit, with Scalar samples and tests.

**Architecture:** Reuse the existing BillPayment credit validation, snapshots, mappings, worker rechecks, and atomic bill/credit reservations. Remove the card-credit exclusion, expose a derived fundedAmount, and extend strict SDK confirmation to compare the net funded amount while retaining exact linked allocations.

**Tech Stack:** .NET 10, C#, Intuit SDK, EF Core/PostgreSQL, ClosedXML, xUnit, Testcontainers, Scalar/OpenAPI.

**Spec:** docs/superpowers/specs/2026-12-23-card-bill-payment-vendor-credits-design.md (approved by user).

## Global Constraints

- Check remains the default for missing/blank PayType; CreditCard remains case-insensitive.
- Amount is the total applied to the bill; the recorded funded amount is Amount minus CreditAmount.
- AccountId must still identify an active CreditCard account, including for zero-remainder rows.
- Preserve existing Check-plus-credit checkAmount. Omit checkAmount for CreditCard rows.
- Apply strict CreditCard confirmation to zero-remainder card rows; missing details require NeedsReview and retain reservations.
- No card processing, new endpoints, new dependencies, or database migration is included.

## Review Focus

- Credit-only card rows retain card account validation and strict response confirmation (Tasks 1/2).
- Existing Check-credit previews keep checkAmount while card previews use fundedAmount (Task 1).
- Credit fields supplied partly, duplicated, or above bill/credit balance must remain errors (Tasks 1/2).
- Check/card jobs contend for both bill and vendor-credit reservations; uncertainty retains both (Task 2).
- Older saved payloads and mapping presets must still work without storing a redundant funded amount (Tasks 1/2).

### Task 1: Preview model and SDK confirmation

**Files:** Modify src/TransactionPro.Application/PaymentImport.cs, src/TransactionPro.Infrastructure/IntuitPaymentImportGateway.cs; tests/TransactionPro.UnitTests/CreditCardBillPaymentTests.cs, IntuitPaymentImportTests.cs.

**Interfaces:** Add PreparedPayment.GetFundedAmount(): decimal and retain GetCheckAmount() as a delegating compatibility method. Append nullable PaymentPreviewRow.FundedAmount default null, omitted when null. Existing IPaymentImportGateway and store signatures stay unchanged. BuildRecordedPayment and MatchesBillPayment consume the derived net amount.

- [x] Update existing funding preview tests to expect valid card-credit rows and INVALID_VENDOR_CREDIT for partial fields. Add CSV/XLSX cases for credit-only rows, neutral fields, Check compatibility, source/vendor/A/P/date/amount failures, and mapped/old payload compatibility.
- [x] Extend SDK tests for credit amounts 40 and 100 against Amount=100: TotalAmt is 60 or 0, positive Bill/VendorCredit lines, card funding detail only. Parameterize strict response mutations across card-only, partial-credit, and credit-only payloads; exercise missing/extra/duplicate/changed credit allocations.
- [x] Run `.dotnet/dotnet test tests/TransactionPro.UnitTests --no-restore --filter "FullyQualifiedName~CreditCardBillPaymentTests|FullyQualifiedName~IntuitPaymentImportTests"`; expect new preview and confirmation cases to FAIL.
- [x] Remove CARD_VENDOR_CREDIT_UNSUPPORTED and reuse the existing credit validator. Emit fundedAmount for BillPayment only and checkAmount only for Check-credit rows. Use GetFundedAmount in request totals and strict card confirmation; retain all existing header and exact-allocation checks.
- [x] Run the same targeted unit command, then the unit suite; expect zero failures. Commit scoped source and unit tests.

### Task 2: API workflow, samples, and documentation

**Files:** Modify tests/TransactionPro.IntegrationTests/PaymentImportApiTests.cs, SampleApiTests.cs, ApiDocumentationTests.cs; src/TransactionPro.Application/ImportSamples.cs; src/TransactionPro.Api/PaymentImportRoutes.cs; src/TransactionPro.Infrastructure/ImportSampleWorkbook.cs; tests/TransactionPro.UnitTests/ImportSampleWorkbookTests.cs; README.md.

**Interfaces:** Existing /api/imports/bill-payments preview/submit/status/results routes and BillPayment mapping presets. New authenticated sample /api/samples/imports/BillPaymentCreditCardWithVendorCredit/any. Consume Task 1 fundedAmount and net calculation.

- [x] Parameterize the existing vendor-credit API scenario across Check/CreditCard and CSV/XLSX. Assert partial/full credit totals, selected-only submission and invalid-selection rejection, persisted snapshots, source rechecks, and results CSV. Exercise stale bill/credit/account, definitive rejection release, and uncertainty retention. Submit competing opposite-funding jobs for the same bill or credit before/after uncertainty. Verify reservations clear for successful, stale, and rejected rows.
- [x] Extend the existing saved mapping scenario with VendorCreditId/CreditAmount for card-funded BillPayment. Preserve customer Payment and card-only coverage.
- [x] Add catalog/workbook assertions for the new sample (partial/full rows, CreditCard, distinct source IDs, mapped schema), and OpenAPI assertions for fundedAmount and updated guidance without the Check-only restriction.
- [x] Run targeted payment/sample/documentation integration tests; expect missing sample and guidance assertions to FAIL.
- [x] Add the new generated XLSX sample and update existing sample guidance, preview route description, and README CSV/submit examples. Bound worksheet titles to 31 characters while preserving full filenames; cover 31/32/35-character boundaries with a failing-then-passing unit test. Explain neutral net funding and strict zero-remainder confirmation. Leave historical approved design docs unchanged.
- [x] Run `.dotnet/dotnet test tests/TransactionPro.IntegrationTests --no-restore --filter "FullyQualifiedName~PaymentImportApiTests|FullyQualifiedName~SampleApiTests|FullyQualifiedName~ApiDocumentationTests"`; expect zero failures. Commit scoped source/docs/tests.

## Final verification

- [x] Build and run the solution suite with bounded Docker parallelism; save logs under this plan's .superpowers workspace and require zero failures.
- [x] Obtain a fresh read-only review against base 54251cc, resolve significant findings with regression tests, and run git diff --check.
- [x] Record verification evidence, complete plan checkboxes, commit documentation, and leave the existing feature branch ready for the user.

## Execution record

The user approved the design and explicitly requested planning plus implementation. Execute natively in the existing feature checkout with PowerShell bookkeeping; no additional approval pause. Ledger: .superpowers/sdd/2026-12-23-card-bill-payment-vendor-credits/progress.md. No live QuickBooks posting is authorized.

## Verification results

- Final solution build: zero warnings and errors.
- Full unit suite: 170/170 passed. Targeted PostgreSQL payment, Scalar sample, and OpenAPI integration suite: 14/14 passed.
- Final whole-solution suite: 368/368 passed (170 unit + 198 integration), zero failures. Command: `.dotnet/dotnet test TransactionPro.sln --no-build --settings .superpowers/sdd/2026-12-23-card-bill-payment-vendor-credits/suite.runsettings --verbosity normal`, after building all projects. Runsettings capped xUnit parallel threads at four; process-local application logging was set to Warning. Final log: `.superpowers/card-vendor-credit-full-final.log`.
- Fresh independent review found no Critical, Important, or Minor issues. Sample integration testing additionally exposed Excel's worksheet-title limit; 32/35-character regression cases failed before the title-only fix and passed afterward. Full filenames, routes, and content remain intact.
- `git diff --check` passed. Native execution used the existing feature checkout. No live QuickBooks posting was performed; unexpected service response normalization follows strict NeedsReview handling and retains both source reservations.
