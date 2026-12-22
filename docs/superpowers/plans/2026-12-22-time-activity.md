# Time Activity implementation plan

[Design](../specs/2026-12-22-time-activity-design.md)

### Task 1. Import and worker

- [x] Add CSV and XLSX API coverage for row validation, employee and vendor writes, selected submission, and reference conflicts. Add SDK tests for the request and returned confirmation.
- [x] Add a typed activity snapshot and preview, wire the existing queue and status/results, and revalidate the active worker before a non-billable QuickBooks write. Verify focused tests and uncertain-write retention.

### Task 2. Date-filtered export and samples

- [x] Add a date-range export API test and SDK mapping tests. Register the TimeActivity fields and map the bounded QuickBooks query through the common CSV export path.
- [x] Add Scalar samples and README instructions. Run focused tests, then the Release suite and `git diff --check`.

The final Release suite passed 116 unit and 190 integration tests. EF reported no pending model changes. Live QuickBooks sandbox verification remains open.

## Review focus

Verify that employee and vendor IDs with the same value stay distinct, minute-only durations round-trip, rejected rows never write, uncertain writes retain their reference, and range boundaries use the existing inclusive date filter.
