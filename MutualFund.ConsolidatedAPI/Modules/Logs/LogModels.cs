namespace MutualFund.ConsolidatedAPI.Modules.Logs;

public sealed class ApiRequestLogEntry
{
    public string TraceId { get; init; } = string.Empty;
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public string Level { get; init; } = "Information";
    public string Method { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string? QueryString { get; init; }
    public int StatusCode { get; init; }
    public int DurationMs { get; init; }
    public string? ActorUserId { get; init; }
    public string? ActorName { get; init; }
    public string? TargetInvestorUserId { get; init; }
    public string? ErrorCode { get; init; }
    public string? Message { get; init; }
    public string? ExceptionDetail { get; init; }
}

public sealed class ActivityAuditLogEntry
{
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public string ActionType { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string? ActorUserId { get; init; }
    public string? ActorName { get; init; }
    public string? TargetUserId { get; init; }
    public string? TargetUserName { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? MetadataJson { get; init; }
    public string? IpAddress { get; init; }
    public bool IsSuccess { get; init; } = true;
}

public sealed class LogMemberOptionDto
{
    public string UserId { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string PanNumber { get; set; } = string.Empty;
    public string RoleName { get; set; } = string.Empty;
    public string Relation { get; set; } = string.Empty;
}

public sealed class ApiRequestLogDto
{
    public long Id { get; set; }
    public string TraceId { get; set; } = string.Empty;
    public DateTime TimestampUtc { get; set; }
    public string TimestampIst { get; set; } = string.Empty;
    public string Level { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string? QueryString { get; set; }
    public int StatusCode { get; set; }
    public int DurationMs { get; set; }
    public string? ActorUserId { get; set; }
    public string? ActorName { get; set; }
    public string? TargetInvestorUserId { get; set; }
    public string? TargetInvestorName { get; set; }
    public string? ErrorCode { get; set; }
    public string? Message { get; set; }
    public string? ExceptionDetail { get; set; }
}

public sealed class ApiLogsResponseDto
{
    public List<ApiRequestLogDto> Items { get; set; } = new();
    public int TotalCount { get; set; }
    public int ErrorCount { get; set; }
    public int WarningCount { get; set; }
    public int AvgDurationMs { get; set; }
}

public sealed class ActivityAuditLogDto
{
    public long Id { get; set; }
    public DateTime TimestampUtc { get; set; }
    public string TimestampIst { get; set; } = string.Empty;
    public string ActionType { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string? ActorUserId { get; set; }
    public string? ActorName { get; set; }
    public string? TargetUserId { get; set; }
    public string? TargetUserName { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string? IpAddress { get; set; }
    public bool IsSuccess { get; set; }
}

public sealed class ActivityLogsResponseDto
{
    public List<ActivityAuditLogDto> Items { get; set; } = new();
    public int TotalCount { get; set; }
    public int AuthCount { get; set; }
    public int OrderCount { get; set; }
    public int AdminCount { get; set; }
}

public sealed class JobExecutionLogViewDto
{
    public int Id { get; set; }
    public string JobName { get; set; } = string.Empty;
    public string StartedAtIst { get; set; } = string.Empty;
    public string? CompletedAtIst { get; set; }
    public bool IsSuccess { get; set; }
    public string? ErrorMessage { get; set; }
    public double ElapsedSeconds { get; set; }
    public string? Details { get; set; }
}

public sealed class SystemOrderCorrectionLogDto
{
    public int Id { get; set; }
    public int? OrderId { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public string ActionType { get; set; } = string.Empty;
    public string AdminUserId { get; set; } = string.Empty;
    public string AdminName { get; set; } = string.Empty;
    public string? InvestorUserId { get; set; }
    public string? InvestorName { get; set; }
    public string ChangeSummary { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string CreatedAtIst { get; set; } = string.Empty;
}

public sealed class SystemLogsResponseDto
{
    public List<SystemOrderCorrectionLogDto> CorrectionLogs { get; set; } = new();
    public List<JobExecutionLogViewDto> JobLogs { get; set; } = new();
    public int CorrectionTotal { get; set; }
    public int JobTotal { get; set; }
    public int FailedJobCount { get; set; }
}

internal static class LogTimeHelper
{
    private static readonly TimeZoneInfo IstZone = ResolveIstZone();

    private static TimeZoneInfo ResolveIstZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
        catch
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
            catch { return TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromHours(5.5), "India Standard Time", "India Standard Time"); }
        }
    }

    public static string FormatUtcAsIst(DateTime utc)
    {
        var normalized = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        var ist = TimeZoneInfo.ConvertTimeFromUtc(normalized, IstZone);
        return ist.ToString("dd MMM yyyy, hh:mm:ss tt", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string FormatLocalOrUtcAsIst(DateTime dt)
    {
        if (dt.Kind == DateTimeKind.Utc)
            return FormatUtcAsIst(dt);
        if (dt.Kind == DateTimeKind.Local)
            return FormatUtcAsIst(dt.ToUniversalTime());
        // JobExecutionLog StartedAt is stored as UTC DateTime from DateTime.UtcNow
        return FormatUtcAsIst(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
    }

    public static (DateTime? FromUtc, DateTime? ToExclusiveUtc) ToUtcRangeFromIstDates(
        DateTime? fromDateIst,
        DateTime? toDateIst)
    {
        var offset = TimeSpan.FromHours(5.5);
        DateTime? fromUtc = fromDateIst.HasValue ? fromDateIst.Value.Date.Subtract(offset) : null;
        DateTime? toExclusiveUtc = toDateIst.HasValue ? toDateIst.Value.Date.AddDays(1).Subtract(offset) : null;
        return (fromUtc, toExclusiveUtc);
    }

    public static string? Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return value.Length <= maxLen ? value : value[..maxLen];
    }
}
