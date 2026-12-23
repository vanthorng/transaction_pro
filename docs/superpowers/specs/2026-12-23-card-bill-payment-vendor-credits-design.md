# Vendor-credit applications for credit-card-funded Bill Payments

Status: Approved by user; implementation authorized.

## Intent and scope

Extend the existing Bill Payment CSV/XLSX preview and selected submission to combine PayType=CreditCard with one existing Vendor Credit. Record already-made accounting transactions through the existing job flow. Preserve existing Check, card-only, and customer Payment behavior. No card processing, new endpoints, new dependencies, or database migration is included.

## Approaches

Recommended builder choice: reuse PayType, AccountId, VendorCreditId, and CreditAmount in the existing BillPayment import. Existing source validation, mapping, atomic reservations, guarded writes, and result reporting already support the combined workflow structurally.

Alternative: introduce a separate card-with-credit endpoint or entity. This duplicates validation and risks splitting reservations for the same source bill or credit.

Alternative: change Amount to mean the card portion. This would make Amount inconsistent with existing Check-plus-credit imports and complicate mixed files. Retain Amount as the total applied to the bill.

## Import contract and preview

- Use existing required Bill Payment columns and optional PayType, VendorCreditId, CreditAmount, and PrivateNote. Check remains the default for missing/blank PayType; CreditCard remains case-insensitive.
- CreditCard rows may now supply VendorCreditId and CreditAmount together. Amount is positive and applied to one bill. CreditAmount is positive, has at most two decimal places, and may not exceed Amount or the available credit. Both credit fields may be blank for a card-only payment.
- The recorded funded amount is Amount minus CreditAmount. Equal amounts produce a credit-only application with zero card-funded remainder. AccountId must still identify an active CreditCard account, including for zero-remainder rows. Preserve the existing active Bank account requirement for Check.
- Reuse validation of matching vendor and source A/P account, source versions and balances, credit date on/before TxnDate, duplicate references, one bill per row, each bill/credit once per file, and single-currency/file limits. Do not infer a missing source A/P account for any credit application.
- Add fundedAmount to BillPayment preview rows, showing the recorded remainder for either funding type, including card-only or Check-only rows. Preserve existing Check-plus-credit checkAmount. Omit checkAmount for CreditCard rows so a card-funded amount is not labeled as a check. Customer Payment previews do not gain funding fields.
- Example: Amount=100.00, CreditAmount=25.00, PayType=CreditCard produces creditAmount=25.00 and fundedAmount=75.00. Equal amounts produce fundedAmount=0.00. Preview shows the available credit, source rows, and row issues and performs no QuickBooks write.

## Submit, persistence, and reservations

Use the existing selected-reference submit and preview-version checks. Persist the same prepared payment and credit snapshots; derive the net remainder rather than storing a second authoritative amount. Existing JSON payloads remain valid. Saved BillPayment mapping presets already accept all required fields and must continue to work for scheduled imports.

Recheck currency, active account and required type, bill snapshot, credit snapshot, and duplicate reference before creating a transaction. Continue reserving the bill and credit atomically across both Check and CreditCard submissions. Concurrent attempts targeting either reserved source must fail. Confirmed success or definitive failure releases both reservations; uncertain writes retain both, preserve any returned QuickBooks ID, and require reconciliation.

## QuickBooks request and confirmation

Create PayType=CreditCard with CreditCardPayment.CCAccountRef=AccountId and TotalAmt equal to the net funded amount. Include one positive Bill linked line for Amount and one positive VendorCredit linked line for CreditAmount. Preserve vendor, A/P account, date, reference, and note. Do not include CheckPayment or payment-processing/card-charge data.

Extend existing strict CreditCard confirmation to allow a credit and compare TotalAmt with the net funded amount. Require a returned ID, explicit CreditCard PayType, matching credit-card account/detail, vendor, explicit matching A/P account, reference, date, total, and exact Bill and VendorCredit allocations with no extra or duplicate linked lines. Apply these same strict requirements to zero-remainder card rows. If QuickBooks omits or changes required card details on a zero-dollar response, mark NeedsReview and retain reservations; do not silently adopt the Check-specific zero-dollar exceptions. Preserve existing Check confirmation behavior.

## Scalar samples and documentation

Add an authenticated generated XLSX sample named BillPaymentCreditCardWithVendorCredit under Sample downloads, with partial-credit and credit-only rows using distinct bills and credits. Keep the existing card-only and Check-credit samples. Update their guidance and the Bill Payment preview description to remove the Check-only restriction and explain fundedAmount. README includes copyable CSV, preview/submit instructions, the new sample link, net-amount semantics, and zero-remainder confirmation behavior. OpenAPI documents fundedAmount and the existing binary CSV/XLSX upload and submit request.

## Tests and completion evidence

Use test-first development. Unit tests cover partial and full credit, neutral preview fields, blank/partial/invalid credit fields, excessive amounts, vendor/A/P/date/balance/source validation, funding account type, old payloads, mapping compatibility, SDK JSON net totals and positive links, and response mismatches including zero-dollar omissions. Retain card-only, Check, Check-credit, and customer Payment regression coverage.

CSV and XLSX integration tests exercise preview, invalid selection rejection, selected submission, persisted snapshots, stale bill/credit/account rechecks, definitive failure release, and uncertain writes retaining both sources. Check and CreditCard jobs must contend for the same bill or credit. Extend saved mapping coverage, Scalar sample catalog/workbook content, and OpenAPI assertions. Run targeted suites and the full solution with bounded Docker test parallelism, then obtain an independent review. Report live QuickBooks verification separately; no external posting is authorized by this development task.

## Builder decisions and references

Reuse existing libraries, issue codes, fixtures, and store behavior. Introduce a neutral internal net-funding helper while retaining compatibility for any existing GetCheckAmount callers. The builder chooses exact test organization and internal helper names. No new export, bulk update, or bulk delete behavior is included.

Intuit's BillPayment model supports Check or CreditCard funding and links to Bill and VendorCredit records: https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/billpayment . SDK serialization and local regression tests will verify the request shape; live response normalization remains unverified.

