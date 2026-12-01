using Microsoft.Extensions.Options;
using ResQ.API.Alert_Management.Domain.Model.Aggregates;
using ResQ.API.Connectivity_Management.Interfaces.ACL;
using ResQ.API.Monitoring.Domain.Model.Queries;
using ResQ.API.Monitoring.Domain.Services;
using ResQ.API.Risk_Detection.Domain.Model.ValueObjects;
using ResQ.API.Risk_Detection.Interfaces.ACL;

namespace ResQ.API.Alert_Management.Application.Internal.QueryServices;

/// <summary>
/// Derives whether an alert still represents a current risk. Alerts are immutable historical events;
/// their operational status is computed from the condition that raised them, never stored or rewritten:
/// <list type="bullet">
/// <item>Risk alerts are CLEARED once the evidence device reported the same variable after the last
/// evidence without satisfying the rule again; while no newer reading exists they stay ACTIVE.</item>
/// <item>Disconnection alerts are CLEARED once the sensor is ONLINE again.</item>
/// <item>Alerts without a resolvable source are ACTIVE only during the correlation window.</item>
/// </list>
/// </summary>
public class AlertOperationalStatusService(
    IRiskDetectionContextFacade riskDetectionContextFacade,
    IMonitoringQueryService monitoringQueryService,
    IConnectivityContextFacade connectivityContextFacade,
    IOptions<RiskDetectionSettings> riskSettings)
{
    public const string Active = "ACTIVE";
    public const string Cleared = "CLEARED";
    private const string ConnectivityPrefix = "CONNECTIVITY-";

    public async Task<IReadOnlyDictionary<Guid, string>> ResolveAsync(IEnumerable<Alert> alerts, DateTimeOffset now)
    {
        var byDetection = new Dictionary<string, string>();
        var result = new Dictionary<Guid, string>();
        foreach (var alert in alerts)
        {
            var key = $"{alert.OrganizationId}|{alert.Context.RiskDetectionId}";
            if (!byDetection.TryGetValue(key, out var status))
            {
                status = await ResolveAsync(alert, now);
                byDetection[key] = status;
            }
            result[alert.Id] = status;
        }
        return result;
    }

    public async Task<string> ResolveAsync(Alert alert, DateTimeOffset now)
    {
        var source = alert.Context.RiskDetectionId;

        if (source.StartsWith(ConnectivityPrefix, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(source[ConnectivityPrefix.Length..], out var sensorId))
        {
            var connection = await connectivityContextFacade.GetSensorConnectionStatusAsync(alert.OrganizationId, sensorId);
            return connection == "ONLINE" ? Cleared : Active;
        }

        if (Guid.TryParse(source, out var detectionId))
        {
            var detection = await riskDetectionContextFacade.GetDetectionSourceAsync(alert.OrganizationId, detectionId);
            if (detection is not null)
            {
                var newer = await monitoringQueryService.Handle(new GetDeviceMeasurementHistoryQuery(
                    alert.OrganizationId, detection.DeviceId, detection.LastEvidenceAt, now, 50));
                var conditionStopped = newer.Any(measurement =>
                    measurement.MeasuredAt > detection.LastEvidenceAt &&
                    string.Equals(measurement.VariableType, detection.VariableType, StringComparison.OrdinalIgnoreCase));
                return conditionStopped ? Cleared : Active;
            }
        }

        return now - alert.Context.DetectedAt <= riskSettings.Value.CorrelationWindow ? Active : Cleared;
    }
}
