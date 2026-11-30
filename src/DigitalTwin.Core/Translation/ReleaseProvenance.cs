namespace DigitalTwin.Core.Translation;

/// <summary>
/// Which commit a release version was built from, per system and pipeline: the "release → commit" link the change chain
/// already uses (Octopus release build information). An input to the pure translator, so it never reads the store (ADR-050).
/// </summary>
public sealed record ReleaseProvenance(string SystemId, string PipelineId, string Version, string Commit);
