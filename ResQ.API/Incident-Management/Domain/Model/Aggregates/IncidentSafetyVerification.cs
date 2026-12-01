using ResQ.API.Incident_Management.Domain.Model.ValueObjects;

namespace ResQ.API.Incident_Management.Domain.Model.Aggregates;

public class IncidentSafetyVerification
{
    public Guid Id { get; private set; }
    public IncidentId IncidentId { get; private set; } = null!;
    public int VerifiedByUserId { get; private set; }
    public bool Safe { get; private set; }
    public string Reason { get; private set; } = string.Empty;
    public Guid? DeviceId { get; private set; }
    public Guid? MeasurementId { get; private set; }
    public decimal? MeasuredValue { get; private set; }
    public DateTimeOffset? MeasuredAt { get; private set; }
    public string? RuleSnapshot { get; private set; }

    /// <summary>Rule that produced the original risk detection. Kept as evidence even after it is superseded.</summary>
    public Guid? LinkedRuleId { get; private set; }

    /// <summary>True when the linked rule was no longer active and the currently active rules were evaluated instead.</summary>
    public bool LinkedRuleSuperseded { get; private set; }

    /// <summary>Comma-separated ids of the rules the fresh measurement was evaluated against.</summary>
    public string? EvaluatedRuleIds { get; private set; }
    public DateTimeOffset VerifiedAt { get; private set; }

    protected IncidentSafetyVerification() { }

    public static IncidentSafetyVerification Create(
        Guid incidentId, int userId, bool safe, string reason, Guid? deviceId,
        Guid? measurementId, decimal? measuredValue, DateTimeOffset? measuredAt, string? ruleSnapshot,
        Guid? linkedRuleId = null, bool linkedRuleSuperseded = false, IEnumerable<Guid>? evaluatedRuleIds = null)
    {
        var evaluated = evaluatedRuleIds?.ToList();
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Verification reason is required.");
        return new IncidentSafetyVerification
        {
            Id = Guid.NewGuid(), IncidentId = new IncidentId(incidentId), VerifiedByUserId = userId, Safe = safe,
            Reason = reason.Trim(), DeviceId = deviceId, MeasurementId = measurementId,
            MeasuredValue = measuredValue, MeasuredAt = measuredAt, RuleSnapshot = ruleSnapshot,
            LinkedRuleId = linkedRuleId, LinkedRuleSuperseded = linkedRuleSuperseded,
            EvaluatedRuleIds = evaluated is { Count: > 0 } ? string.Join(',', evaluated) : null,
            VerifiedAt = DateTimeOffset.UtcNow
        };
    }
}
