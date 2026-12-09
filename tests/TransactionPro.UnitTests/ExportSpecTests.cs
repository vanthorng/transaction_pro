using TransactionPro.Application;

namespace TransactionPro.UnitTests;

public sealed class ExportSpecTests
{
    [Fact]
    public void UnsupportedEntityOrFieldIsRejected()
    {
        Assert.False(ExportSpec.TryCreate("Payment", ["Id"], out _));
        Assert.False(ExportSpec.TryCreate("Invoice", ["PasswordHash"], out _));
        Assert.True(ExportSpec.TryCreate("Invoice", ["Id", "DocNumber"], out var spec));
        Assert.Equal(["Id", "DocNumber"], spec!.Fields);
    }
}
