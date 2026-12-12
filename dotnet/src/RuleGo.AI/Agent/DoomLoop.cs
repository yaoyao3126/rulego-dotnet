using System.Security.Cryptography;
using RuleGo.AI.Utils;
namespace RuleGo.AI.Agent;

/// <summary>
/// Spots an agent repeating the same tool call to no effect: the same arguments after failures, or with a result that does not change.
/// The warnings are returned as text for the model (Go: utils/doomloop).
/// </summary>
public sealed class DoomLoopDetector
{
    private const int HistorySize = 20, RepeatThreshold = 3, StrongThreshold = 5, FailThreshold = 5;
    private static readonly ContextKey<DoomLoopDetector> Key = new("doomLoopDetector");
    private readonly Lock _lock = new();
    private readonly List<(string Tool, string ArgsHash, bool Failed, string ResultKey)> _history = [];

    public static Context With(Context ctx, DoomLoopDetector d) => Key.With(ctx, d);
    public static DoomLoopDetector? Of(Context ctx) => Key.Get(ctx);

    /// <summary>JSON object arguments re-serialized with sorted keys, so key order does not make calls differ; other text as is (trimmed).</summary>
    public static string NormalizeArgsKeyOrder(string args)
    {
        args = args.Trim();
        if (args.Length == 0) return args;
        return GoJson.TryParse(args, out var v) && v is Dict d ? GoJson.Serialize(d) : args;
    }

    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    /// <summary>A warning when this call repeats an earlier one to no effect (the caller then skips it), else "".</summary>
    public string BeforeCall(string tool, string args)
    {
        var hash = Hash(NormalizeArgsKeyOrder(args));
        lock (_lock)
        {
            int total = 0, failed = 0, sameKey = 0;
            string? lastSuccessKey = null;
            for (var i = _history.Count - 1; i >= 0 && i >= _history.Count - HistorySize; i--)
            {
                var e = _history[i];
                if (e.Tool != tool || e.ArgsHash != hash) continue;
                total++;
                if (e.Failed) { failed++; continue; }
                if (lastSuccessKey is null) { lastSuccessKey = e.ResultKey; sameKey = 1; }
                else if (e.ResultKey == lastSuccessKey) sameKey++;
            }
            var basis = failed >= 2 ? failed : 0;
            if (sameKey >= 2 && total > basis) basis = total;
            var count = basis + 1;
            if (count < RepeatThreshold) return "";
            return count >= StrongThreshold
                ? $"工具 {tool} 已用相同参数调用 {count} 次，之前的温和提醒未奏效。请立即：1) 放弃当前思路；2) 简述你在做什么、为什么失败；3) 换完全不同的方法或参数，或向用户求助。继续重复相同调用将导致任务失败结束。"
                : $"工具 {tool} 已用相同参数调用 {count} 次（失败重试或结果无变化，重复无新信息）。请换用其他方法/参数，或等环境变化后再试。";
        }
    }

    /// <summary>Records the call; returns a warning after a run of failures, else "".</summary>
    public string AfterCall(string tool, string args, bool failed, string result)
    {
        var entry = (tool, Hash(NormalizeArgsKeyOrder(args)), failed, Hash(result));
        lock (_lock)
        {
            _history.Add(entry);
            if (_history.Count > HistorySize) _history.RemoveRange(0, _history.Count - HistorySize);
            var failRun = 0;
            for (var i = _history.Count - 1; i >= 0 && _history[i].Failed; i--) failRun++;
            return failRun >= FailThreshold ? $"⚠️ Doom-loop: 已连续 {failRun} 次工具调用失败。停止猜测，按 systematic-debugging：完整阅读错误信息、定位根因后再重试。" : "";
        }
    }
}

/// <summary>Rough token counts and per-tool call metrics (Go: utils/token).</summary>
public static class TokenEstimator
{
    /// <summary>CJK ideographs count half a token each, other bytes a quarter, plus one.</summary>
    public static int Estimate(string text)
    {
        if (text.Length == 0) return 0;
        var cjk = 0;
        foreach (var r in text.EnumerateRunes()) if (r.Value is >= 0x4E00 and <= 0x9FFF) cjk++;
        return cjk / 2 + (Encoding.UTF8.GetByteCount(text) - cjk) / 4 + 1;
    }

    public static int EstimateMessages(IEnumerable<string> messages)
    {
        var (total, n) = (0, 0);
        foreach (var m in messages) { total += Estimate(m); n++; }
        return total + n * 4;
    }
}

public sealed record ToolMetrics(string Name, long CallCount, long TotalTimeMs, long AvgTimeMs, long ErrorCount, long LastUsed, long InputTokens, long OutputTokens);

public sealed class MetricsCollector
{
    private sealed class Entry { public long Calls, TotalMs, Errors, LastUsed, In, Out; }
    private readonly ConcurrentDictionary<string, Entry> _metrics = new();

    public void Record(string tool, long durationMs, int inputTokens, int outputTokens, bool hasError)
    {
        var m = _metrics.GetOrAdd(tool, _ => new Entry());
        lock (m)
        {
            m.Calls++; m.TotalMs += durationMs; m.In += inputTokens; m.Out += outputTokens;
            if (hasError) m.Errors++;
            m.LastUsed = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
    }

    private static ToolMetrics Snapshot(string name, Entry m)
    {
        lock (m) return new(name, m.Calls, m.TotalMs, m.Calls == 0 ? 0 : m.TotalMs / m.Calls, m.Errors, m.LastUsed, m.In, m.Out);
    }

    public Dictionary<string, ToolMetrics> GetMetrics() => _metrics.ToDictionary(kv => kv.Key, kv => Snapshot(kv.Key, kv.Value));
    public ToolMetrics? Get(string tool) => _metrics.TryGetValue(tool, out var m) ? Snapshot(tool, m) : null;
    public void Reset() => _metrics.Clear();
}
