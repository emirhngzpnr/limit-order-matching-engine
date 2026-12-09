```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26300.9974)
AMD Ryzen 7 7435HS 3.10GHz, 1 CPU, 16 logical and 8 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  DefaultJob : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3


```
| Method                 | Mean     | Error    | StdDev   | Median   | Gen0   | Allocated |
|----------------------- |---------:|---------:|---------:|---------:|-------:|----------:|
| CreateBookAndSubmitBuy | 83.14 ns | 5.204 ns | 15.35 ns | 78.96 ns | 0.0573 |     480 B |
