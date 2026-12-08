namespace Ludarium.IntegrationTests;

public sealed class ContractTests
{
    [Fact]
    public void ApiAssemblyIsLoadable() => Assert.NotNull(typeof(Program).Assembly.EntryPoint);
}
