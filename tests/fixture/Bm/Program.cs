using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;

BenchmarkSwitcher.FromAssembly(typeof(SumBench).Assembly).Run(args);

[MemoryDiagnoser]
public class SumBench
{
    private readonly int[] data = Enumerable.Range(0, 1000).ToArray();

    [Benchmark]
    public int Sum()
    {
        var sum = 0;
        foreach (var value in data) sum += value;
        return sum;
    }

    [Benchmark]
    public int Linq() => data.Sum();
}
