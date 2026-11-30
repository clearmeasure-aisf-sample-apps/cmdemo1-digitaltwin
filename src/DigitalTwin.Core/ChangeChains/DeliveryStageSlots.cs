using DigitalTwin.Core.Hierarchy;

namespace DigitalTwin.Core.ChangeChains;

/// <summary>
/// Maps the platform's delivery stages onto the chain's three delivery slots: the first stage, an optional middle stage and
/// production (the last). On cmdemo1 those are tdd, uat and prod. The system is always passed in (#79).
/// </summary>
public static class DeliveryStageSlots
{
    public static ChainStageKind? KindOf(PlatformDefinition platform, string? stageName)
    {
        var names = platform.DeliveryStageNames;
        var index = names.ToList().FindIndex(n => string.Equals(n, stageName, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return null;
        }

        return index == names.Count - 1 ? ChainStageKind.Prod : index == 0 ? ChainStageKind.Tdd : ChainStageKind.Uat;
    }

    public static IReadOnlyList<ChainStageKind> Kinds(PlatformDefinition platform) => platform.DeliveryStageNames.Select(n => KindOf(platform, n)!.Value).ToList();

    /// <summary>The middle stage when the platform has three, else null.</summary>
    public static string? MiddleStage(PlatformDefinition platform) => platform.DeliveryStageNames.Count == 3 ? platform.DeliveryStageNames[1] : null;
}
