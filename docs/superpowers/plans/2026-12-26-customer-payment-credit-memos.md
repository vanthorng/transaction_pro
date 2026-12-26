# Grouped Payments with Credit Memos Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans to implement this plan task by task.

**Goal** — Apply existing customer credits across grouped invoices using the normal Payment preview and submit routes.

**Architecture** — Extend the prepared allocation with a typed Credit Memo snapshot. Reuse invoice reservations, add realm-scoped Credit Memo reservations, and create one Payment with exact linked lines.

**Tech stack** — .NET, EF Core, PostgreSQL, Intuit SDK, ClosedXML, Scalar, and xUnit.

**Spec** — [Grouped Payments with Credit Memos design](../specs/2026-12-26-customer-payment-credit-memos-design.md)

## Tasks

- [x] Add failing grouped CSV tests for partial and fully credited invoices. Update `PaymentImport.cs` for CreditMemoId/CreditAmount, source validation, optional deposit account at zero cash, and receivedAmount.
- [x] Verify the SDK payload has separate positive links and net TotalAmt at 75 and 0. Update `IntuitPaymentImportGateway.cs` and `ImportWorkflow.cs` to read available credit, revalidate, and confirm the returned payment.
- [x] Extend `EfImportStore.cs` and `ImportDbContext.cs` for atomic Credit Memo reservations, guarded worker handling, and an EF migration. Exercise CSV/XLSX preview and submit, stale sources, cross-job conflicts, definitive failure, and uncertain writes with real PostgreSQL.
- [x] Add the `PaymentWithCreditMemo` Scalar workbook, API field documentation and README example. Verify the sample catalog and OpenAPI.
- [x] Run unit and focused integration suites, run the full solution, confirm EF model alignment, and review the final diff.

## Verification

The initial solution run passed 190 unit tests and 201 integration tests. It exposed an SDK status check that rejected Credit Memos with omitted status and an XLSX fixture that overwrote its customer ID with a date. Both passed in the final reruns. The final unit suite passed all 191 tests. The six focused integration tests passed for CSV and XLSX submission, interrupted-write recovery, downgrades, the Scalar workbook, and OpenAPI. EF Core reported no pending model changes. Live QuickBooks posting remains unverified.
