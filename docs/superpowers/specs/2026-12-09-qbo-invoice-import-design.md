# QBO invoice import backend design

## Intent

Build the first usable backend for a Transaction Pro inspired QuickBooks Online tool. The first workflow imports invoices from Excel or CSV, using the supplied US and Non-US sample workbooks as format examples. The backend must make a bulk import reviewable before it writes accounting data. REA may help investigate publicly observable product behavior during development; it is a research tool, not part of the deployed backend. All QBO writes go through Intuit's authorized API and the official .NET SDK.

## Goals

- Connect one or more QBO companies through Intuit OAuth 2.0 and select a target company for each import.
- Accept an XLSX worksheet or CSV file with headers, including the two supplied invoice samples. A workbook upload requires an explicit sheet selection when more than one sheet is present.
- Detect known sample headers and permit a user-supplied column-to-field map for other header names. Save and reuse mapping presets scoped to a company and template region.
- Group repeated rows into one invoice by `RefNumber`; preserve input row numbers in preview and results.
- Preview normalized invoices and validate required fields, data types, line totals, references, tax fields, duplicates, and conflicting header values before submission.
- Import approved invoices in the background with per-invoice status, QBO IDs, error details, and a downloadable result file. A retry must not silently create duplicates.
- Cover US and Non-US invoice sample variants, including their distinct tax fields.

## Non-goals for the first release

- Other transaction and list types, exports, bulk deletion, QBO Desktop, payments, or a full graphical clone of Transaction Pro.
- Creating missing customers, items, tax codes, terms, classes, or locations automatically.
- Sending invoices to customers or modifying existing invoices.
- Subscription billing or a multi-organization SaaS admin portal.

## Anti-goals

- A file upload that immediately writes to QBO without an explicit preview and submit step.
- Retrying an uncertain QBO write without first reconciling whether QBO created the invoice.
- Mixing data or credentials across QBO company realms.
- Treating spreadsheet content as commands or executing formulas, macros, links, or scripts.

## Constraints and evidence

- The workspace is currently empty and is not a Git repository. The design can be written here, but committing it requires a repository to exist; repository setup follows design approval.
- The supplied US workbook has 27 sheets and the Non-US workbook has 26. Both have `Invoices`; rows repeat the same `RefNumber` for invoice lines. Their column sets differ, particularly around tax inclusion and tax codes. These are examples, not the only accepted formats.
- Intuit OAuth uses a `realmID` per company and rotated refresh tokens. Store the latest refresh token securely and never return tokens to a client.
- QBO may reject duplicate document numbers and impose API throttles. Each invoice receives an independent result; partial file success is expected.
- Official Intuit .NET SDK targets .NET Standard 2.0. Build an adapter around it so SDK-specific types do not leak into the import domain, and confirm package compatibility during implementation.

## Approaches considered

1. **Invoice-first vertical workflow — chosen.** Implement connection, parse, map, validate, preview, submit, and results for invoices. This gives a usable path sooner and establishes reusable seams for other transaction types.
2. **All sample templates first.** A generic engine for 26–27 entity types would cover more formats, but each entity has different QBO validation, linking, and tax rules. The first reliable import would arrive much later.

The user chose the invoice-first workflow after seeing these tradeoffs.

## User workflow and API behavior

1. An operator connects a sandbox or production QBO company with OAuth and chooses its realm. Local development starts with sandbox. The backend exposes connection state without exposing tokens.
2. The operator uploads XLSX or CSV and chooses a worksheet and region profile (US or Non-US). The backend stores the original file in temporary private storage, applies size/row limits, reads values only, and rejects malformed files. The preview API reports the file's headers and candidate mapping.
3. The operator confirms a mapping. A preset may supply a starting map; every required invoice field must map to one source column or an explicit allowed default. A mapping is versioned with the import job so later preset changes cannot alter a pending job.
4. The backend groups rows by `RefNumber` (within this upload), checks common invoice fields agree across grouped rows, and creates normalized invoice candidates. It looks up referenced customers, items, tax codes, terms, classes, and locations in the selected realm, with clear errors for missing or ambiguous names. It checks the selected region's tax fields against the company configuration. Preview shows counts and per-row/per-invoice errors and warnings.
5. The operator explicitly submits the reviewed, immutable import version. The API returns a job ID. A background worker applies a per-realm rate limit and records an outcome for each invoice. Success records QBO invoice ID and document number. Validation and QBO faults record safe error details and source rows.
6. The operator polls job status and downloads a result CSV. Failed or uncertain invoices can be reviewed and retried. The service checks its own ledger and QBO by document number before retry; ambiguous outcomes require reconciliation rather than an automatic second create.

