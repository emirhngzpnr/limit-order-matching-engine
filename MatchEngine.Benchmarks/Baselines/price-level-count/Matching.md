```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
AMD Ryzen 7 7435HS 3.10GHz, 1 CPU, 16 logical and 8 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  DefaultJob : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3


```
| Method                       | PriceLevels | Mean     | Error   | StdDev  | Gen0   | Gen1   | Allocated |
|----------------------------- |------------ |---------:|--------:|--------:|-------:|-------:|----------:|
| **MatchBestPriceAndRestoreBook** | **1**           | **131.2 ns** | **2.26 ns** | **2.11 ns** | **0.0486** | **0.0095** |     **408 B** |
| **MatchBestPriceAndRestoreBook** | **10**          | **133.4 ns** | **1.78 ns** | **1.66 ns** | **0.0525** | **0.0014** |     **440 B** |
| **MatchBestPriceAndRestoreBook** | **100**         | **147.6 ns** | **2.50 ns** | **2.34 ns** | **0.0582** |      **-** |     **488 B** |
| **MatchBestPriceAndRestoreBook** | **1000**        | **230.7 ns** | **2.56 ns** | **2.27 ns** | **0.0792** |      **-** |     **664 B** |
