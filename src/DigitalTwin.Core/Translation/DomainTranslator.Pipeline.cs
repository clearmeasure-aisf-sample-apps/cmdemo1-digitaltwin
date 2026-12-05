using DigitalTwin.Core.Hierarchy;

namespace DigitalTwin.Core.Translation;

public static partial class DomainTranslator
{
    private sealed partial class Session
    {
        // ---------------- Pipeline shape (#80) ----------------

        private static (DomainEvent, string) PipelineShape(TranslationInput input, PlatformDefinition system, string ruleId)
        {
            var fact = input.Fact;
            var logical = $"pipeline-shape:{fact.SourceEventId}";
            return (Base(input, system, ruleId, DomainEventTypes.PipelineShapeChanged, logical) with
            {
                Title = $"{system.SystemSlug}: {fact.Summary}",
                Outcome = "changed"
            }, logical);
        }
    }
}
