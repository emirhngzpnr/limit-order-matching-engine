using BenchmarkDotNet.Running;
using MatchEngine.Benchmarks;

BenchmarkSwitcher
    .FromAssembly(typeof(EmptyBookBenchmarks).Assembly)
    .Run(args);