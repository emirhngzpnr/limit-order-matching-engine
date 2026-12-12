using System.Diagnostics;
using OpenTelemetry;

namespace MatchEngine.Api.Telemetry;

// Keep route templates/status, never export concrete order URLs or request payloads.
public sealed class SafeTraceProcessor : BaseProcessor<Activity>
{
    private static readonly string[] RemovedTags =
    ["url.full", "url.path", "url.query", "http.url", "http.target",
     "client.address", "network.peer.address", "user_agent.original"];

    public override void OnEnd(Activity activity)
    {
        foreach (var tag in RemovedTags)
            activity.SetTag(tag, null);
    }
}
