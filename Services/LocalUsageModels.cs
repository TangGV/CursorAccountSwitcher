namespace CursorAccountSwitcher.Services;

/// <summary>从本地会话日志解析出来的单个额度窗口（仅 Codex rollout 落盘）。</summary>
public sealed class LocalQuotaWindow
{
    /// <summary>窗口短标签，如 "5h"、"7d"。</summary>
    public string Label { get; set; } = "";

    /// <summary>窗口总分钟数。</summary>
    public int WindowMinutes { get; set; }

    /// <summary>剩余百分比（0~100）。</summary>
    public int RemainingPercent { get; set; }

    /// <summary>已用百分比（0~100）。</summary>
    public int UsedPercent { get; set; }

    /// <summary>重置时间戳（Unix 秒），0 表示未知。</summary>
    public long ResetsAtUnix { get; set; }
}

/// <summary>某个 Codex 账号最近一次本地记录的额度信息。</summary>
public sealed class LocalQuotaSnapshot
{
    public List<LocalQuotaWindow> Windows { get; set; } = new();

    public string? PlanType { get; set; }

    public string? CreditsBalance { get; set; }

    public bool Unlimited { get; set; }

    /// <summary>这条本地日志记录的 UTC Unix 秒。</summary>
    public long ObservedAtUnix { get; set; }
}

/// <summary>Token 消耗计数器（纯离线本地解析）。</summary>
public sealed class LocalTokenCounters
{
    public long Total { get; set; }
    public long Input { get; set; }
    public long CachedInput { get; set; }
    public long Output { get; set; }
    public long Reasoning { get; set; }

    public void Add(long total, long input, long cached, long output, long reasoning)
    {
        if (total > 0) Total += total;
        if (input > 0) Input += input;
        if (cached > 0) CachedInput += cached;
        if (output > 0) Output += output;
        if (reasoning > 0) Reasoning += reasoning;
    }

    public LocalTokenCounters Clone() => new()
    {
        Total = Total,
        Input = Input,
        CachedInput = CachedInput,
        Output = Output,
        Reasoning = Reasoning,
    };
}

public sealed record DailyTokenPoint(
    string Date,
    long Total,
    long Input,
    long CachedInput,
    long Output,
    long Reasoning);

/// <summary>给前端卡片和详情弹窗使用的纯离线用量汇总。</summary>
public sealed record AccountUsageSummary(
    LocalQuotaSnapshot? Quota,
    string? QuotaNote,
    long TodayTokens,
    long WeekTokens,
    long AllTimeTokens,
    LocalTokenCounters TodayBreakdown,
    LocalTokenCounters AllTimeBreakdown,
    IReadOnlyList<DailyTokenPoint> DailyHistory,
    bool IsShared,
    string SourceNote);
