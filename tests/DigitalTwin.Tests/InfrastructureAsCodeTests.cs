using Xunit;

namespace DigitalTwin.Tests;

/// <summary>
/// #77 / #74 (ADR-056): the twin's infrastructure is fully declared at resource-group scope in cmdemo1's existing groups. These
/// contract tests read the Bicep and fail if a portal-only resource type, a new resource group, a default role assignment or an
/// unprotected secret parameter slips in.
/// </summary>
public sealed class InfrastructureAsCodeTests
{
    // Every resource type the live twin runs in rg-cmdemo1-nonprod, so an empty resource group can be rebuilt from main.bicep.
    [Theory]
    [InlineData("Microsoft.OperationalInsights/workspaces")]
    [InlineData("Microsoft.App/managedEnvironments")]
    [InlineData("Microsoft.App/containerApps")]
    [InlineData("Microsoft.KeyVault/vaults")]
    [InlineData("Microsoft.KeyVault/vaults/secrets")]
    [InlineData("Microsoft.Sql/servers")]
    [InlineData("Microsoft.Sql/servers/databases")]
    [InlineData("Microsoft.Sql/servers/firewallRules")]
    [InlineData("Microsoft.Storage/storageAccounts")]
    [InlineData("Microsoft.Storage/storageAccounts/blobServices/containers")]
    public void MainBicepDeclaresEveryLiveTwinResourceType(string type)
        => Assert.Contains($"'{type}@", Read("main.bicep"), StringComparison.Ordinal);

    [Fact]
    public void ServiceBusIsDeclaredInItsModule()
    {
        var text = Read("servicebus.bicep");

        Assert.Contains("'Microsoft.ServiceBus/namespaces@", text, StringComparison.Ordinal);
        Assert.Contains("'Microsoft.ServiceBus/namespaces/queues@", text, StringComparison.Ordinal);
        Assert.Contains("module serviceBus 'servicebus.bicep'", Read("main.bicep"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("main.bicep")]
    [InlineData("servicebus.bicep")]
    [InlineData("eventgrid.bicep")]
    public void TemplatesDeployIntoAnExistingResourceGroup(string file)
    {
        var text = Read(file);

        Assert.DoesNotContain("targetScope = 'subscription'", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.Resources/resourceGroups", text, StringComparison.Ordinal);
    }

    [Fact]
    public void NoTemplateGrantsARoleByDefault()
    {
        // The service-bus identity grant is the only role assignment, and only when managed-identity auth is chosen explicitly.
        var serviceBus = Read("servicebus.bicep");
        var grant = serviceBus[serviceBus.IndexOf("'Microsoft.Authorization/roleAssignments@", StringComparison.Ordinal)..];
        Assert.StartsWith("'Microsoft.Authorization/roleAssignments@2022-04-01' = if (useIdentity)", grant, StringComparison.Ordinal);
        Assert.Contains("param serviceBusAuth string = 'SharedAccessKey'", Read("main.bicep"), StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.Authorization/roleAssignments@", Read("main.bicep"), StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.Authorization/roleAssignments@", Read("eventgrid.bicep"), StringComparison.Ordinal);
    }

    [Fact]
    public void ResourcesAreTaggedAsTheDigitalTwin()
    {
        var text = Read("main.bicep");

        Assert.Contains("system: systemSlug", text, StringComparison.Ordinal);
        Assert.Contains("platform: platformTag", text, StringComparison.Ordinal);
        Assert.Contains("purpose: 'digital-twin'", text, StringComparison.Ordinal);
        Assert.Contains("param platformTag string = 'clear-measure'", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("acrPassword")]
    [InlineData("sqlAdminPassword")]
    [InlineData("azureClientSecret")]
    [InlineData("octopusApiKey")]
    [InlineData("gitHubPat")]
    [InlineData("webhookSecret")]
    [InlineData("twinApiKey")]
    public void SecretParametersAreSecure(string parameter)
    {
        var lines = Read("main.bicep").Split('\n');
        var at = Array.FindIndex(lines, l => l.StartsWith($"param {parameter} ", StringComparison.Ordinal));

        Assert.True(at > 0, $"param {parameter} not found");
        Assert.Contains("@secure()", lines[at - 1], StringComparison.Ordinal);
    }

    [Fact]
    public void SecretParametersHaveNoDefaults()
    {
        foreach (var line in Read("main.bicep").Split('\n').Where(l => l.StartsWith("param ", StringComparison.Ordinal)))
        {
            if (line.Contains("Password", StringComparison.Ordinal) || line.Contains("Secret ", StringComparison.Ordinal) || line.Contains("ApiKey", StringComparison.Ordinal) || line.Contains("Pat ", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("=", line, StringComparison.Ordinal);
            }
        }
    }

    private static string Read(string file) => File.ReadAllText(Path.Combine(RepoRoot(), "infra", file));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "cmdemo1-digitaltwin.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
