# Expenses and Credit Card Credits implementation plan

**Goal:** Ship CSV/XLSX preview and selected submission, CSV export, and Scalar samples for both recorded transaction types.

**Spec:** [Expenses and Credit Card Credits](../specs/2026-12-19-expenses-card-credits-design.md)

**Constraints:** Reuse the ledger worker and persisted snapshots. Preserve existing import payloads and tenant checks. Use Purchase direction explicitly, revalidate before writes, and keep the existing NeedsReview behavior for uncertain results.

### Task 1. Import and confirmation

- [x] Extend the immediate import integration test for both routes and file formats. Assert valid, invalid, unselected and late-duplicate handling, and repeated submission.
- [x] Wire Expense and CreditCardCredit through ledger routes, workflow, EF reservations, and results. Add payment and optional vendor details to the snapshot. Validate grouped input and active accounts before preview and submit.
- [x] Build Purchase requests with the correct credit flag and test charges and credits through SDK serialization and confirmation. Verify the focused integration and unit tests.

### Task 2. CSV export and Scalar samples

- [x] Test that export defaults and date filters are available, mapping preserves direction and funding account, and both templates expose importable columns.
- [x] Add export specs and mappings for Purchase. Partition the date-filtered Purchase rows by the credit flag using the existing bounded pagination. Add the XLSX templates, CSV examples, and plan catalog entries.
- [x] Document the routes and formats in the README. Run focused tests, then the Release solution suite and `git diff --check`.

## Review focus

Check account/type mismatches, shared Purchase direction, incomplete or ambiguous create responses, result CSV source rows, and typed export partitioning. Confirm both transaction directions with a sandbox before production use.
