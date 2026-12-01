using ResQ.API.Risk_Detection.Domain.Model.Commands;
using ResQ.API.Risk_Detection.Domain.Model.Queries;
using ResQ.API.Risk_Detection.Domain.Services;

namespace ResQ.API.Risk_Detection.Interfaces.ACL;

/// <summary>
/// Implementation of the Anti-Corruption Layer facade for Risk Detection.
/// </summary>
public class RiskDetectionContextFacade(
    IRiskDetectionCommandService riskDetectionCommandService,
    IRiskDetectionQueryService riskDetectionQueryService) : IRiskDetectionContextFacade
{
    public async Task<RiskEvaluationOutcome> EvaluateMeasurementAsync(
        Guid organizationId,
        Guid measurementId,
        Guid deviceId,
        string variableType,
        decimal value,
        DateTimeOffset measuredAt)
    {
        var command = new EvaluateMeasurementCommand(organizationId, measurementId, deviceId, variableType, value, measuredAt);
        var result = await riskDetectionCommandService.Handle(command);

        return new RiskEvaluationOutcome(
            result.RiskDetections.Select(detection => detection.Id).ToList(),
            result.GeneratedAlertIds,
            result.GeneratedIncidentIds);
    }

    public async Task<RiskDetectionSource?> GetDetectionSourceAsync(Guid organizationId, Guid riskDetectionId)
    {
        var detection = await riskDetectionQueryService.Handle(
            new GetRiskDetectionEvidenceQuery(organizationId, riskDetectionId));
        var latest = detection?.Evidence.OrderByDescending(evidence => evidence.MeasuredAt).FirstOrDefault();
        return latest is null
            ? null
            : new RiskDetectionSource(detection!.Id, latest.DeviceId, latest.VariableType, detection.LastEvidenceAt);
    }
}
