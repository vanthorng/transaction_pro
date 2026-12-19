using System.Text.Json;
using Intuit.Ipp.Data;
using Intuit.Ipp.Utility;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitPaymentUpdateTests
{
    [Theory]
    [InlineData(BulkEntity.Payment, typeof(Payment))]
    [InlineData(BulkEntity.BillPayment, typeof(BillPayment))]
    public void SerializesOnlyPrivateNoteAndVersion(BulkEntity entity, Type sdkType)
    {
        var changes = new BulkUpdateChanges(PrivateNote: new("Old note", "Reviewed"));
        var patch = IntuitQboGateway.CreateUpdatePatch(entity, "42", "5", changes);
        Assert.IsType(sdkType, patch);
        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(patch));
        var data = json.RootElement;
        Assert.True(data.GetProperty("sparse").GetBoolean());
        Assert.Equal("42", data.GetProperty("Id").GetString());
        Assert.Equal("5", data.GetProperty("SyncToken").GetString());
        Assert.Equal("Reviewed", data.GetProperty("PrivateNote").GetString());
        Assert.Equal(new[] { "Id", "PrivateNote", "SyncToken", "sparse" },
            data.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void BlocksProcessedAndVoidedRecords()
    {
        var payment = new Payment { Id = "42", SyncToken = "5", ProcessPayment = true };
        Assert.Equal("processed_payment", IntuitQboGateway.MapUpdate(payment).ProtectionCode);

        var billPayment = new BillPayment
        {
            Id = "43", SyncToken = "7", TotalAmt = 0m, TotalAmtSpecified = true,
            PrivateNote = "Voided Previous note"
        };
        Assert.Equal("voided_transaction", IntuitQboGateway.MapUpdate(billPayment).ProtectionCode);
    }
}
