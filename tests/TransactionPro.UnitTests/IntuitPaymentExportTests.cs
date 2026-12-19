using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitPaymentExportTests
{
    [Fact]
    public void PaymentMapsReferencesAndPreservesExplicitZero()
    {
        var payment = new Payment
        {
            Id = "7", PaymentRefNum = "REC-12", TxnDate = new DateTime(2026, 12, 14), TxnDateSpecified = true,
            CustomerRef = new ReferenceType { Value = "5" }, CurrencyRef = new ReferenceType { Value = "USD" },
            TotalAmt = 25.50m, TotalAmtSpecified = true, UnappliedAmt = 0m, UnappliedAmtSpecified = true,
            DepositToAccountRef = new ReferenceType { Value = "8" }, PaymentMethodRef = new ReferenceType { Value = "9" }
        };
        var row = IntuitExportGateway.PaymentRow(payment);
        Assert.Equal(ExportSpec.Supported["Payment"], row.Keys);
        Assert.Equal("7", row["Id"]);
        Assert.Equal("REC-12", row["PaymentRefNum"]);
        Assert.Equal("2026-12-14", row["TxnDate"]);
        Assert.Equal("5", row["CustomerId"]);
        Assert.Equal("25.50", row["TotalAmt"]);
        Assert.Equal("0", row["UnappliedAmt"]);
        Assert.Equal("USD", row["Currency"]);
        Assert.Equal("8", row["DepositToAccountId"]);
        Assert.Equal("9", row["PaymentMethodId"]);

        payment.UnappliedAmtSpecified = false;
        Assert.Empty(IntuitExportGateway.PaymentRow(payment)["UnappliedAmt"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BillPaymentMapsOnlyTheApplicableFundingAccount(bool check)
    {
        var payment = new BillPayment
        {
            Id = "7", DocNumber = "CHECK-2", VendorRef = new ReferenceType { Value = "5" },
            APAccountRef = new ReferenceType { Value = "6" },
            PayType = check ? BillPaymentTypeEnum.Check : BillPaymentTypeEnum.CreditCard,
            PayTypeSpecified = true,
            AnyIntuitObject = check
                ? new BillPaymentCheck { BankAccountRef = new ReferenceType { Value = "15" } }
                : new BillPaymentCreditCard { CCAccountRef = new ReferenceType { Value = "16" } }
        };
        var row = IntuitExportGateway.BillPaymentRow(payment);
        Assert.Equal(ExportSpec.Supported["BillPayment"], row.Keys);
        Assert.Equal("CHECK-2", row["DocNumber"]);
        Assert.Equal("5", row["VendorId"]);
        Assert.Equal("6", row["APAccountId"]);
        Assert.Equal(check ? "Check" : "CreditCard", row["PayType"]);
        Assert.Equal(check ? "15" : "", row["BankAccountId"]);
        Assert.Equal(check ? "" : "16", row["CreditCardAccountId"]);
        Assert.Empty(row["TotalAmt"]);
        Assert.Empty(row["TxnDate"]);
    }
}
