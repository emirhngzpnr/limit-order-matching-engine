using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MatchEngine.Runtime.Diagnostics;

internal static class EngineMetrics
{
    // Register instruments at queue construction, even before the first request.
    static EngineMetrics() { }

    internal const string MeterName = "MatchEngine.Runtime";

    private static readonly Meter Meter = new(MeterName);
    internal static readonly ActivitySource Activities = new(MeterName);
    private static readonly ObservableGauge<long> QueueDepth = Meter.CreateObservableGauge(
        "matchengine.queue.depth", () => EngineGaugeState.Observe("depth"), "{request}", "Buffered requests, excluding the active request and admission waiters.");
    private static readonly ObservableGauge<long> PendingAdmissions = Meter.CreateObservableGauge(
        "matchengine.queue.pending_admissions", () => EngineGaugeState.Observe("pending"), "{request}", "Callers waiting for channel admission.");
    private static readonly ObservableGauge<long> QueueCapacity = Meter.CreateObservableGauge(
        "matchengine.queue.capacity", () => EngineGaugeState.Observe("capacity"), "{request}");
    private static readonly ObservableGauge<long> ActiveOrders = Meter.CreateObservableGauge(
        "matchengine.book.active_orders", () => EngineGaugeState.ObserveSides(false), "{order}");
    private static readonly ObservableGauge<long> ActiveLevels = Meter.CreateObservableGauge(
        "matchengine.book.active_price_levels", () => EngineGaugeState.ObserveSides(true), "{level}");
    internal static EngineGaugeState RegisterQueue(Func<int> depth, Func<int> pending, int capacity) =>
        EngineGaugeState.Register(depth, pending, capacity);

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
