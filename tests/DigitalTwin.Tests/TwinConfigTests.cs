using DigitalTwin.Core.Configuration;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#77: the twin's GitOps config is validated on every PR; secrets are Key Vault references, never values.</summary>
public sealed class TwinConfigTests
{
    private const string Vault = "https://kvcontosotwin.vault.azure.net/secrets/";

    [Fact]
    public void RepoTwinConfigIsValid()
    {
        var root = RepoRoot();
        var files = Directory.GetFiles(Path.Combine(root, "twin-config", "systems"), "*.system.json")
            .Select(f => new TwinSystemConfig(Path.GetFileName(f), File.ReadAllText(f)))
            .ToList();

        var errors = TwinConfigValidator.Validate(files, ReadFrom(root));

        Assert.Contains(files, f => f.File == "cmdemo1.system.json");
        Assert.Empty(errors);
    }

    [Fact]
    public void ValidSystemWithExtraConnectorsPasses()
        => Assert.Empty(Validate(System("contoso", Connector("octopus:contoso", "Octopus", Vault + "key", Vault + "hook"))));

    [Fact]
    public void LiteralCredentialFailsNamingTheConnector()
    {
        var errors = Validate(System("contoso", Connector("azure:contoso", "Azure", "plain-text-value")));

        Assert.Contains("contoso.system.json: connector 'azure:contoso': credentialSecret must be a Key Vault secret reference, not a value", errors);
    }

    [Theory]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("API-ABCDEFGHIJKLMNOPQRSTUVWX")]
    [InlineData("DefaultEndpointsProtocol=https;AccountKey=abc")]
    [InlineData("API-ABCDEFGHIJKLMNOPQRST")]
    public void TokenLookingValueAnywhereFails(string literal)
    {
        var json = $$"""{"system":"contoso","platform":"p.json","$comment":"{{literal}}"}""";

        var errors = Validate(new TwinSystemConfig("contoso.system.json", json));

        Assert.Contains("contoso.system.json: holds a credential value; use a Key Vault secret reference", errors);
    }

    [Theory]
    [InlineData("API-SHORT")]
    [InlineData("see the Octopus API- docs")]
    public void ShortApiPrefixIsNotACredential(string text)
    {
        var json = $$"""{"system":"contoso","platform":"p.json","$comment":"{{text}}"}""";

        Assert.Empty(Validate(new TwinSystemConfig("contoso.system.json", json)));
    }

    [Theory]
    [InlineData("http://kvcontosotwin.vault.azure.net/secrets/key")]
    [InlineData("https://kv.vault.azure.net/secrets/key")]
    [InlineData("https://kvcontosotwin.vault.azure.net/secrets/")]
    [InlineData("https://kvcontosotwin.vault.azure.net/secrets/a/b")]
    [InlineData("https://KVCONTOSO.vault.azure.net/secrets/key")]
    [InlineData("https://kvcontosotwin.example.net/key")]
    public void MalformedSecretReferencesFail(string reference)
    {
        var errors = Validate(System("contoso", Connector("azure:contoso", "Azure", reference)));

        Assert.Contains("contoso.system.json: connector 'azure:contoso': credentialSecret must be a Key Vault secret reference, not a value", errors);
    }

    [Fact]
    public void UnknownConnectorTypeFailsNamingTheConnector()
    {
        var errors = Validate(System("contoso", Connector("aws:contoso", "Aws", Vault + "key")));

        Assert.Contains("contoso.system.json: connector 'aws:contoso': unknown connector type 'Aws'", errors);
    }

    [Fact]
    public void WebhookKindsNeedAWebhookSecret()
    {
        var errors = Validate(System("contoso", Connector("github:contoso", "GitHub", Vault + "key")));

        Assert.Contains("contoso.system.json: connector 'github:contoso': webhookSecret is required", errors);
    }

    [Fact]
    public void ConnectorIdMustNameItsSystem()
    {
        var errors = Validate(System("contoso", Connector("azure:other", "Azure", Vault + "key")));

        Assert.Contains("contoso.system.json: connector 'azure:other': id must end with ':contoso'", errors);
    }

    [Fact]
    public void PlatformMustExistAndMatchTheSystem()
    {
        var missing = TwinConfigValidator.Validate([System("contoso")], _ => null);
        var mismatch = TwinConfigValidator.Validate([System("contoso")], _ => """{"systemSlug":"cmdemo1"}""");

        Assert.Contains("contoso.system.json: platform file 'p.json' not found", missing);
        Assert.Contains("contoso.system.json: platform file 'p.json' is for system 'cmdemo1', not 'contoso'", mismatch);
    }

    [Fact]
    public void FileNameDuplicatesAndUnknownFieldsFail()
    {
        var odd = new TwinSystemConfig("other.system.json", """{"system":"contoso","platform":"p.json","colour":"blue","overrides":{"speed":1}}""");

        var errors = Validate(System("contoso"), odd);

        Assert.Contains("other.system.json: file name must be 'contoso.system.json'", errors);
        Assert.Contains("other.system.json: system 'contoso' is declared twice", errors);
        Assert.Contains("other.system.json: unknown field 'colour'", errors);
        Assert.Contains("other.system.json: unknown override 'speed'", errors);
    }

    [Fact]
    public void BadJsonAndBadSlugFail()
    {
        var errors = Validate(new TwinSystemConfig("x.system.json", "{"), new TwinSystemConfig("Bad.system.json", """{"system":"Bad","platform":"p.json","overrides":[]}"""), new TwinSystemConfig("-x.system.json", """{"system":"-x","platform":"p.json"}"""));

        Assert.Contains(errors, e => e.StartsWith("x.system.json: not valid JSON", StringComparison.Ordinal));
        Assert.Contains("Bad.system.json: system must be a lower-case slug", errors);
        Assert.Contains("Bad.system.json: overrides must be an object", errors);
        Assert.Contains("-x.system.json: system must be a lower-case slug", errors);
    }

    private static IReadOnlyList<string> Validate(params TwinSystemConfig[] systems)
        => TwinConfigValidator.Validate(systems, _ => """{"systemSlug":"contoso"}""");

    private static TwinSystemConfig System(string slug, params string[] connectors)
        => new($"{slug}.system.json", $$"""{"system":"{{slug}}","platform":"p.json","connectors":[{{string.Join(",", connectors)}}]}""");

    private static string Connector(string id, string kind, string credential, string? webhook = null)
        => webhook is null
            ? $$"""{"id":"{{id}}","kind":"{{kind}}","credentialSecret":"{{credential}}"}"""
            : $$"""{"id":"{{id}}","kind":"{{kind}}","credentialSecret":"{{credential}}","webhookSecret":"{{webhook}}"}""";

    private static Func<string, string?> ReadFrom(string root)
        => path =>
        {
            var full = Path.GetFullPath(Path.Combine(root, path));
            return full.StartsWith(root, StringComparison.Ordinal) && File.Exists(full) ? File.ReadAllText(full) : null;
        };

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
