using System.Text.Json;
using DigitalTwin.Core.Connectors;

namespace DigitalTwin.Core.Configuration;

/// <summary>One system's entry in the twin's GitOps config (<c>twin-config/systems/{slug}.system.json</c>, #77).</summary>
public sealed record TwinSystemConfig(string File, string Json);

/// <summary>
/// Validates the twin's GitOps config (#77 section 2) before it can reach a twin. Each system file names its platform file, its
/// extra connector instances and its overrides. Secret values never appear: a credential or webhook secret is a Key Vault secret
/// reference (<c>https://{vault}.vault.azure.net/secrets/{name}</c>), and any other credential-looking value fails, naming the
/// connector. Pure: the caller reads the files.
/// </summary>
public static class TwinConfigValidator
{
    private static readonly HashSet<string> OverrideKeys = ["healthWindowMinutes", "integrationBuild", "correlationWindowMinutes"];
    private static readonly HashSet<string> SystemKeys = ["$comment", "system", "active", "platform", "connectors", "overrides"];
    private static readonly HashSet<string> ConnectorKeys = ["id", "kind", "credentialSecret", "webhookSecret"];

    private static readonly JsonDocumentOptions PlatformJson = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private const string VaultSuffix = ".vault.azure.net/secrets/";
    private static readonly System.Buffers.SearchValues<char> SlugCharacters = System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-");
    private static readonly System.Buffers.SearchValues<char> SecretNameCharacters = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");
    private static readonly System.Buffers.SearchValues<char> KeyCharacters = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");
    private static readonly string[] CredentialMarkers = ["ghp_", "gho_", "ghs_", "github_pat_", "AccountKey=", "SharedAccessKey=", "-----BEGIN"];

