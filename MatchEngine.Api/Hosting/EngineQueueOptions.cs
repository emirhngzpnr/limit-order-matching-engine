namespace MatchEngine.Api.Hosting;

public sealed class EngineQueueOptions
{
    public int Capacity { get; set; } = 1000;
    public TimeSpan AdmissionTimeout { get; set; } = TimeSpan.FromMilliseconds(250);
}
