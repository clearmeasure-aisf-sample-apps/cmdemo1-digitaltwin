namespace DigitalTwin.Octopus;

public sealed class OctopusOptions
{
    public string Url { get; set; } = "https://clearmeasure.octopus.app";
    public string ApiKey { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>How far back finished deployments get their step details read (#82).</summary>
    public int StepDetailsLookbackHours { get; set; } = 6;

    /// <summary>At most this many task details per poll, newest first.</summary>
    public int StepDetailsMaxTasksPerPoll { get; set; } = 10;
}
