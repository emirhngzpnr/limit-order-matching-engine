using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MatchEngine.Persistence.Diagnostics;

internal static class MatchingDiagnostics
{
    internal const string Name = "MatchEngine.Matching";
    internal static readonly ActivitySource Activities = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "matchengine.matching.duration", "s", "Order book Submit only; excludes append, result persistence and checkpoints.");
    internal static void Record(string side, string outcome, TimeSpan duration) => Duration.Record(
        duration.TotalSeconds, new TagList { { "side", side }, { "outcome", outcome } });
}
