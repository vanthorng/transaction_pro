# Class and Location imports

Import Class and Location from CSV or XLSX using one row per new record. Require `Name` and accept an optional `ParentId` referencing an active Class or Location of the same type in the destination company. A blank parent creates a top-level record. Use separate imports when a parent must be created first. The Location route writes QuickBooks `Department` records.

Preview shows the qualified name, row issues, and the reference used for selection. For top-level records use the name as the reference. For children use `ParentId:Name`. Check names case-insensitively within their parent and distinguish identical child names in different branches. Treat an existing inactive name in the same branch as a duplicate. Verify the parent and check for duplicates again before creating. Reserve the stable reference per company and entity using the existing queue. Retain the reference on an uncertain result and preserve the returned QuickBooks ID when present.

Use the standard selected submit, job status and results CSV. Include a Scalar workbook per entity with a top-level and child example. Existing Class and Department exports provide IDs for destination company parents.

[Intuit classification guide](https://static.developer.intuit.com/output_html/qbo/docs/workflows/categorize-income-and-expenses.html) · [Department API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/Department)
