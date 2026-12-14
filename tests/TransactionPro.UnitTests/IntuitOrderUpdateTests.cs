using System.Text.Json;
using Intuit.Ipp.Data;
using Intuit.Ipp.Utility;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitOrderUpdateTests
{
    [Fact]
    public void EstimateSerializesOnlySelectedEstimateFields()
    {
        var changes = new BulkUpdateChanges
        {
            ExpirationDate = new(new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31)),
            CustomerMemo = new("Old memo", "Extended")
        };
        var patch = Assert.IsType<Estimate>(IntuitQboGateway.CreateUpdatePatch(BulkEntity.Estimate, "42", "5", changes));
        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(patch));
        var data = json.RootElement;
        Assert.True(data.GetProperty("sparse").GetBoolean());
        Assert.Equal("42", data.GetProperty("Id").GetString());
        Assert.Equal("5", data.GetProperty("SyncToken").GetString());
        Assert.Equal("2027-01-31", data.GetProperty("ExpirationDate").GetString());
        Assert.Equal("Extended", data.GetProperty("CustomerMemo").GetProperty("value").GetString());
        Assert.False(data.TryGetProperty("PrivateNote", out _));
        Assert.False(data.TryGetProperty("Line", out _));
        Assert.False(data.TryGetProperty("TxnStatus", out _));
    }

    [Fact]
    public void PurchaseOrderSerializesOnlyPrivateNoteAndVersion()
    {
        var changes = new BulkUpdateChanges(PrivateNote: new("Old note", "Reviewed"));
        var patch = Assert.IsType<PurchaseOrder>(IntuitQboGateway.CreateUpdatePatch(BulkEntity.PurchaseOrder, "42", "5", changes));
        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(patch));
        var data = json.RootElement;
        Assert.True(data.GetProperty("sparse").GetBoolean());
        Assert.Equal("42", data.GetProperty("Id").GetString());
        Assert.Equal("5", data.GetProperty("SyncToken").GetString());
        Assert.Equal("Reviewed", data.GetProperty("PrivateNote").GetString());
        foreach (var field in new[] { "Line", "POStatus", "VendorRef", "APAccountRef", "TotalAmt", "TxnDate" })
            Assert.False(data.TryGetProperty(field, out _), $"{field} must be omitted from a note update.");
    }
}
