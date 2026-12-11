using BenchmarkDotNet.Running;

BenchmarkSwitcher.FromAssembly(typeof(Patina.Benchmarks.ScratchBenchmarks).Assembly).Run(args);
