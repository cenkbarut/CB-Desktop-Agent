using System.Collections.Concurrent;
using System.Diagnostics;
using CBDesktopAgent.Core.Models;

namespace CBDesktopAgent.Core.Orchestration;

/// <summary>
/// Collects real latency, resource, and success metrics and computes Mean, Median, and P95 statistics.
/// </summary>
public sealed class MetricsCollector
{
    private readonly ConcurrentDictionary<string, List<double>> _samples = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private int _tasksTotal;
    private int _tasksSucceeded;
    private int _escalationsToTerra;
    private int _takeoverEvents;
    private int _recoveries;

    public void RecordMs(string metricName, double valueMs)
    {
        if (string.IsNullOrWhiteSpace(metricName) || double.IsNaN(valueMs) || double.IsInfinity(valueMs) || valueMs < 0)
            return;
        lock (_lock)
        {
            var list = _samples.GetOrAdd(metricName, _ => new List<double>());
            list.Add(valueMs);
            if (list.Count > 500) list.RemoveAt(0);
        }
    }

    public void RecordTaskOutcome(bool succeeded)
    {
        Interlocked.Increment(ref _tasksTotal);
        if (succeeded) Interlocked.Increment(ref _tasksSucceeded);
    }

    public void RecordEscalation() => Interlocked.Increment(ref _escalationsToTerra);
    public void RecordTakeover() => Interlocked.Increment(ref _takeoverEvents);
    public void RecordRecovery() => Interlocked.Increment(ref _recoveries);

    public double TaskSuccessRate => _tasksTotal == 0 ? 0.0 : (double)_tasksSucceeded / _tasksTotal;
    public int TotalTasks => _tasksTotal;
    public int EscalationsToTerra => _escalationsToTerra;
    public int TakeoverEvents => _takeoverEvents;
    public int Recoveries => _recoveries;

    public LatencyStats GetStats(string metricName)
    {
        double[] arr;
        lock (_lock)
        {
            if (!_samples.TryGetValue(metricName, out var list) || list.Count == 0)
                return new LatencyStats { MetricName = metricName };
            arr = list.OrderBy(x => x).ToArray();
        }

        double mean = arr.Average();
        double median = arr.Length % 2 == 1
            ? arr[arr.Length / 2]
            : (arr[arr.Length / 2 - 1] + arr[arr.Length / 2]) / 2.0;
        int p95Idx = Math.Clamp((int)Math.Ceiling(arr.Length * 0.95) - 1, 0, arr.Length - 1);
        int p99Idx = Math.Clamp((int)Math.Ceiling(arr.Length * 0.99) - 1, 0, arr.Length - 1);

        return new LatencyStats
        {
            MetricName = metricName,
            SampleCount = arr.Length,
            MeanMs = Math.Round(mean, 1),
            MedianMs = Math.Round(median, 1),
            P95Ms = Math.Round(arr[p95Idx], 1),
            P99Ms = Math.Round(arr[p99Idx], 1),
            MinMs = Math.Round(arr[0], 1),
            MaxMs = Math.Round(arr[^1], 1)
        };
    }

    public List<LatencyStats> GetAllStats()
    {
        string[] keys;
        lock (_lock) keys = _samples.Keys.OrderBy(k => k).ToArray();
        return keys.Select(GetStats).ToList();
    }

    public static (double WorkingSetMb, double PrivateMb, TimeSpan TotalCpu) CaptureProcessResources()
    {
        using var proc = Process.GetCurrentProcess();
        return (
            Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
            Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 1),
            proc.TotalProcessorTime
        );
    }
}
