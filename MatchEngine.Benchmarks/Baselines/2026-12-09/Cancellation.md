```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
AMD Ryzen 7 7435HS 3.10GHz, 1 CPU, 16 logical and 8 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  DefaultJob : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3


```
| Method                   | WaitingOrders | Mean        | Error     | StdDev    | Gen0   | Gen1   | Allocated |
|------------------------- |-------------- |------------:|----------:|----------:|-------:|-------:|----------:|
| **CancelHeadAndRestoreBook** | **100**           |    **76.80 ns** |  **1.528 ns** |  **1.570 ns** | **0.0430** | **0.0005** |     **360 B** |
| CancelTailAndRestoreBook | 100           |   203.15 ns |  4.044 ns |  6.975 ns | 0.0429 |      - |     360 B |
| **CancelHeadAndRestoreBook** | **1000**          |   **193.24 ns** |  **3.739 ns** |  **3.672 ns** | **0.0429** | **0.0045** |     **360 B** |
| CancelTailAndRestoreBook | 1000          | 1,641.37 ns | 13.850 ns | 12.955 ns | 0.0420 |      - |     360 B |
