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
            ["Amount"] = "100.00",
            ["Balance"] = "100.00",
            ["UnappliedAmt"] = "0.00",
            ["Currency"] = "USD",
            ["TxnStatus"] = "Pending",
            ["POStatus"] = "Open",
            ["PayType"] = "Check",
            ["APAccountId"] = "32",
            ["BankAccountId"] = "40",
            ["DepositToAccountId"] = "40",
            ["FromAccountId"] = "40",
            ["ToAccountId"] = "41",
            ["PaymentMethodId"] = "3",
            ["PaymentAccountId"] = spec.Entity == "CreditCardCredit" ? "42" : "40",
            ["PaymentType"] = spec.Entity == "CreditCardCredit" ? "CreditCard" : "Check",
            ["PayeeId"] = "201",
            ["PayeeType"] = "Vendor",
            ["Credit"] = (spec.Entity == "CreditCardCredit").ToString(),
            ["PrivateNote"] = "Example purchase",
            ["NameOf"] = "Employee",
            ["WorkerId"] = "51",
            ["Hours"] = "0",
            ["Minutes"] = "35",
            ["Description"] = "Site visit",
            ["BillableStatus"] = "NotBillable",
            ["DisplayName"] = spec.Entity switch
            {
                "Vendor" => "Example Vendor",
                "Employee" => "Example Employee",
                _ => "Example Customer"
            },
            ["CompanyName"] = "Example Vendor",
            ["PrimaryEmail"] = "contact@example.test",
            ["Name"] = spec.Entity switch
            {
                "Account" => "Example Service Income",
                "Class" => "Consulting",
                "Department" => "Central Office",
                "Term" => "Net 30",
                _ => "Example Service"
            },
            ["FullyQualifiedName"] = spec.Entity switch
            {
                "Class" => "Services:Consulting",
                "Department" => "Region:Central Office",
                _ => "Example Service Income"
            },
            ["ParentId"] = "15",
            ["AccountNumber"] = "4100",
            ["AccountType"] = "Income",
            ["AccountSubType"] = "ServiceFeeIncome",
            ["Sku"] = "SAMPLE-01",
            ["Type"] = spec.Entity == "Term" ? "STANDARD" : "Service",
            ["DueDays"] = "30",
            ["DiscountPercent"] = "0",
            ["UnitPrice"] = "100.00",
            ["IncomeAccountId"] = "55",
            ["Active"] = "True"
        };
        return ExportCsv.Write(spec.Fields, [row]);
    }
}
