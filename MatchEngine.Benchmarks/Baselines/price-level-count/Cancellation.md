```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
AMD Ryzen 7 7435HS 3.10GHz, 1 CPU, 16 logical and 8 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  DefaultJob : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3


```
| Method                          | PriceLevels | Mean      | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|-------------------------------- |------------ |----------:|---------:|---------:|-------:|-------:|----------:|
| **CancelAtBestPriceAndRestoreBook** | **1**           |  **65.58 ns** | **0.515 ns** | **0.481 ns** | **0.0134** | **0.0026** |     **112 B** |
| **CancelAtBestPriceAndRestoreBook** | **10**          |  **68.26 ns** | **1.065 ns** | **0.996 ns** | **0.0134** | **0.0004** |     **112 B** |
| **CancelAtBestPriceAndRestoreBook** | **100**         |  **75.53 ns** | **0.756 ns** | **0.707 ns** | **0.0134** |      **-** |     **112 B** |
| **CancelAtBestPriceAndRestoreBook** | **1000**        | **136.82 ns** | **1.336 ns** | **1.184 ns** | **0.0286** |      **-** |     **240 B** |
