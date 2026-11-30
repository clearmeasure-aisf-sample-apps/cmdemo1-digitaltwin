using DigitalTwin.Core.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DigitalTwin.Octopus;

public static class OctopusServiceCollectionExtensions
{
    public static IServiceCollection AddTwinOctopus(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpClient();
        services.Configure<OctopusOptions>(opts =>
        {
            opts.Url = FirstNonEmpty(configuration["OCTOPUS_URL"], configuration["Twin:OctopusUrl"], opts.Url);
            opts.ApiKey = FirstNonEmpty(configuration["OCTOPUS_API_KEY"], configuration["Twin:OctopusApiKey"]);
            opts.WebhookSecret = FirstNonEmpty(configuration["WEBHOOK_SECRET"], configuration["Twin:WebhookSecret"]);
            opts.StepDetailsLookbackHours = IntOr(configuration["Twin:Octopus:StepDetails:LookbackHours"], opts.StepDetailsLookbackHours);
            opts.StepDetailsMaxTasksPerPoll = IntOr(configuration["Twin:Octopus:StepDetails:MaxTasksPerPoll"], opts.StepDetailsMaxTasksPerPoll);
        });
        services.AddSingleton<IOctopusSyncService, OctopusSyncService>();
        services.AddSingleton<ISourceReconciler, OctopusReconciler>();
        services.AddSingleton<IPipelineShapeSource, OctopusPipelineShapeSource>();
        return services;
    }

    private static int IntOr(string? value, int fallback)
        => int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : fallback;

    private static string FirstNonEmpty(params string?[] candidates)
        => candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? string.Empty;
}
