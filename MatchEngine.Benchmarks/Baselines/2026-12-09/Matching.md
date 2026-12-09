```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
AMD Ryzen 7 7435HS 3.10GHz, 1 CPU, 16 logical and 8 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  DefaultJob : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3


```
| Method                 | WaitingOrders | Mean       | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|----------------------- |-------------- |-----------:|---------:|---------:|-------:|-------:|----------:|
| **MatchBuyAndRestoreBook** | **100**           |   **648.0 ns** |  **7.42 ns** |  **6.94 ns** | **0.0916** | **0.0010** |     **768 B** |
| **MatchBuyAndRestoreBook** | **1000**          | **4,056.3 ns** | **33.05 ns** | **29.30 ns** | **0.0916** | **0.0076** |     **768 B** |
