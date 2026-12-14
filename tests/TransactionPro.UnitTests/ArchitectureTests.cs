using System.Xml.Linq;
using Xunit;

namespace TransactionPro.UnitTests;

public sealed class ArchitectureTests
{
    [Fact]
    public void DomainProjectHasNoExternalOrOutwardReferences()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "TransactionPro.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var project = XDocument.Load(Path.Combine(root!.FullName, "src", "TransactionPro.Domain", "TransactionPro.Domain.csproj"));
        Assert.Empty(project.Descendants("PackageReference"));
        Assert.Empty(project.Descendants("ProjectReference"));
    }

    [Fact]
    public void ApplicationProjectDependsOnlyOnDomain()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "TransactionPro.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var project = XDocument.Load(Path.Combine(root!.FullName, "src", "TransactionPro.Application", "TransactionPro.Application.csproj"));
        Assert.Empty(project.Descendants("PackageReference"));
        Assert.Equal("..\\TransactionPro.Domain\\TransactionPro.Domain.csproj",
            Assert.Single(project.Descendants("ProjectReference")).Attribute("Include")?.Value);
    }

    [Fact]
    public void ApplicationOwnsImportWorkflow()
    {
        Assert.NotNull(typeof(TransactionPro.Application.PreviewInvoices).Assembly.GetType("TransactionPro.Application.ImportWorkflow"));
    }
}
