# Class and Location implementation plan

[Design](../specs/2026-12-22-class-location-imports-design.md)

### Task 1. Preview, submit and QuickBooks creation

- [x] Add PostgreSQL integration cases for both CSV and XLSX formats for each entity. Check separate parent branches, row issues, selected submit, late duplicates and a changed parent.
- [x] Add typed preview and worker flow. Use the existing company-scoped queue, renew its claim before creating, and preserve uncertain writes for review.
- [x] Verify SDK serialization for root and child Class and Department requests. Confirm name, parent, and ID before reporting success.

### Task 2. Scalar samples and verification

- [x] Add and test one Scalar workbook per entity and document the routes, fields and reference format.
- [x] Review hierarchy and reservation handling, run the Release solution suite and `git diff --check`.

The Release suite passed 120 unit and 194 integration tests. EF found no pending model changes. Live QuickBooks sandbox verification remains open.
