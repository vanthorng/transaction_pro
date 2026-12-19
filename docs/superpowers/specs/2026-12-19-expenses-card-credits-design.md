# Expenses and Credit Card Credits

Add dedicated import routes and export entities for recorded Expenses and Credit Card Credits. Both use the QuickBooks Purchase resource. A credit is explicitly represented by the credit flag with a positive amount and a credit-card payment account.

Imports accept CSV or XLSX and use the existing ledger preview, selected submission, worker revalidation, reservation, and results flow. Group rows by RefNumber. Require TxnDate, PaymentAccountId, ExpenseAccountId, and Amount. Expense files also require PaymentType (Cash, Check, or CreditCard). Credit files infer CreditCard. VendorId, Description, and PrivateNote are optional. Resolve active references in a single-currency company and require an expense, other expense, or cost-of-goods-sold category. Preview shows payment account, payment type, per-line category and amount, and the credit direction. Treat an uncertain create as NeedsReview.

Export each direction separately with existing transaction date filters and field selection. Scalar offers authenticated XLSX import templates and example CSV exports for both entities. This release covers account-based lines and manual import submission.