    /// <summary>All problems in the config, each naming its file and, where it applies, the connector. Empty means valid.</summary>
    public static IReadOnlyList<string> Validate(IEnumerable<TwinSystemConfig> systems, Func<string, string?> readPlatform)
    {
        ArgumentNullException.ThrowIfNull(systems);
        ArgumentNullException.ThrowIfNull(readPlatform);
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var system in systems)
        {
            errors.AddRange(ValidateSystem(system, readPlatform, seen));
        }
        return errors;
    }

    private static List<string> ValidateSystem(TwinSystemConfig config, Func<string, string?> readPlatform, HashSet<string> seen)
    {
        var errors = new List<string>();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(config.Json);
        }
        catch (JsonException ex)
        {
            return [$"{config.File}: not valid JSON ({ex.Message})"];
        }
        using (doc)
        {
            var root = doc.RootElement;
            errors.AddRange(UnknownKeys(config.File, root, SystemKeys, "field"));
            var slug = Text(root, "system");
            errors.AddRange(CheckSlug(config.File, slug, seen));
            errors.AddRange(CheckPlatform(config.File, slug, Text(root, "platform"), readPlatform));
            errors.AddRange(Items(root, "connectors").SelectMany(c => CheckConnector(config.File, slug, c)));
            errors.AddRange(CheckOverrides(config.File, root));
            if (root.TryGetProperty("active", out var active) && active.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                errors.Add($"{config.File}: active must be true or false");
            }
            errors.AddRange(CredentialLiterals(config.File, root));
        }
        return errors;
    }

    private static IEnumerable<string> CheckSlug(string file, string slug, HashSet<string> seen)
    {
        if (!IsSlug(slug))
        {
            yield return $"{file}: system must be a lower-case slug";
        }
        else if (!seen.Add(slug))
        {
            yield return $"{file}: system '{slug}' is declared twice";
        }
        if (Path.GetFileName(file) != $"{slug}.system.json")
        {
            yield return $"{file}: file name must be '{slug}.system.json'";
        }
    }

    private static IEnumerable<string> CheckPlatform(string file, string slug, string platform, Func<string, string?> readPlatform)
    {
        var json = platform.Length == 0 ? null : readPlatform(platform);
        if (json is null)
        {
            yield return $"{file}: platform file '{platform}' not found";
            yield break;
        }
        var platformSlug = PlatformSlug(json);
        if (platformSlug != slug)
        {
            yield return $"{file}: platform file '{platform}' is for system '{platformSlug}', not '{slug}'";
        }
    }

    private static string PlatformSlug(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, PlatformJson);
            return Text(doc.RootElement, "systemSlug");
        }
        catch (JsonException)
        {
            return "(invalid JSON)";
        }
    }

    private static IEnumerable<string> CheckConnector(string file, string slug, JsonElement connector)
    {
        var id = Text(connector, "id");
        var label = $"{file}: connector '{id}'";
        foreach (var error in UnknownKeys(label, connector, ConnectorKeys, "field"))
        {
            yield return error;
        }
        if (!Enum.TryParse<ConnectorKind>(Text(connector, "kind"), ignoreCase: false, out var kind) || !ConnectorInstanceCatalog.ExtraKinds.Contains(kind))
        {
            yield return $"{label}: unknown connector type '{Text(connector, "kind")}'";
        }
        if (!id.EndsWith($":{slug}", StringComparison.Ordinal))
        {
            yield return $"{label}: id must end with ':{slug}'";
        }
        var needsWebhook = kind is ConnectorKind.GitHub or ConnectorKind.Octopus;
        foreach (var error in CheckSecret(label, connector, "credentialSecret", required: true).Concat(CheckSecret(label, connector, "webhookSecret", needsWebhook)))
        {
            yield return error;
        }
    }

    private static IEnumerable<string> CheckSecret(string label, JsonElement connector, string field, bool required)
    {
        var value = Text(connector, field);
        if (value.Length == 0)
        {
            return required ? [$"{label}: {field} is required"] : [];
        }
        return IsSecretReference(value) ? [] : [$"{label}: {field} must be a Key Vault secret reference, not a value"];
    }

    private static IEnumerable<string> CheckOverrides(string file, JsonElement root)
    {
        if (!root.TryGetProperty("overrides", out var overrides))
        {
            return [];
        }
        return overrides.ValueKind != JsonValueKind.Object
            ? [$"{file}: overrides must be an object"]
            : UnknownKeys(file, overrides, OverrideKeys, "override")
                .Concat(CheckMinutes(file, overrides, "healthWindowMinutes"))
                .Concat(CheckMinutes(file, overrides, "correlationWindowMinutes"));
    }

    /// <summary>A window override is a whole number of minutes from 1 to 1440 (a day).</summary>
    private static IEnumerable<string> CheckMinutes(string file, JsonElement overrides, string key)
        => !overrides.TryGetProperty(key, out var value) || (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var minutes) && minutes is >= 1 and <= 1440)
            ? []
            : [$"{file}: overrides.{key} must be a whole number of minutes from 1 to 1440"];

    private static IEnumerable<string> CredentialLiterals(string file, JsonElement root)
        => HoldsCredential(root.GetRawText()) ? [$"{file}: holds a credential value; use a Key Vault secret reference"] : [];

    /// <summary>A lower-case slug: letters, digits and '-', not starting with '-'.</summary>
    private static bool IsSlug(string value)
        => value.Length > 0 && value[0] != '-' && !value.AsSpan().ContainsAnyExcept(SlugCharacters);

    /// <summary><c>https://{vault}.vault.azure.net/secrets/{name}</c>: vault 3-24 of [a-z0-9-], name 1-127 of [A-Za-z0-9-].</summary>
    private static bool IsSecretReference(string value)
    {
        const string scheme = "https://";
        var suffix = value.IndexOf(VaultSuffix, StringComparison.Ordinal);
        if (!value.StartsWith(scheme, StringComparison.Ordinal) || suffix < 0)
        {
            return false;
        }
        var vault = value.AsSpan(scheme.Length, suffix - scheme.Length);
        var name = value.AsSpan(suffix + VaultSuffix.Length);
        return vault.Length is >= 3 and <= 24 && !vault.ContainsAnyExcept(SlugCharacters)
            && name.Length is >= 1 and <= 127 && !name.ContainsAnyExcept(SecretNameCharacters);
    }

    private static bool HoldsCredential(string text)
        => CredentialMarkers.Any(m => text.Contains(m, StringComparison.Ordinal)) || OctopusApiKey(text);

    /// <summary>Octopus API keys are "API-" followed by at least 20 upper-case letters or digits.</summary>
    private static bool OctopusApiKey(string text)
    {
        for (var at = text.IndexOf("API-", StringComparison.Ordinal); at >= 0; at = text.IndexOf("API-", at + 4, StringComparison.Ordinal))
        {
            var run = text.AsSpan(at + 4).IndexOfAnyExcept(KeyCharacters);
            if ((run < 0 ? text.Length - at - 4 : run) >= 20)
            {
                return true;
            }
        }
        return false;
    }

    private static IEnumerable<string> UnknownKeys(string label, JsonElement element, HashSet<string> allowed, string what)
        => element.ValueKind != JsonValueKind.Object
            ? [$"{label}: must be an object"]
            : element.EnumerateObject().Where(p => !allowed.Contains(p.Name)).Select(p => $"{label}: unknown {what} '{p.Name}'");

    private static List<JsonElement> Items(JsonElement root, string name)
        => root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array ? [.. array.EnumerateArray()] : [];

    private static string Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
