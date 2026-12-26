namespace TransactionPro.Application;

public sealed record ImportSample(string Entity, string Region, string[] Headers, string[][] Rows, string Guidance)
{
    public string FileName => $"import-{Entity}-{Region}.xlsx";
}

public static class ImportSamples
{
    private const string TransactionDate = "2026-01-15";
    private const string ReferenceGuidance = "Replace the reference, customer or vendor, item, account, and tax values shown with values for your QuickBooks company.";
    private const string PaymentGuidance = "Replace the reference and numeric IDs with the existing open document, customer or vendor, and account IDs from your QuickBooks company.";
    private const string LedgerGuidance = "Replace the reference and numeric account IDs with values for your QuickBooks company.";

    public static IReadOnlyList<ImportSample> All { get; } =
    [
        .. Regional("us"), .. Regional("non-us"),
        new("Payment", "any", PreviewPaymentImports.MappingSchema(PaymentImportEntity.Payment).Required,
            [["SAMPLE-PAY-01", "310", "101", "40", TransactionDate, "75.00"],
             ["SAMPLE-PAY-01", "311", "", "", "", "25.00"]],
            PaymentGuidance + " Rows with the same RefNumber form one customer payment."),
        new("PaymentWithCreditMemo", "any",
            [.. PreviewPaymentImports.MappingSchema(PaymentImportEntity.Payment).Required, "CreditMemoId", "CreditAmount"],
            [["SAMPLE-PAY-PARTIAL", "310", "101", "40", TransactionDate, "60.00", "610", "15.00"],
             ["SAMPLE-PAY-PARTIAL", "311", "", "", "", "40.00", "611", "10.00"],
             ["SAMPLE-PAY-CREDIT", "312", "101", "", TransactionDate, "20.00", "612", "20.00"],
             ["SAMPLE-PAY-CREDIT", "313", "", "", "", "30.00", "613", "30.00"]],
            "Use Payment imports in Scalar. Each reference applies amounts to several invoices for one customer. Replace the invoice and Credit Memo IDs with open QuickBooks records and use an active deposit account for cash. These groups receive 75.00 and 0.00 after credits."),
        Payment(PaymentImportEntity.BillPayment, ["SAMPLE-BPAY-01", "410", "201", "40", TransactionDate, "100.00"]),
        new("BillPaymentGrouped", "any",
            [.. PreviewPaymentImports.MappingSchema(PaymentImportEntity.BillPayment).Required, "PayType", "VendorCreditId", "CreditAmount"],
            [["SAMPLE-CHECK-GROUP", "410", "201", "40", TransactionDate, "60.00", "Check", "510", "15.00"],
             ["SAMPLE-CHECK-GROUP", "411", "", "", "", "40.00", "", "511", "10.00"],
             ["SAMPLE-CARD-GROUP", "412", "201", "42", TransactionDate, "80.00", "CreditCard", "512", "20.00"],
             ["SAMPLE-CARD-GROUP", "413", "", "", "", "20.00", "", "", ""]],
            "Use Bill Payment imports in Scalar. Each RefNumber records one payment across its bills. Replace the vendor, bill, funding account, and vendor credit IDs. Keep all bills in a group under one vendor and A/P account. The Check group records 75.00 and the CreditCard group records 80.00 after credits."),
        new("BillPaymentCreditCard", "any",
            [.. PreviewPaymentImports.MappingSchema(PaymentImportEntity.BillPayment).Required, "PayType"],
            [["SAMPLE-CARD-BPAY-01", "410", "201", "42", TransactionDate, "100.00", "CreditCard"]],
            "Use Bill Payment imports in Scalar. Replace the reference, bill, vendor, and active credit card account IDs. PayType CreditCard records a payment already made; it does not charge a card. Use BillPaymentCreditCardWithVendorCredit for examples applying an existing vendor credit."),
        new("BillPaymentCreditCardWithVendorCredit", "any",
            [.. PreviewPaymentImports.MappingSchema(PaymentImportEntity.BillPayment).Required, "PayType", "VendorCreditId", "CreditAmount"],
            [["SAMPLE-CARD-VC-01", "410", "201", "42", TransactionDate, "100.00", "CreditCard", "510", "25.00"],
             ["SAMPLE-CARD-VC-02", "411", "201", "42", TransactionDate, "50.00", "CreditCard", "511", "50.00"]],
            "Use Bill Payment imports in Scalar. Replace the bill, vendor, active credit card account, and vendor credit IDs. Amount is the total applied to the bill; fundedAmount is Amount minus CreditAmount (75.00 and 0.00 in these examples). Keep an active card account even for a credit-only row. Missing required card confirmation details leave the result in NeedsReview."),
        new("BillPaymentWithVendorCredit", "any",
            [.. PreviewPaymentImports.MappingSchema(PaymentImportEntity.BillPayment).Required, "VendorCreditId", "CreditAmount"],
            [["SAMPLE-CREDIT-01", "410", "201", "40", TransactionDate, "100.00", "510", "25.00"],
             ["SAMPLE-CREDIT-02", "411", "201", "40", TransactionDate, "50.00", "511", "50.00"]],
            "Use Bill Payment imports in Scalar. Replace the bill, vendor, bank account, and vendor credit IDs. This sample defaults to Check. The fundedAmount (also checkAmount for Check-credit rows) is Amount minus CreditAmount. Use BillPaymentCreditCardWithVendorCredit for card funding."),
        new("JournalEntry", "any", ["RefNumber", "TxnDate", "AccountId", "Amount", "PostingType", "Description"],
            [["SAMPLE-JE-01", TransactionDate, "40", "100.00", "Debit", "Example debit"],
             ["SAMPLE-JE-01", TransactionDate, "55", "100.00", "Credit", "Example credit"]],
            LedgerGuidance + " Use equal debit and credit totals."),
        new("Deposit", "any", ["RefNumber", "TxnDate", "DepositToAccountId", "AccountId", "Amount"],
            [["SAMPLE-DEP-01", TransactionDate, "40", "55", "100.00"]],
            LedgerGuidance + " Use a different source account from the destination bank account."),
        new("Expense", "any", ["RefNumber", "TxnDate", "PaymentAccountId", "PaymentType", "ExpenseAccountId", "Amount", "VendorId", "Description"],
            [["SAMPLE-EXP-01", TransactionDate, "40", "Check", "55", "100.00", "201", "Example office supplies"]],
            LedgerGuidance + " Replace the optional VendorId and select the payment type for the funding account."),
        new("CreditCardCredit", "any", ["RefNumber", "TxnDate", "PaymentAccountId", "ExpenseAccountId", "Amount", "VendorId", "Description"],
            [["SAMPLE-CCC-01", TransactionDate, "42", "55", "25.00", "201", "Example refund"]],
            LedgerGuidance + " Use an active credit card account and a positive amount."),
        new("LinkedDeposit", "any", ["RefNumber", "TxnDate", "DepositToAccountId", "LinkedTxnType", "LinkedTxnId", "Amount", "PrivateNote"],
            [["SAMPLE-DEP-02", TransactionDate, "40", "Payment", "310", "75.00", "Example bank deposit"],
             ["SAMPLE-DEP-02", "", "", "SalesReceipt", "311", "25.00", ""]],
            "Use Deposit imports in Scalar. Replace the bank account ID and enter the IDs and full amounts of existing Payments and Sales Receipts in Undeposited Funds."),
        new("Transfer", "any", ["RefNumber", "TxnDate", "FromAccountId", "ToAccountId", "Amount"],
            [["SAMPLE-XFER-01", TransactionDate, "40", "41", "100.00"]],
            LedgerGuidance + " Use one row per completed transfer between two active bank accounts."),
        new("TimeActivity", "any", [.. PreviewTimeActivities.RequiredFields, "Description"],
            [["SAMPLE-TIME-01", "Employee", TransactionDate, "51", "0", "35", "Site visit"],
             ["SAMPLE-TIME-02", "Vendor", TransactionDate, "201", "2", "0", "Partner consultation"]],
            "Replace each worker ID with an active Employee or Vendor from your QuickBooks company. Use one reference for each activity."),
        new("Customer", "any", ["DisplayName", "PrimaryEmail", "Active"],
            [["Example Customer", "customer@example.test", "true"]], "Replace the example name and contact details."),
        new("Vendor", "any", ["DisplayName", "PrimaryEmail", "Active"],
            [["Example Vendor", "vendor@example.test", "true"]], "Replace the example name and contact details."),
        new("Item", "any", ["Name", "Type", "SKU", "IncomeAccount", "UnitPrice"],
            [["Example Service", "Service", "SAMPLE-01", "Services", "100.00"]],
            "Replace the example item details and use an existing QuickBooks income account."),
        new("Account", "any", ["Name", "AccountType", "AccountSubType", "AccountNumber"],
            [["Example Service Income", "Income", "ServiceFeeIncome", "4100"]],
            "Use an account name and number suitable for your chart of accounts."),
        new("Class", "any", PreviewClassifications.Fields,
            [["Consulting", ""], ["Training", "51"]],
            "Replace the sample ParentId with an existing Class ID from the destination company, or leave it blank for a top-level Class."),
        new("Location", "any", PreviewClassifications.Fields,
            [["Central Office", ""], ["Service Desk", "51"]],
            "Replace the sample ParentId with an existing Location ID from the destination company, or leave it blank for a top-level Location.")
    ];

