using DigitalTwin.Core.Hierarchy;

namespace DigitalTwin.Api.Platform;

/// <summary>
/// Chooses the observed platform from configuration: <c>Twin:Platform:Json</c> (the definition inline, e.g. a Container App setting)
/// or <c>Twin:Platform:File</c> (a path to a *.platform.json). Without either, the twin observes cmdemo1 from <c>docs/platforms/cmdemo1.platform.json</c>, which ships inside the app (#77).
/// </summary>
public static class PlatformConfiguration
{
    public static PlatformDefinition Load(IConfiguration configuration)
    {
        var json = configuration["Twin:Platform:Json"];
        if (!string.IsNullOrWhiteSpace(json))
        {
            return PlatformDefinition.FromJson(json);
        }

        var file = configuration["Twin:Platform:File"];
        if (!string.IsNullOrWhiteSpace(file))
        {
            if (!File.Exists(file))
            {
                throw new InvalidOperationException($"Twin:Platform:File '{file}' does not exist (resolved to {Path.GetFullPath(file)}).");
            }
            return PlatformDefinition.FromJson(File.ReadAllText(file));
        }

        return ShippedCmdemo1();
    }

    /// <summary>The cmdemo1 platform file from the repository, embedded in this assembly at build time.</summary>
    public static PlatformDefinition ShippedCmdemo1()
    {
        using var stream = typeof(PlatformConfiguration).Assembly.GetManifestResourceStream("cmdemo1.platform.json")
            ?? throw new InvalidOperationException("The shipped cmdemo1.platform.json is missing from the build; set Twin:Platform:Json or Twin:Platform:File.");
        using var reader = new StreamReader(stream);
        return PlatformDefinition.FromJson(reader.ReadToEnd());
    }
}
