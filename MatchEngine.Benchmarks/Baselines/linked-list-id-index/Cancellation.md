```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
AMD Ryzen 7 7435HS 3.10GHz, 1 CPU, 16 logical and 8 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  DefaultJob : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3


```
| Method                   | WaitingOrders | Mean      | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|------------------------- |-------------- |----------:|---------:|---------:|-------:|-------:|----------:|
| **CancelHeadAndRestoreBook** | **100**           | **106.84 ns** | **1.836 ns** | **1.627 ns** | **0.0430** | **0.0012** |     **360 B** |
| CancelTailAndRestoreBook | 100           |  96.21 ns | 1.531 ns | 1.432 ns | 0.0430 |      - |     360 B |
| **CancelHeadAndRestoreBook** | **1000**          | **118.81 ns** | **1.257 ns** | **1.115 ns** | **0.0430** | **0.0086** |     **360 B** |
| CancelTailAndRestoreBook | 1000          |  94.75 ns | 1.870 ns | 1.749 ns | 0.0430 |      - |     360 B |
