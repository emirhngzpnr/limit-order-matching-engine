```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
AMD Ryzen 7 7435HS 3.10GHz, 1 CPU, 16 logical and 8 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  DefaultJob : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3


```
| Method                 | Mean     | Error    | StdDev   | Median   | Gen0   | Gen1   | Allocated |
|----------------------- |---------:|---------:|---------:|---------:|-------:|-------:|----------:|
| CreateBookAndSubmitBuy | 81.82 ns | 1.680 ns | 4.366 ns | 80.10 ns | 0.0918 | 0.0001 |     768 B |
