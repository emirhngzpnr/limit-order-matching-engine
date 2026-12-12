```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
AMD Ryzen 7 7435HS 3.10GHz, 1 CPU, 16 logical and 8 physical cores
.NET SDK 11.0.100
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3

Job=ShortRun  Toolchain=InProcessEmitToolchain  IterationCount=3  
LaunchCount=1  WarmupCount=3  

```
| Method                 | WaitingOrders | Mean     | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|----------------------- |-------------- |---------:|---------:|---------:|-------:|-------:|----------:|
| **MatchBuyAndRestoreBook** | **100**           | **168.0 ns** | **258.5 ns** | **14.17 ns** | **0.0486** | **0.0014** |     **408 B** |
| **MatchBuyAndRestoreBook** | **1000**          | **185.5 ns** | **529.8 ns** | **29.04 ns** | **0.0486** | **0.0095** |     **408 B** |
