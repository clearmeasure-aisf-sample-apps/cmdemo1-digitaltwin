using System.Text;
using DigitalTwin.Api.Auth;
using DigitalTwin.Api.Platform;
using DigitalTwin.Application.Connectors;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Api.Endpoints;

/// <summary>
/// Webhook receivers only authenticate, wrap the raw body and durably capture it. Processing happens in the
/// intake processor. 200 is returned only after the capture transaction committed; failures return 503 so the
/// sender redelivers.
/// </summary>
public static partial class WebhookEndpoints
{
    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to durably capture {Source} webhook; returning 503 for redelivery")]
    private static partial void LogCaptureFailed(ILogger logger, Exception ex, EventSourceKind source);

    public static void MapWebhookEndpoints(this WebApplication app)
    {
        app.MapPost("/hooks/github", HandleGitHubAsync);
        app.MapPost("/hooks/octopus", HandleOctopusAsync);
        // One route per connector instance (#78), e.g. /hooks/octopus:contoso. The literal routes above and below win by route
        // precedence (literal segments outrank parameters); a bare 'github' or 'octopus' never reaches this handler.
        app.MapPost("/hooks/{instanceId}", HandleInstanceAsync);
        app.MapMethods("/hooks/azure", ["OPTIONS"], HandleAzureOptions);
        app.MapPost("/hooks/azure", HandleAzureAsync);
    }

    private static async Task<IResult> HandleGitHubAsync(
        HttpContext context,
        ConnectorHost host,
        PlatformDefinition platform,
        IOptions<TwinHostOptions> options,
        IIntakePublisher intake,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        var rawBytes = await ReadRawBodyAsync(context.Request, ct);
        var signature = context.Request.Headers["X-Hub-Signature-256"].FirstOrDefault();
        if (!WebhookSignatureVerifier.VerifyGitHubSignature(rawBytes, signature, options.Value.WebhookSecret))
        {
            host.RecordWebhookRejection($"github:{platform.SystemSlug}", "webhook signature does not match this connector");
            return Results.Unauthorized();
        }

        return await CaptureAsync(context, intake, loggerFactory, EventSourceKind.GitHub, IntakeKind.GitHubWebhook, rawBytes, timeProvider, ct);
    }

    private static async Task<IResult> HandleInstanceAsync(
        string instanceId,
        HttpContext context,
        ConnectorInstanceCatalog catalog,
        ConnectorHost host,
        IConfiguration configuration,
        IOptions<TwinHostOptions> options,
        IIntakePublisher intake,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        var instance = catalog.Find(instanceId);
        if (instance is null || instance.Kind is not (ConnectorKind.GitHub or ConnectorKind.Octopus))
        {
            return Results.NotFound(new { error = $"No connector instance '{instanceId}' receives webhooks here; Azure uses /hooks/azure." });
        }

        // Default instances keep the twin's webhook secret; an extra instance verifies with its own.
        var secret = instance.IsDefault ? options.Value.WebhookSecret : ConnectorInstancesConfiguration.Secret(configuration, instance.WebhookSecret) ?? string.Empty;
        if (string.IsNullOrEmpty(secret))
        {
            host.RecordWebhookRejection(instance.Id, "webhook secret is not configured for this connector");
            return Results.Unauthorized();
        }

        var rawBytes = await ReadRawBodyAsync(context.Request, ct);
        var verified = instance.Kind == ConnectorKind.GitHub
            ? WebhookSignatureVerifier.VerifyGitHubSignature(rawBytes, context.Request.Headers["X-Hub-Signature-256"].FirstOrDefault(), secret)
            : WebhookSignatureVerifier.VerifySharedSecret(OctopusSecret(context), secret);
        if (!verified)
        {
            host.RecordWebhookRejection(instance.Id, "webhook signature or secret does not match this connector");
            return Results.Unauthorized();
        }

        var (source, kind) = instance.Kind == ConnectorKind.GitHub
            ? (EventSourceKind.GitHub, IntakeKind.GitHubWebhook)
            : (EventSourceKind.Octopus, IntakeKind.OctopusWebhook);
        return await CaptureAsync(context, intake, loggerFactory, source, kind, rawBytes, timeProvider, ct, instance.IsDefault ? null : instance);
    }

    private static string? OctopusSecret(HttpContext context)
        => context.Request.Headers["X-Webhook-Secret"].FirstOrDefault()
            ?? context.Request.Headers.Authorization.FirstOrDefault()
            ?? context.Request.Query["token"].FirstOrDefault();

