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

    private static readonly Histogram<double> RecoveryDuration = Meter.CreateHistogram<double>(
        "matchengine.recovery.duration", "s", "Journal recovery duration, including checkpoint selection and replay.");

    internal static void RecordRecovery(string mode, string outcome, TimeSpan duration) =>
        RecoveryDuration.Record(duration.TotalSeconds, new TagList { { "mode", mode }, { "outcome", outcome } });
}
