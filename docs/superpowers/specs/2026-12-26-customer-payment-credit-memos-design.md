# Grouped Payments with Credit Memo applications

Add customer Credit Memo applications to the existing grouped Payment CSV/XLSX preview and selected submission. Rows share a case-insensitive RefNumber and inherit existing customer, date, note and deposit account fields. Each row allocates a positive Amount to an open invoice and may specify one distinct CreditMemoId with a positive CreditAmount up to that Amount. Each invoice and credit appears once per file. All sources belong to the selected customer. Reuse the existing importer and mapping fields structure so credit applications use the same payment references and invoice reservations.

Preview shows the amount applied to invoices, per-row credit balance and application, aggregate credit amount, and receivedAmount for groups using credits. Cash received equals the total applied minus the total credit. Require an active bank or Undeposited Funds account for positive cash and permit a blank AccountId for zero cash. An explicitly supplied account must be eligible. Require the Credit Memo's remaining credit, SyncToken, customer, and date. The application date must be on or after the memo date.

Reserve the invoices and Credit Memos in one database transaction. Recheck every source snapshot and account before a guarded QuickBooks write. Send one recorded Payment with separate positive Invoice and CreditMemo linked lines and net TotalAmt. Set ProcessPayment to false. Confirm the ID, net total, matching customer, date for credit applications, and exact allocations. A credit-only response may omit the deposit account and reference. A definitive pre-write failure or confirmed outcome releases all reservations. An uncertain write preserves the sources and any returned ID.

Provide a Scalar workbook containing grouped partial-credit and credit-only examples. Preserve existing customer and vendor Payment payloads. Upgrade API and workers together before accepting the new inputs. Verify the request and response with SDK and PostgreSQL fixtures and report live sandbox verification separately.

[Intuit Payment API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/payment)
