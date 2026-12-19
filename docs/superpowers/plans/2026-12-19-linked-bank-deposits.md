# Linked bank deposits implementation plan

**Spec:** [Linked bank deposits](../specs/2026-12-19-linked-bank-deposits-design.md)

**Constraints:** Reuse Deposit routes and ledger worker. Use the QuickBooks source record's full amount and a single-currency realm. Protect source identity across selected jobs without changing direct-deposit payloads or mapping. No live writes without a configured sandbox workflow.

### Task 1. Linked file preview and eligibility

- [x] Add CSV and XLSX integration coverage using two linked transaction types under one reference. Assert eligibility issues, grouping, and row-specific validation.
- [x] Add the linked file schema and typed source link on each ledger line. Reject repeated sources across the file and apply the same QuickBooks eligibility checks at preview and immediately before create.
- [x] Verify linked and direct Deposit integration tests.

### Task 2. Creation and source reservations

- [x] Test QuickBooks SDK linked lines and returned link confirmation. Test competing submissions and failure release with PostgreSQL.
- [x] Build one QBO Deposit with a LinkedTxn line for each source. Confirm exact identities and amounts from the returned deposit.
- [x] Add a unique reservation for realm, link type, and source ID, tied to the attempt. Queue it in the submit transaction and release after a definitive failure. Generate the additive EF migration.
- [x] Run focused tests and verify the migration is current.

### Task 3. Scalar samples and verification

- [x] Add and download a LinkedDeposit XLSX template with Payment and SalesReceipt rows, and document the columns and flow.
- [x] Verify the full Release suite and `git diff --check`. Review SDK payload shape, cross-job reservation lifecycle, external deposit checks, and existing direct-deposit interoperability.
