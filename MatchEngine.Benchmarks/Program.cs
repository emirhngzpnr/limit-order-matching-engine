using BenchmarkDotNet.Running;
using MatchEngine.Benchmarks;

if (args is ["--checkpoint-study", var reportPath])
{
    await CheckpointStudy.RunAsync(reportPath);
    return;
}

BenchmarkSwitcher
    .FromAssembly(typeof(EmptyBookBenchmarks).Assembly)
    .Run(args);