    private static IEnumerable<ImportSample> Regional(string region)
    {
        var us = region == "us";
        string[] salesTaxHeaders = us ? ["LineTaxable"] : ["LineTaxCode", "AmountsInclTax"];
        string[] salesTaxValues = us ? ["TAX"] : ["VAT", "TaxExcluded"];
        string[] purchaseTaxHeaders = us ? [] : ["LineTaxCode", "AmountsInclTax"];
        string[] expenseTaxHeaders = us ? [] : ["ExpenseTaxCode", "AmountsInclTax"];
        string[] purchaseTaxValues = us ? [] : salesTaxValues;
        string[] salesHeaders = [.. PreviewSalesDocuments.RequiredFields, "LineQty", "LineUnitPrice", .. salesTaxHeaders];
        yield return new("Invoice", region, salesHeaders,
            [SaleLine("SAMPLE-INV-01", "Consulting", "100.00", salesTaxValues),
             SaleLine("SAMPLE-INV-01", "Training", "50.00", salesTaxValues)], ReferenceGuidance);
        yield return new("SalesReceipt", region, salesHeaders,
            [SaleLine("SAMPLE-SR-01", "Consulting", "100.00", salesTaxValues)], ReferenceGuidance);
        yield return new("RefundReceipt", region, [.. salesHeaders, "DepositToAccount", "PaymentRefNumber"],
            [[.. SaleLine("SAMPLE-RR-01", "Consulting", "100.00", salesTaxValues), "Checking", "REFUND-01"]],
            ReferenceGuidance + " Use the funding account and reference for a refund already issued.");
        yield return new("CreditMemo", region, salesHeaders,
            [SaleLine("SAMPLE-CM-01", "Consulting", "100.00", salesTaxValues)], ReferenceGuidance);
        yield return new("Estimate", region, [.. salesHeaders, "ExpirationDate"],
            [[.. SaleLine("SAMPLE-EST-01", "Consulting", "100.00", salesTaxValues), "2026-02-15"]], ReferenceGuidance);
        yield return new("Bill", region, [.. PreviewBills.RequiredBillFields, "ExpenseAccount", "ExpenseAmount", .. expenseTaxHeaders],
            [["SAMPLE-BILL-01", "Example Vendor", TransactionDate, "Office Supplies", "100.00", .. purchaseTaxValues]], ReferenceGuidance);
        yield return new("VendorCredit", region, [.. PreviewBills.RequiredBillFields, "ExpenseAccount", "ExpenseAmount", .. expenseTaxHeaders],
            [["SAMPLE-VC-01", "Example Vendor", TransactionDate, "Office Supplies", "100.00", .. purchaseTaxValues]], ReferenceGuidance);
        yield return new("PurchaseOrder", region, [.. PreviewBills.RequiredPurchaseOrderFields, "LineQty", "LineUnitPrice", .. purchaseTaxHeaders],
            [["SAMPLE-PO-01", "Example Vendor", TransactionDate, "Accounts Payable", "Office Supplies", "1", "100.00", .. purchaseTaxValues]],
            ReferenceGuidance);
    }

    private static string[] SaleLine(string reference, string item, string price, string[] taxValues) =>
        [reference, "Example Customer", TransactionDate, item, "1", price, .. taxValues];

    private static ImportSample Payment(PaymentImportEntity entity, string[] row) =>
        new(entity.ToString(), "any", PreviewPaymentImports.MappingSchema(entity).Required, [row], PaymentGuidance);
}