    private static async Task<IResult> HandleOctopusAsync(
        HttpContext context,
        ConnectorHost host,
        PlatformDefinition platform,
        IOptions<TwinHostOptions> options,
        IIntakePublisher intake,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        if (!WebhookSignatureVerifier.VerifySharedSecret(OctopusSecret(context), options.Value.WebhookSecret))
        {
            host.RecordWebhookRejection($"octopus:{platform.SystemSlug}", "webhook secret does not match this connector");
            return Results.Unauthorized();
        }

        var rawBytes = await ReadRawBodyAsync(context.Request, ct);
        return await CaptureAsync(context, intake, loggerFactory, EventSourceKind.Octopus, IntakeKind.OctopusWebhook, rawBytes, timeProvider, ct);
    }

    private static IResult HandleAzureOptions(HttpContext context)
    {
        var origin = context.Request.Headers["WebHook-Request-Origin"].FirstOrDefault() ?? "*";
        context.Response.Headers["WebHook-Allowed-Origin"] = origin;
        context.Response.Headers["WebHook-Allowed-Rate"] = "*";
        return Results.Ok();
    }

    private static async Task<IResult> HandleAzureAsync(
        HttpContext context,
        IOptions<TwinHostOptions> options,
        IIntakePublisher intake,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        var rawBytes = await ReadRawBodyAsync(context.Request, ct);
        var rawJson = Encoding.UTF8.GetString(rawBytes);

        // The Event Grid subscription handshake is answered synchronously and is not an observation.
        var validation = AzureEventNormalizer.NormalizeEventGridWebhook(rawJson, timeProvider.GetUtcNow()).ValidationResponse;
        if (!string.IsNullOrWhiteSpace(validation))
        {
            return Results.Ok(new { validationResponse = validation });
        }

        if (!string.IsNullOrWhiteSpace(options.Value.WebhookSecret))
        {
            var provided = context.Request.Headers["X-Webhook-Secret"].FirstOrDefault()
                ?? context.Request.Query["token"].FirstOrDefault();
            if (!WebhookSignatureVerifier.VerifySharedSecret(provided, options.Value.WebhookSecret))
            {
                return Results.Unauthorized();
            }
        }

        return await CaptureAsync(context, intake, loggerFactory, EventSourceKind.Azure, IntakeKind.AzureWebhook, rawBytes, timeProvider, ct);
    }

    private static async Task<IResult> CaptureAsync(
        HttpContext context,
        IIntakePublisher intake,
        ILoggerFactory loggerFactory,
        EventSourceKind source,
        IntakeKind kind,
        byte[] rawBytes,
        TimeProvider timeProvider,
        CancellationToken ct,
        ConnectorInstanceDefinition? extraInstance = null)
    {
        // The connector header is the twin's own: a sender's copy is dropped, and only an extra instance's route sets it.
        var headers = context.Request.Headers
            .Where(h => !h.Key.Equals(IntakeSystemResolver.ConnectorHeader, StringComparison.OrdinalIgnoreCase)
                && !h.Key.Equals(IntakeSystemResolver.SystemHeader, StringComparison.OrdinalIgnoreCase))
            .Select(h => new KeyValuePair<string, string?>(h.Key, h.Value.ToString()));
        if (extraInstance is not null)
        {
            // The system is recorded at receipt, so a later replay normalizes with it even if the instance is removed from configuration.
            headers = headers
                .Append(new KeyValuePair<string, string?>(IntakeSystemResolver.ConnectorHeader, extraInstance.Id))
                .Append(new KeyValuePair<string, string?>(IntakeSystemResolver.SystemHeader, extraInstance.SystemId));
        }
        var raw = RawIntakeEvent.ForWebhook(source, kind, Encoding.UTF8.GetString(rawBytes), headers, timeProvider.GetUtcNow());
        try
        {
            var receipt = await intake.CaptureAsync(raw, ct);
            return Results.Ok(new { captured = true, rawEventId = receipt.RawEventId, dedupeKey = raw.DedupeKey });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogCaptureFailed(loggerFactory.CreateLogger("WebhookIntake"), ex, source);
            return Results.Problem("Event could not be durably captured; please redeliver.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<byte[]> ReadRawBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await request.Body.CopyToAsync(ms, ct);
        return ms.ToArray();
    }
}
