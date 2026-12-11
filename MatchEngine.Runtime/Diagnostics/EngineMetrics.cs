using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MatchEngine.Runtime.Diagnostics;

internal static class EngineMetrics
{
    internal const string MeterName = "MatchEngine.Runtime";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> ProcessedRequests =
        Meter.CreateCounter<long>(
            name: "matchengine.requests.processed",
            unit: "{request}",
            description: "İşlenmesi tamamlanan istek sayısı.");

    private static readonly Counter<long> AdmissionRejections =
        Meter.CreateCounter<long>(
            name: "matchengine.requests.admission.rejected",
            unit: "{request}",
            description: "Kuyruğa kabul edilmeden yoğunluk nedeniyle reddedilen istek sayısı.");

    internal static void RecordAdmissionRejected(string requestType, string reason)
    {
        var tags = new TagList
        {
            { "request.type", requestType },
            { "reason", reason }
        };
        AdmissionRejections.Add(1, tags);
    }

    private static readonly Histogram<double> ProcessingDuration =
        Meter.CreateHistogram<double>(
            name: "matchengine.request.processing.duration",
            unit: "s",
            description: "Kuyruktan alınan isteğin işlenme süresi.");

    private static readonly Histogram<double> WaitingDuration =
    Meter.CreateHistogram<double>(
        name: "matchengine.request.wait.duration",
        unit: "s",
        description:
            "İsteğin oluşturulmasından işlemeye alınmasına kadar geçen süre.");

    internal static void RecordProcessing(
        string requestType,
        string outcome,
        TimeSpan duration)
    {
        var tags = new TagList
        {
            { "request.type", requestType },
            { "outcome", outcome }
        };

        ProcessedRequests.Add(1, tags);

        ProcessingDuration.Record(
            duration.TotalSeconds,
            tags);
    }

    internal static void RecordWaiting(
    string requestType,
    TimeSpan duration)
    {
        var tags = new TagList
    {
        { "request.type", requestType }
    };

        WaitingDuration.Record(
            duration.TotalSeconds,
            tags);
    }
}