## Backend structure

- ASP.NET Core API on a current supported .NET release, with OpenAPI contracts and a separate worker process or hosted service. The first deployable shape is one service plus durable database; worker logic is isolated so it can move to a separate process later.
- Modules: `Connections` (OAuth, realm credentials), `Files` (XLSX/CSV parsing), `Mappings` (profiles and presets), `Invoices` (normalization and validation), `Imports` (jobs and ledger), and `Qbo` (SDK adapter).
- A relational database stores realm connections, encrypted token material, mapping presets, upload metadata, normalized job snapshots, per-invoice state, audit events, and QBO IDs. PostgreSQL is the default implementation choice; local development may use a container.
- Uploaded files and result files reside in private storage with retention limits. Raw spreadsheet values and OAuth credentials are excluded from routine logs. Protect the API with authenticated operator access; authorization checks require access to the chosen realm on every job and file request. Initial operator auth may be a simple configurable provider; the public API contract must not depend on one identity vendor.
- Use SDK OAuth support for token exchange/refresh and SDK accounting operations where compatible. All external calls pass through an adapter for consistent timeouts, retries, fault translation, and test fakes.

## Validation and write safety

- Required invoice data: `RefNumber`, `Customer`, `TxnDate`, and at least one valid line item with quantity/rate or amount as applicable to its mapped fields. Confirm exact QBO field requirements against the chosen company settings during implementation.
- Reject blank or conflicting `RefNumber` groups, duplicate groups in a file, invalid dates/currency/decimals, line fields that cannot form a supported QBO invoice line, and unresolved references.
- Flag an existing QBO invoice with the same document number during preview. Recheck immediately before create because the company may change after preview. Do not overwrite it.
- Use a stable per-realm, per-job, per-group operation key in the local ledger. Persist intent before sending. For network timeout or lost response, reconcile by document number and other identifying fields before deciding whether retry is safe. QBO's duplicate document number behavior is a backstop, not the only safety mechanism.
- Retry only transient faults with bounded backoff and per-realm throttling. Treat QBO validation faults as final until input changes. An import job can finish with partial success.
- Preview is a point-in-time check. Submit revalidates realm connection and material references where needed; material changes return an actionable failure rather than applying stale data.

## Acceptance criteria

- With a QBO sandbox connection, the US and Non-US `Invoices` worksheets can be uploaded, mapped, previewed, and submitted independently without changing either source workbook.
- Multiple rows with one `RefNumber` create one QBO invoice with corresponding lines; errors identify the source row and invoice group.
- An invalid customer or item blocks that invoice before write and leaves valid invoices independently actionable.
- Repeating a submit request or retrying after a simulated lost QBO response does not silently create a second invoice.
- A revoked connection, rate limit, tax incompatibility, duplicate number, or partial QBO failure produces a clear job result and does not expose credentials.
- Automated tests cover parser/mapping, grouping, regional tax handling, reference resolution, idempotent submission/reconciliation, and QBO adapter fault translation. A sandbox smoke test is run only when developer credentials are available.

## Left to the builder

- Exact route names, request/response DTO shape, database schema, migration tooling, workbook and CSV libraries, queue implementation, token encryption provider, and deployment packaging.
- Conservative file and row limits, retention periods, and retry settings, documented as configuration.
- The first simple operator authentication mechanism, provided it supports realm-level authorization and can later be replaced.
- The exact invoice fields supported beyond the samples, based on verified QBO API support and sample header inventory.

## References

- [Intuit .NET SDK](https://github.com/intuit/quickbooks-v3-dotnet-sdk)
- [Intuit OAuth 2.0 guide](https://developer.intuit.com/app/developer/qbo/docs/develop/authentication-and-authorization/oauth-2.0)
- [Intuit API limits](https://static.developer.intuit.com/output_html/qbo/docs/learn/limits-and-throttles.html)
- [Rightworks Transaction Pro for QBO](https://www.rightworks.com/products/productivity-software/rightworks-transaction-pro/quickbooks-online/)
- [REA](https://github.com/morluto/rea)
