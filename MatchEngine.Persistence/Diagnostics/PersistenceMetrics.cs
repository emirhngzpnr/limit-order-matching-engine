using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MatchEngine.Persistence.Diagnostics;

internal static class PersistenceMetrics
{
    internal const string MeterName = "MatchEngine.Persistence";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Histogram<double> OperationDuration =
        Meter.CreateHistogram<double>(
            name: "matchengine.persistence.operation.duration",
            unit: "s",
            description: "Kalıcı kayıt veya idempotency işleminin tamamlanma süresi.");

    internal static void RecordOperation(
        string operation,
        string outcome,
        TimeSpan duration)
    {
        var tags = new TagList
        {
            { "operation", operation },
            { "outcome", outcome }
        };

        OperationDuration.Record(
            duration.TotalSeconds,
            tags);
    }
}
