using DigitalTwin.Core.Configuration;
using DigitalTwin.Core.Systems;
using DigitalTwin.Application.Configuration;
using DigitalTwin.Application.Pipelines;
using DigitalTwin.Application.Connectors;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Application.Intake;
using DigitalTwin.Application.Services;
using DigitalTwin.Application.Workers;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Projections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DigitalTwin.Application;

public static class ApplicationServiceCollectionExtensions
{
    public static IServiceCollection AddTwinApplication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(TimeProvider.System);
        services.Configure<PollingOptions>(configuration.GetSection("Twin"));

        services.AddSingleton<ObservedEventIntake>();
        services.AddSingleton<StateObservationPublisher>();
        services.AddSingleton<ProjectionGate>();
        services.AddSingleton<ProjectionBaselineSeeder>();
        services.AddSingleton<DriftReconciliationService>();
        services.AddSingleton<IDriftReconciliation>(sp => sp.GetRequiredService<DriftReconciliationService>());
        services.AddSingleton<TwinTimeTravel>();
        services.Configure<ReconciliationOptions>(configuration.GetSection("Twin:Reconciliation"));
        services.AddSingleton<ReconciliationService>();
        services.AddHostedService<ReconciliationHostedService>();
        services.Configure<TwinConfigOptions>(configuration.GetSection("Twin:Config"));
        services.AddSingleton<SystemLifecycle>();
        services.AddSingleton<TwinOverrides>();
        services.AddSingleton<TwinConfigReconciler>();
        services.AddHostedService<TwinConfigHostedService>();
        services.Configure<AlertRuleOptions>(configuration.GetSection("Twin:Alerts"));
        services.AddSingleton<AlertService>();
        services.AddHostedService<AlertHostedService>();
        services.AddHostedService<StorageReadoutHostedService>();
        services.AddSingleton<TwinQueryService>();
        services.AddSingleton<SystemViews>();
        services.AddSingleton<SystemQueryService>();
        services.AddSingleton<DomainEventQueryService>();

        services.AddSingleton<IntakeEventApplier>();
        services.AddSingleton<IIntakeEventApplier>(sp => sp.GetRequiredService<IntakeEventApplier>());
        services.Configure<RetentionOptions>(configuration.GetSection("Twin:Retention"));
        services.Configure<JournalRetentionOptions>(configuration.GetSection("Twin:JournalRetention"));
        services.AddSingleton<JournalRetentionService>();
        services.Configure<StorageOptions>(configuration.GetSection("Twin:Storage"));
        services.AddSingleton<StorageReadout>();
        services.AddSingleton<MaintenanceLock>();
        services.AddSingleton<RawIntakeHistory>();
        services.AddSingleton<RawIntakeRetentionService>();
        services.Configure<IndexSheddingOptions>(configuration.GetSection("Twin:IndexShedding"));
        services.TryAddSingleton<IRawIntakeIndexMaintenance, NoRawIntakeIndexMaintenance>();
        services.AddSingleton<RawIntakeIndexShedder>();
        services.AddHostedService<RawIntakeRetentionHostedService>();
        services.AddSingleton<RebuildPreflight>();
        services.AddSingleton<BoundedReplayCheck>();
        services.AddSingleton<IntakeRebuildService>();
        services.AddSingleton<FollowUpRefreshScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<FollowUpRefreshScheduler>());

        // Connector instances (#78): today's sources for the observed system; per-instance configuration follows.
        services.AddSingleton<ITwinConnector, GitHubConnector>();
        services.AddSingleton<ITwinConnector, OctopusConnector>();
        services.AddSingleton<ITwinConnector, AzureConnector>();
        services.AddSingleton<ITwinConnector, ProbeConnector>();
        services.AddSingleton<ConnectorHost>();
        services.TryAddSingleton(new PipelineBaselineCatalog([]));
        services.TryAddSingleton<IPipelineShapeChangeSink, JournalPipelineShapeChangeSink>();
        services.AddSingleton<PipelineShapeService>();
        services.AddHostedService<PipelineShapeDiscoveryService>();
        services.AddSingleton<IBackfillCoordinator, BackfillCoordinator>();
        services.AddSingleton<HistoryBackfillWindow>();
        services.AddSingleton<HistoryBackfillService>();
        services.AddHostedService<TwinPollingHostedService>();
        return services;
    }
}
