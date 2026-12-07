using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.Translation;

namespace DigitalTwin.Core.Intake;

/// <summary>
/// Keeps the journal small: a source payload larger than <see cref="MaxChars"/> is replaced by a stub naming its size and
/// hash, because the raw intake table already keeps the original (compressed). The one reader of a journaled payload is
/// the domain translation, through <see cref="ObservedFactKeys"/> (run, job and step names, pull request, times, resource
/// id, metrics), so the stub carries those keys, read from the original payload before it is dropped; otherwise every
/// large GitHub build fact would translate without its step names, build id, pull request and durations.
/// State observations keep their payload: read models and time travel are folded from it.
/// </summary>
public static class JournalPayload
{
    public const int MaxChars = 4096;

    /// <summary>Name of the stub member that carries the <see cref="FactKeys"/> read from the dropped payload.</summary>
    public const string KeysMember = "keys";

    private static readonly JsonSerializerOptions StubOptions = new(IntakeJson.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static ObservedEvent Bound(ObservedEvent ev)
    {
        if (StateObservations.IsStateEvent(ev) || ev.PayloadJson.Length <= MaxChars)
        {
            return ev;
        }
        var bytes = Encoding.UTF8.GetBytes(ev.PayloadJson);
        var keys = ObservedFactKeys.Extract(ev);
        ev.PayloadJson = JsonSerializer.Serialize(new
        {
            omitted = true,
            reason = "source payload kept in the raw intake table",
            sourceEventId = ev.SourceEventId,
            bytes = bytes.Length,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            keys = keys == FactKeys.None ? null : keys
        }, StubOptions);
        return ev;
    }
}
