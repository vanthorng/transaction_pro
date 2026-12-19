# Grouped customer payments implementation plan

**Spec:** [Customer payments across multiple invoices](../specs/2026-12-19-grouped-customer-payments-design.md)

**Goal:** Upload CSV/XLSX allocations, preview them as one recorded Payment per RefNumber, and submit selected groups using the current API.

### Task 1. Preview and QuickBooks write

- [x] Add CSV and XLSX integration cases for one multi-invoice payment, mismatched shared fields, stale invoice state, and row-specific failures.
- [x] Add stored and public allocation records. Preserve legacy single-invoice snapshots and Bill Payment behavior. Group case-insensitively, validate all invoice/customer/balance combinations, and calculate the total.
- [x] Build and confirm one QuickBooks Payment with one linked line per invoice. Assert the exact SDK payload and reject a changed allocation or total.

### Task 2. Reserve invoice targets

- [x] Test that a second job using any invoice from a working grouped payment is blocked and can submit after the first payment finishes and the invoice is previewed again.
- [x] Add unique realm/invoice reservations and an additive migration with a backfill for active legacy Payment attempts. Acquire all selected targets atomically. Keep existing Bill Payment and catalog reservations.
- [x] Run targeted tests and verify EF reports no pending model changes.

### Task 3. Scalar and final verification

- [x] Update the Payment sample and API/README descriptions. Test the Scalar attachment has two rows under one reference.
- [x] Review grouped JSON backward compatibility, reservation lifecycle, stale and uncertain responses, and existing scheduled mapping. Run the Release suite and git diff check.
