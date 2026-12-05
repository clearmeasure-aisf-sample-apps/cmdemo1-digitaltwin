using DigitalTwin.Core.Intake;
using DigitalTwin.Application.Connectors;
using DigitalTwin.Application.Services;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Systems;
using DigitalTwin.Azure;
using DigitalTwin.GitHub;
using DigitalTwin.Octopus;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Api.Platform;

/// <summary>Registers the configured extra connector instances (#78) next to the four defaults.</summary>
public static class ConnectorInstanceRegistration
{
    public static IServiceCollection AddExtraConnectorInstances(this IServiceCollection services, ConnectorInstanceCatalog catalog, SystemRegistry registry, IConfiguration configuration)
    {
        services.AddSingleton(catalog);
        services.AddSingleton<IntakeSystemResolver>();
        foreach (var extra in catalog.Extras.Where(e => e.Kind == ConnectorKind.Octopus))
        {
            var system = registry.Find(extra.SystemId)!;
            var apiKey = ConnectorInstancesConfiguration.Secret(configuration, extra.CredentialSecret) ?? string.Empty;
            services.AddSingleton<ITwinConnector>(sp =>
            {
                var defaults = sp.GetRequiredService<IOptions<OctopusOptions>>().Value;
                var instanceOptions = Options.Create(new OctopusOptions
                {
                    Url = system.Octopus.Url,
                    ApiKey = apiKey,
                    StepDetailsLookbackHours = defaults.StepDetailsLookbackHours,
                    StepDetailsMaxTasksPerPoll = defaults.StepDetailsMaxTasksPerPoll
                });
                var sync = ActivatorUtilities.CreateInstance<OctopusSyncService>(sp, instanceOptions, system, new OctopusInstanceScope(extra.Id));
                return new OctopusConnector(sync, sp.GetRequiredService<IDriftReconciliation>(), sp.GetRequiredService<IOptions<PollingOptions>>(), system, extra);
            });
        }
        foreach (var extra in catalog.Extras.Where(e => e.Kind == ConnectorKind.Azure))
        {
            var system = registry.Find(extra.SystemId)!;
            var instanceOptions = Options.Create(AzureCredentialSecret.ToOptions(
                ConnectorInstancesConfiguration.Secret(configuration, extra.CredentialSecret), system.Azure.SubscriptionId));
            services.AddSingleton<ITwinConnector>(sp =>
            {
                var sync = ActivatorUtilities.CreateInstance<AzureSyncService>(sp, instanceOptions, system, new AzureInstanceScope(extra.Id));
                return new AzureConnector(sync, sp.GetRequiredService<IDriftReconciliation>(), sp.GetRequiredService<IOptions<PollingOptions>>(), system, extra);
            });
        }
        foreach (var extra in catalog.Extras.Where(e => e.Kind == ConnectorKind.GitHub))
        {
            var system = registry.Find(extra.SystemId)!;
            var instanceOptions = Options.Create(new GitHubOptions { Token = ConnectorInstancesConfiguration.Secret(configuration, extra.CredentialSecret) ?? string.Empty });
            services.AddSingleton<ITwinConnector>(sp =>
            {
                var client = ActivatorUtilities.CreateInstance<GitHubApiClient>(sp, instanceOptions, system);
                var sync = ActivatorUtilities.CreateInstance<GitHubSyncService>(sp, client, instanceOptions, system);
                return new GitHubConnector(new GitHubInstanceSync(sync, new GitHubInstanceScope(extra.Id)), client, NoDriftReconciliation.Instance,
                    sp.GetRequiredService<IOptions<PollingOptions>>(), system, extra);
            });
        }
        return services;
    }
}
