using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MatchEngine.Persistence.Diagnostics;

internal static class PersistenceMetrics
{
    internal const string MeterName = "MatchEngine.Persistence";

    private static readonly Meter Meter = new(MeterName);
    internal static readonly ActivitySource Activities = new(MeterName);
    internal static void CompleteActivity(Activity? activity, string outcome)
    {
        activity?.SetTag("outcome", outcome);
        if (outcome == "error") activity?.SetStatus(ActivityStatusCode.Error);
    }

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

    private static readonly Histogram<double> CheckpointDuration = Meter.CreateHistogram<double>(
        "matchengine.checkpoint.duration", "s", "Complete checkpoint export, serialization and durable save duration.");

    internal static void RecordCheckpoint(string outcome, TimeSpan duration) =>
        CheckpointDuration.Record(duration.TotalSeconds, new TagList { { "outcome", outcome } });

    private static readonly Histogram<double> RecoveryDuration = Meter.CreateHistogram<double>(
        "matchengine.recovery.duration", "s", "Journal recovery duration, including checkpoint selection and replay.");

    internal static void RecordRecovery(string mode, string outcome, TimeSpan duration) =>
        RecoveryDuration.Record(duration.TotalSeconds, new TagList { { "mode", mode }, { "outcome", outcome } });
}
