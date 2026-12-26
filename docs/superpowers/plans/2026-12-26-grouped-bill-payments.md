# Grouped Bill Payments Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans to implement this plan task by task.

**Goal** — Import multiple bill allocations and optional vendor credits as one recorded Bill Payment per reference.

**Architecture** — Extend the shared payment preview and prepared payment payload. Protect every source through the existing guarded write workflow and realm-scoped reservation tables.

**Tech stack** — .NET 10, EF Core, PostgreSQL, Intuit SDK, ClosedXML, Scalar, and xUnit.

**Spec** — [Grouped Bill Payments design](../specs/2026-12-26-grouped-bill-payments-design.md)

## Global constraints

Keep the existing endpoints, mappings, file limits, single-currency requirement, and support for saved single-bill previews. Use the existing Check and CreditCard confirmation rules.

## Review focus

Cover funding header conflicts, cross-A/P groups, stale continuation rows, overlapping reservations after an uncertain write, and incorrect returned bill or credit amounts.

## Tasks

- [x] Add CSV and XLSX tests in `CreditCardBillPaymentTests.cs`. A group with 60 and 40 applied and 15 and 10 credited must report a 100 total and a 75 funded amount. Add invalid continuation coverage. Run the tests before extending `PaymentImport.cs`.
- [x] Build and confirm SDK requests from the prepared bills and credits in `IntuitPaymentImportGateway.cs`. Verify both pay types, multiple links, and failure on a changed allocation in the preview-to-SDK tests.
- [x] Add selected-submit coverage in `PaymentImportApiTests.cs`. Verify another job cannot take a continuation bill or credit, that stale continuation sources prevent creation, and that definitive outcomes release all reservations. Update `ImportWorkflow.cs`, `EfImportStore.cs`, and `ImportDbContext.cs`. Add a migration that backfills existing active reservations.
- [x] Register `BillPaymentGrouped` in `ImportSamples.cs`, describe the input and response in `PaymentImportRoutes.cs` and README, and verify the sample and public route contract.
- [x] Run the focused payment and sample suites, the full solution with bounded integration-test parallelism, and inspect the final diff.

## Verification

The full solution run passed 177 unit tests and 199 integration tests. After adding the downgrade guard and zero-funding SDK cases, the focused run passed all 16 integration tests, and the final unit run passed all 179 tests. EF Core reported no pending model changes. Live QuickBooks posting remains unverified.
