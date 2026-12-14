using System.Text.Json;
using Intuit.Ipp.Utility;
using TransactionPro.Application;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitSalesDocumentFactoryTests
{
    [Theory]
    [InlineData(SalesDocumentEntity.SalesReceipt)]
    [InlineData(SalesDocumentEntity.CreditMemo)]
    [InlineData(SalesDocumentEntity.Estimate)]
    public void SerializesAccountingDocumentWithoutPaymentOrInvoiceLinks(SalesDocumentEntity entity)
    {
        var source = new PreparedSalesDocument("DOC-1", "customer-1", new DateOnly(2026, 12, 12), Region.NonUS,
            [new("item-1", "Service", 2m, 5m, 10m, "tax-1", 2)], [2], [], "TaxExcluded",
            entity == SalesDocumentEntity.SalesReceipt ? "bank-1" : null, "Imported",
            entity == SalesDocumentEntity.Estimate ? new DateOnly(2027, 1, 12) : null);
        var transaction = IntuitSalesDocumentFactory.Build(entity, source);
        Assert.Equal(entity.ToString(), transaction.GetType().Name);

        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(transaction));
        var payload = json.RootElement;
        Assert.Equal("DOC-1", payload.GetProperty("DocNumber").GetString());
        Assert.Equal("customer-1", payload.GetProperty("CustomerRef").GetProperty("value").GetString());
        Assert.Equal("TaxExcluded", payload.GetProperty("GlobalTaxCalculation").GetString());
        var line = Assert.Single(payload.GetProperty("Line").EnumerateArray());
        Assert.Equal(10m, line.GetProperty("Amount").GetDecimal());
        Assert.Equal("item-1", line.GetProperty("SalesItemLineDetail").GetProperty("ItemRef").GetProperty("value").GetString());
        Assert.False(payload.TryGetProperty("CreditCardPayment", out _));
        Assert.False(payload.TryGetProperty("LinkedTxn", out _));
        if (entity == SalesDocumentEntity.Estimate)
            Assert.Equal("2027-01-12", payload.GetProperty("ExpirationDate").GetString());
        if (entity == SalesDocumentEntity.SalesReceipt)
            Assert.Equal("bank-1", payload.GetProperty("DepositToAccountRef").GetProperty("value").GetString());
        else Assert.False(payload.TryGetProperty("DepositToAccountRef", out _));
    }
}
