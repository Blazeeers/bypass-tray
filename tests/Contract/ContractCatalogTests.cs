using BypassTray.Application.Contract;
using Xunit;

namespace BypassTray.Contract;

public class ContractCatalogTests
{
    [Fact]
    public void Catalog_Has79UniqueMethods()
    {
        Assert.Equal(79, ContractCatalog.Planned.Count);
        Assert.Equal(79, ContractCatalog.Planned.Select(m => m.Name).Distinct().Count());
    }

    [Fact]
    public void Hello_HasRequiredHandshakeParams()
    {
        var hello = ContractCatalog.Planned.Single(m => m.Name == "core.hello");
        Assert.Equal(["client", "client_version", "api_versions", "required", "channel"], hello.RequiredParams);
    }
}