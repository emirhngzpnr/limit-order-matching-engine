```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
AMD Ryzen 7 7435HS 3.10GHz, 1 CPU, 16 logical and 8 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  DefaultJob : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3


```
| Method                   | WaitingOrders | Mean     | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|------------------------- |-------------- |---------:|---------:|---------:|-------:|-------:|----------:|
| **CancelHeadAndRestoreBook** | **100**           | **60.50 ns** | **0.697 ns** | **0.618 ns** | **0.0134** | **0.0004** |     **112 B** |
| CancelTailAndRestoreBook | 100           | 52.98 ns | 0.587 ns | 0.521 ns | 0.0134 |      - |     112 B |
| **CancelHeadAndRestoreBook** | **1000**          | **66.96 ns** | **0.676 ns** | **0.633 ns** | **0.0134** | **0.0026** |     **112 B** |
| CancelTailAndRestoreBook | 1000          | 53.19 ns | 0.500 ns | 0.468 ns | 0.0134 |      - |     112 B |
