namespace MatchEngine.Runtime;

public sealed class EngineCheckpointOptions
{
    // Zero disables new checkpoint creation; recovery can still use existing checkpoints.
    public int EveryCommands { get; set; } = 1000;
}
