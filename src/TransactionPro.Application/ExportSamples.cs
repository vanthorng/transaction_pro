namespace TransactionPro.Application;

public static class ExportSamples
{
    public static string Write(ExportSpec spec)
    {
        var row = new Dictionary<string, string>
        {
            ["Id"] = "310",
            ["DocNumber"] = "SAMPLE-001",
            ["PaymentRefNum"] = "SAMPLE-PAY-01",
            ["TxnDate"] = "2026-01-15",
            ["DueDate"] = "2026-02-15",
            ["ExpirationDate"] = "2026-02-15",
            ["CustomerId"] = "101",
            ["VendorId"] = "201",
            ["TotalAmt"] = "100.00",
            ["Balance"] = "100.00",
            ["UnappliedAmt"] = "0.00",
            ["Currency"] = "USD",
            ["TxnStatus"] = "Pending",
            ["POStatus"] = "Open",
            ["PayType"] = "Check",
            ["APAccountId"] = "32",
            ["BankAccountId"] = "40",
            ["DepositToAccountId"] = "40",
            ["PaymentMethodId"] = "3",
            ["DisplayName"] = spec.Entity == "Vendor" ? "Example Vendor" : "Example Customer",
            ["CompanyName"] = "Example Vendor",
            ["PrimaryEmail"] = "contact@example.test",
            ["Name"] = spec.Entity == "Account" ? "Example Service Income" : "Example Service",
            ["FullyQualifiedName"] = "Example Service Income",
            ["AccountNumber"] = "4100",
            ["AccountType"] = "Income",
            ["AccountSubType"] = "ServiceFeeIncome",
            ["Sku"] = "SAMPLE-01",
            ["Type"] = "Service",
            ["UnitPrice"] = "100.00",
            ["IncomeAccountId"] = "55",
            ["Active"] = "True"
        };
        return ExportCsv.Write(spec.Fields, [row]);
    }
}
