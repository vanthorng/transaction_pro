# Grouped Bill Payments

Use the existing Bill Payment preview and selected submit routes for CSV and XLSX. Group case-insensitive RefNumber values into one recorded QuickBooks Bill Payment. Each row allocates a positive Amount to a distinct open BillId. VendorId, AccountId, TxnDate, PrivateNote, and PayType can be entered once or repeated consistently. PayType defaults to Check if omitted throughout the group. All bills must share the vendor and A/P account.

Each bill row may carry one distinct VendorCreditId and CreditAmount pair. Use each bill and vendor credit once per file. A credit amount can cover up to the row amount and must fit the credit balance. Verify credit vendor, source A/P account, date and version. Require explicit source A/P accounts for all bills when a group uses credit. Preview shows bill allocations, available credit and source row details, group credit total and net funding. Preserve single-row response fields and saved previews.

Reuse the grouped customer Payment approach for the shared header and allocation parser. A new import entity would duplicate the route, mapping and write safeguards. Funding each row individually would create several QuickBooks payments for a single payment reference.

Reserve every bill and credit atomically and revalidate each source before creating one transaction. A database migration carries over active legacy bill reservations. Upgrade API and worker instances together so every instance uses the new reservation table. Release sources after confirmed success or definitive failure. Retain all sources and any returned QuickBooks ID after an uncertain write. Confirm the exact set of bill and credit links and amounts. Use an active bank account for Check or active credit card account for CreditCard, including zero funding. The import records payments already made.

Add a Scalar sample with grouped Check and CreditCard cases. Keep the single-row samples and mapping contract. Verify locally using CSV, XLSX, PostgreSQL, and SDK tests. No live QuickBooks posting is in scope.

[QuickBooks BillPayment API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/billpayment)
