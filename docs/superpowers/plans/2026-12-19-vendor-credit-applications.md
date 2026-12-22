# Vendor credit applications implementation plan

[Design](../specs/2026-12-19-vendor-credit-applications-design.md)

- [x] Add CSV/XLSX tests for credit-only and credit-plus-check preview and submit, stale credit, and competing credit reservations.
- [x] Extend payment snapshot, validation, worker and QuickBooks request/confirmation. Preserve existing payment files and snapshots.
- [x] Add an EF reservation for each selected credit, verify the migration, and protect bills and credits when the write outcome is uncertain.
- [x] Add Scalar sample and usage docs. Review the API contract and run focused and Release tests.

The final Release suite passed 112 unit tests and 187 integration tests. EF reported no pending model changes. Live QuickBooks sandbox verification remains open.
