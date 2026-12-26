using System.Text.Json;
using Intuit.Ipp.Data;
using Intuit.Ipp.Utility;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitClassificationTests
{
    [Theory]
    [InlineData(ClassificationEntity.Class, null)]
    [InlineData(ClassificationEntity.Class, "51")]
    [InlineData(ClassificationEntity.Location, null)]
    [InlineData(ClassificationEntity.Location, "51")]
    public void SerializesAndConfirmsTheRequestedHierarchy(ClassificationEntity entity, string? parentId)
    {
        var entry = new PreparedClassification("retail", "Retail", parentId, parentId is null ? "Retail" : "North:Retail", [2], []);
        var serializer = new JsonObjectSerializer();
        var request = IntuitQboGateway.BuildClassification(entity, entry);
        using var json = JsonDocument.Parse(serializer.Serialize(request));
        var body = json.RootElement;
        Assert.Equal("Retail", body.GetProperty("Name").GetString());
        Assert.Equal(parentId is not null, body.TryGetProperty("ParentRef", out var parent));
        if (parentId is not null) Assert.Equal(parentId, parent.GetProperty("value").GetString());
        if (entity == ClassificationEntity.Class)
        {
            Assert.IsType<Class>(request);
            Assert.False(body.TryGetProperty("SubClass", out _));
        }
        else
        {
            Assert.IsType<Department>(request);
            Assert.False(body.TryGetProperty("SubDepartment", out _));
        }

        var response = parentId is null
            ? """{"Id":"71","Name":"Retail","FullyQualifiedName":"Retail","Active":true}"""
            : """{"Id":"71","Name":"Retail","FullyQualifiedName":"North:Retail","ParentRef":{"value":"51"},"Active":true}""";
        IntuitEntity record = entity == ClassificationEntity.Class
            ? Assert.IsType<Class>(serializer.Deserialize<Class>(response))
            : Assert.IsType<Department>(serializer.Deserialize<Department>(response));
        Assert.True(IntuitQboGateway.MatchesClassification(record, entry));
        Assert.False(IntuitQboGateway.MatchesClassification(record, entry with { Name = "Wholesale" }));
        Assert.False(IntuitQboGateway.MatchesClassification(record, entry with { ParentId = "52" }));
        Assert.False(IntuitQboGateway.MatchesClassification(record, entry with { QualifiedName = "Elsewhere:Retail" }));
    }
}
