```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
AMD Ryzen 7 7435HS 3.10GHz, 1 CPU, 16 logical and 8 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  DefaultJob : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3


```
| Method                 | WaitingOrders | Mean       | Error     | StdDev    | Gen0   | Gen1   | Allocated |
|----------------------- |-------------- |-----------:|----------:|----------:|-------:|-------:|----------:|
| **MatchBuyAndRestoreBook** | **100**           |   **828.5 ns** |  **16.61 ns** |  **18.46 ns** | **0.0992** | **0.0029** |     **832 B** |
| **MatchBuyAndRestoreBook** | **1000**          | **6,012.1 ns** | **110.86 ns** | **256.93 ns** | **0.0992** | **0.0153** |     **832 B** |
