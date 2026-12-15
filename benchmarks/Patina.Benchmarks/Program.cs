using BenchmarkDotNet.Running;

BenchmarkSwitcher.FromAssembly(typeof(Patina.Benchmarks.RentalBenchmarks).Assembly).Run(args);
