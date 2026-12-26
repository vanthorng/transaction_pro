# Credit-card-funded Bill Payments

Status: Approved by user; implementation authorized.

## Intent

Extend Bill Payment imports to record payments already made using an existing QuickBooks credit-card account. Users upload CSV or XLSX, review row validation and funding details, and submit selected eligible payments through the existing job flow. This records accounting transactions; it does not collect card details or initiate a charge.

## Approaches

Recommended builder choice: extend the existing Bill Payment schema with an optional PayType column and keep AccountId as the funding-account ID. This reuses preview, submit, scheduling mappings, duplicate detection, and bill reservations while preserving existing files.

Alternative: introduce separate card-specific routes and models. This makes the distinction explicit but duplicates the existing workflow and requires clients to split mixed files.

Alternative: infer funding from AccountId. This avoids a new column but hides the intended payment type and makes a wrong account selection harder to detect. Prefer explicit PayType with account-type validation.

## Import contract and preview

- Existing required columns remain RefNumber, BillId, VendorId, AccountId, TxnDate, and Amount. PrivateNote remains optional.
- Add optional PayType for BillPayment only. Missing or blank means Check. Accept Check and CreditCard case-insensitively and return canonical names. Any other value is a row issue.
- AccountId must identify an active Bank account for Check or active CreditCard account for CreditCard. Do not infer a different payment type from the selected account. Cache eligibility by payment type and account ID so mixed files cannot reuse the wrong result.
- Each payment still applies one positive Amount to one open bill; preserve current date, reference, vendor, bill balance, A/P account, duplicate target, single-currency, and file-size/row limits.
- Existing VendorCreditId/CreditAmount behavior remains available for Check. For this release, reject CreditCard rows containing either vendor-credit field with a clear row issue. Combining vendor credits with card funding is outside this increment.
- Preview exposes the effective PayType for BillPayment together with existing account, amount, target, source rows, and issues. Invalid rows cannot be submitted.
- Customer Payment imports continue using their existing schema; they do not accept PayType.

## Persistence and submission

Persist the effective funding type in PreparedPayment using an optional/defaulted member so old saved payloads deserialize as Check. Preview creation and worker execution must use the same account eligibility rules. Saved mapping schemas accept PayType only for BillPayment so scheduled imports behave consistently.

Use the existing company-scoped reference and bill reservations, selected-reference submission, preview version checks, subscription and authorization rules, and guarded worker write. A Check and a CreditCard payment targeting the same bill must contend for the same reservation. No new database table or migration is expected because prepared payloads are JSON.

Before writing, recheck company currency, the selected account and its required type, unchanged bill snapshot, and duplicate reference. Ineligible or changed data prevents the create. Definitive failures release reservations under the existing rules; uncertain outcomes retain them for reconciliation.

## QuickBooks request and confirmation

Build credit-card-funded BillPayment records with PayType=CreditCard and BillPaymentCreditCard.CCAccountRef=AccountId, the requested vendor, A/P account, date, reference, total, and one positive linked Bill allocation. Omit CheckPayment and card-processing data. Preserve current Check serialization and vendor-credit behavior.

For CreditCard results, require an ID, explicit CreditCard PayType, the correct credit-card funding detail and account, vendor, A/P account, reference, date, total, and exact bill allocation. A missing or mismatched confirmation follows the existing uncertain-write path and retains the bill reservation. Do not loosen the card requirements to accommodate the existing zero-dollar Check exceptions.

## Scalar, samples, and documentation

Update the Bill Payment preview description with the PayType default, required account types, and first-release vendor-credit restriction. Add a dedicated BillPaymentCreditCard generated XLSX import sample and catalog guidance, linked from the documentation. Include a copyable CSV example and preview/submit instructions in README. Retain the existing Check and vendor-credit samples. Verify that Scalar exposes a binary upload control for PaymentUploadForm and the expected preview and submit schemas.

## Tests and completion evidence

Use test-first implementation for behavior changes. Cover CSV and XLSX preview and selected submission; omitted/blank/explicit Check compatibility; valid CreditCard funding; invalid funding types and mismatched/inactive accounts; mixed payment types sharing an account ID; vendor-credit restriction; mapping compatibility; saved payload defaults; submit-time account/bill changes; reservation contention across funding types; and uncertain response handling.

Unit tests verify SDK JSON contains PayType=CreditCard and CreditCardPayment.CCAccountRef with no CheckPayment or processing data, and reject incomplete or mismatched response confirmations. Integration tests exercise the existing preview/submit/results pipeline and the authenticated sample catalog/download plus OpenAPI metadata. Run the relevant payment, scheduling, sample, and documentation tests, then the solution suite if the environment supports it. Report test results and any unavailable live QuickBooks verification accurately.

## Builder decisions

Reuse existing libraries, naming conventions, issue handling, and test fixtures. The builder chooses the internal funding-type representation and precise issue codes, updates gateway fakes together with their contract, and verifies the pinned Intuit SDK serialization with tests. No frontend, bulk delete/update expansion, new export behavior, card charge processing, or support for card-plus-vendor-credit applications is included.

