using Dapper;
using Microsoft.Extensions.Configuration;
using MutualFund.Auth.Domain.Enums;
using MutualFund.Investment.Application.Orders.Commands;
using MySqlConnector;

namespace MutualFund.ConsolidatedAPI.Modules.Logs;

/// <summary>
/// Queries API request logs, member activity audit logs, order correction logs,
/// and background job logs with member scoping for the Logs viewer.
/// </summary>
public sealed class LogsQueryService
{
    private readonly string _connString;
    private readonly bool _readOnlyDbMode;
    private readonly AppLogQueue? _logQueue;

    public LogsQueryService(IConfiguration configuration, AppLogQueue? logQueue = null)
    {
        _connString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");
        _readOnlyDbMode = configuration.GetValue<bool>("Database:ReadOnlyMode");
        _logQueue = logQueue;
    }

    private static async Task<bool> TableExistsAsync(MySqlConnection conn, string tableName, CancellationToken ct)
    {
        var hit = await conn.QueryFirstOrDefaultAsync<int?>(new CommandDefinition(@"
            SELECT 1
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = @TableName
            LIMIT 1",
            new { TableName = tableName },
            cancellationToken: ct));
        return hit.HasValue;
    }

    public async Task<List<LogMemberOptionDto>> GetFamilyMembersAsync(CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(_connString);
        await conn.OpenAsync(ct);

        var rows = await conn.QueryAsync<MemberSqlRow>(new CommandDefinition(@"
            SELECT u.Id AS UserId,
                   TRIM(CONCAT(COALESCE(u.FirstName, ''), ' ', COALESCE(u.LastName, ''))) AS FullName,
                   COALESCE(u.Email, '') AS Email,
                   COALESCE(u.PanNumber, '') AS PanNumber,
                   u.Role AS RoleInt,
                   CASE WHEN EXISTS (SELECT 1 FROM familygroups fg WHERE fg.HeadUserId = u.Id) THEN 0
                        ELSE fm.RelationshipType
                   END AS RelationInt,
                   COALESCE(fm.DisplayLabel, '') AS DisplayLabel
            FROM users u
            LEFT JOIN familymembers fm ON fm.UserId = u.Id
            WHERE u.ApprovalStatus = 1
              AND u.IsActive = 1
              AND LOWER(COALESCE(u.Email, '')) <> 'demo@amfinav.com'
            ORDER BY u.Role DESC, u.CreatedAt ASC",
            cancellationToken: ct));

        return rows.Select(r =>
        {
            var roleName = Enum.IsDefined(typeof(UserRole), r.RoleInt)
                ? ((UserRole)r.RoleInt).ToString()
                : "User";

            var relation = string.Empty;
            if (!string.IsNullOrWhiteSpace(r.DisplayLabel))
            {
                relation = r.DisplayLabel.Trim();
            }
            else if (r.RelationInt.HasValue && Enum.IsDefined(typeof(FamilyRelationshipType), r.RelationInt.Value))
            {
                relation = ((FamilyRelationshipType)r.RelationInt.Value).ToString();
            }

            return new LogMemberOptionDto
            {
                UserId = r.UserId,
                FullName = string.IsNullOrWhiteSpace(r.FullName) ? r.Email : r.FullName,
                Email = r.Email,
                PanNumber = r.PanNumber,
                RoleName = roleName,
                Relation = relation
            };
        }).ToList();
    }

    public async Task<ApiLogsResponseDto> GetApiLogsAsync(
        string? memberUserId = null,
        string? level = null,
        string? search = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int limit = 150,
        CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(_connString);
        await conn.OpenAsync(ct);

        var safeLimit = Math.Clamp(limit, 10, 500);
        var memberIds = await ResolveMemberIdentifiersAsync(conn, memberUserId, ct);
        var nameLookup = await LoadMemberNameLookupAsync(conn, ct);
        var (fromUtc, toExclusiveUtc) = LogTimeHelper.ToUtcRangeFromIstDates(fromDate, toDate);

        if (!_readOnlyDbMode)
        {
            await AppLogSchemaHelper.EnsureTablesAsync(conn, ct);
        }
        else if (!await TableExistsAsync(conn, "apirequestlogs", ct))
        {
            return QueryBufferedApiLogs(memberIds, nameLookup, level, search, fromUtc, toExclusiveUtc, safeLimit);
        }

        var clauses = new List<string>();
        var dp = new DynamicParameters();

        if (memberIds.Count > 0)
        {
            clauses.Add("(ActorUserId IN @MemberIds OR TargetInvestorUserId IN @MemberIds)");
            dp.Add("MemberIds", memberIds);
        }

        if (!string.IsNullOrWhiteSpace(level) && !string.Equals(level, "All", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(level, "Error", StringComparison.OrdinalIgnoreCase))
                clauses.Add("(Level = 'Error' OR StatusCode >= 500)");
            else if (string.Equals(level, "Warning", StringComparison.OrdinalIgnoreCase))
                clauses.Add("(Level = 'Warning' OR (StatusCode >= 400 AND StatusCode < 500))");
            else if (string.Equals(level, "Info", StringComparison.OrdinalIgnoreCase) || string.Equals(level, "Information", StringComparison.OrdinalIgnoreCase))
                clauses.Add("(Level = 'Information' AND StatusCode < 400)");
        }

        if (fromUtc.HasValue)
        {
            clauses.Add("TimestampUtc >= @FromUtc");
            dp.Add("FromUtc", fromUtc.Value);
        }

        if (toExclusiveUtc.HasValue)
        {
            clauses.Add("TimestampUtc < @ToUtc");
            dp.Add("ToUtc", toExclusiveUtc.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            clauses.Add("(Path LIKE @Q OR TraceId LIKE @Q OR COALESCE(ErrorCode, '') LIKE @Q OR COALESCE(Message, '') LIKE @Q OR COALESCE(ActorName, '') LIKE @Q)");
            dp.Add("Q", $"%{search.Trim()}%");
        }

        dp.Add("Limit", safeLimit);
        var whereSql = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;

        var rows = (await conn.QueryAsync<ApiLogSqlRow>(new CommandDefinition($@"
            SELECT Id, TraceId, TimestampUtc, Level, Method, Path, QueryString, StatusCode, DurationMs,
                   ActorUserId, ActorName, TargetInvestorUserId, ErrorCode, Message, ExceptionDetail
            FROM apirequestlogs
            {whereSql}
            ORDER BY TimestampUtc DESC, Id DESC
            LIMIT @Limit", dp, cancellationToken: ct))).ToList();

        var items = rows.Select(r => new ApiRequestLogDto
        {
            Id = r.Id,
            TraceId = r.TraceId,
            TimestampUtc = DateTime.SpecifyKind(r.TimestampUtc, DateTimeKind.Utc),
            TimestampIst = LogTimeHelper.FormatUtcAsIst(r.TimestampUtc),
            Level = r.Level,
            Method = r.Method,
            Path = r.Path,
            QueryString = r.QueryString,
            StatusCode = r.StatusCode,
            DurationMs = r.DurationMs,
            ActorUserId = r.ActorUserId,
            ActorName = ResolveDisplayName(r.ActorName, r.ActorUserId, nameLookup),
            TargetInvestorUserId = r.TargetInvestorUserId,
            TargetInvestorName = ResolveDisplayName(null, r.TargetInvestorUserId, nameLookup),
            ErrorCode = r.ErrorCode,
            Message = r.Message,
            ExceptionDetail = r.ExceptionDetail
        }).ToList();

        return new ApiLogsResponseDto
        {
            Items = items,
            TotalCount = items.Count,
            ErrorCount = items.Count(i => i.Level == "Error" || i.StatusCode >= 500),
            WarningCount = items.Count(i => i.Level == "Warning" || (i.StatusCode >= 400 && i.StatusCode < 500)),
            AvgDurationMs = items.Count > 0 ? (int)Math.Round(items.Average(i => i.DurationMs)) : 0
        };
    }

    public async Task<ActivityLogsResponseDto> GetActivityLogsAsync(
        string? memberUserId = null,
        string? category = null,
        string? search = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int limit = 150,
        CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(_connString);
        await conn.OpenAsync(ct);

        var safeLimit = Math.Clamp(limit, 10, 500);
        var memberIds = await ResolveMemberIdentifiersAsync(conn, memberUserId, ct);
        var nameLookup = await LoadMemberNameLookupAsync(conn, ct);
        var (fromUtc, toExclusiveUtc) = LogTimeHelper.ToUtcRangeFromIstDates(fromDate, toDate);

        if (!_readOnlyDbMode)
        {
            await AppLogSchemaHelper.EnsureTablesAsync(conn, ct);
        }
        else if (!await TableExistsAsync(conn, "activityauditlogs", ct))
        {
            return QueryBufferedActivityLogs(memberIds, nameLookup, category, search, fromUtc, toExclusiveUtc, safeLimit);
        }

        var clauses = new List<string>();
        var dp = new DynamicParameters();

        if (memberIds.Count > 0)
        {
            clauses.Add("(ActorUserId IN @MemberIds OR TargetUserId IN @MemberIds)");
            dp.Add("MemberIds", memberIds);
        }

        if (!string.IsNullOrWhiteSpace(category) && !string.Equals(category, "All", StringComparison.OrdinalIgnoreCase))
        {
            clauses.Add("Category = @Category");
            dp.Add("Category", category.Trim());
        }

        if (fromUtc.HasValue)
        {
            clauses.Add("TimestampUtc >= @FromUtc");
            dp.Add("FromUtc", fromUtc.Value);
        }

        if (toExclusiveUtc.HasValue)
        {
            clauses.Add("TimestampUtc < @ToUtc");
            dp.Add("ToUtc", toExclusiveUtc.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            clauses.Add("(ActionType LIKE @Q OR Summary LIKE @Q OR COALESCE(ActorName, '') LIKE @Q OR COALESCE(TargetUserName, '') LIKE @Q OR COALESCE(IpAddress, '') LIKE @Q)");
            dp.Add("Q", $"%{search.Trim()}%");
        }

        dp.Add("Limit", safeLimit);
        var whereSql = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;

        var rows = (await conn.QueryAsync<ActivitySqlRow>(new CommandDefinition($@"
            SELECT Id, TimestampUtc, ActionType, Category, ActorUserId, ActorName,
                   TargetUserId, TargetUserName, Summary, IpAddress, IsSuccess
            FROM activityauditlogs
            {whereSql}
            ORDER BY TimestampUtc DESC, Id DESC
            LIMIT @Limit", dp, cancellationToken: ct))).ToList();

        var items = rows.Select(r => new ActivityAuditLogDto
        {
            Id = r.Id,
            TimestampUtc = DateTime.SpecifyKind(r.TimestampUtc, DateTimeKind.Utc),
            TimestampIst = LogTimeHelper.FormatUtcAsIst(r.TimestampUtc),
            ActionType = r.ActionType,
            Category = r.Category,
            ActorUserId = r.ActorUserId,
            ActorName = ResolveDisplayName(r.ActorName, r.ActorUserId, nameLookup),
            TargetUserId = r.TargetUserId,
            TargetUserName = ResolveDisplayName(r.TargetUserName, r.TargetUserId, nameLookup),
            Summary = r.Summary,
            IpAddress = r.IpAddress,
            IsSuccess = r.IsSuccess != 0
        }).ToList();

        return new ActivityLogsResponseDto
        {
            Items = items,
            TotalCount = items.Count,
            AuthCount = items.Count(i => string.Equals(i.Category, "Auth", StringComparison.OrdinalIgnoreCase)),
            OrderCount = items.Count(i => i.Category.StartsWith("Order", StringComparison.OrdinalIgnoreCase)),
            AdminCount = items.Count(i => string.Equals(i.Category, "Admin", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(i.Category, "Portfolio", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(i.Category, "Scheme", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(i.Category, "System", StringComparison.OrdinalIgnoreCase))
        };
    }

    public async Task<SystemLogsResponseDto> GetSystemLogsAsync(
        string? memberUserId = null,
        string? search = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int limit = 100,
        CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(_connString);
        await conn.OpenAsync(ct);
        if (!_readOnlyDbMode)
        {
            await OrderCorrectionService.EnsureAuditTableAsync(conn);
        }

        var safeLimit = Math.Clamp(limit, 10, 300);
        var memberIds = await ResolveMemberIdentifiersAsync(conn, memberUserId, ct);
        var nameLookup = await LoadMemberNameLookupAsync(conn, ct);
        var (fromUtc, toExclusiveUtc) = LogTimeHelper.ToUtcRangeFromIstDates(fromDate, toDate);
        var hasCorrTable = !_readOnlyDbMode || await TableExistsAsync(conn, "ordercorrectionlogs", ct);
        var hasJobTable = !_readOnlyDbMode || await TableExistsAsync(conn, "jobexecutionlogs", ct);

        string? memberNameLike = null;
        if (memberIds.Count > 0 && nameLookup.TryGetValue(memberIds[0], out var resolvedName) && !string.IsNullOrWhiteSpace(resolvedName))
        {
            memberNameLike = $"%{resolvedName}%";
        }

        // 1. Order Correction Audit Logs (member-filtered when memberUserId is provided)
        var corrClauses = new List<string>();
        var corrDp = new DynamicParameters();

        if (memberIds.Count > 0)
        {
            if (memberNameLike != null)
            {
                corrClauses.Add("(oc.AdminUserId IN @MemberIds OR io.InvestorUserId IN @MemberIds OR oc.ChangeSummary LIKE @MemberNameLike)");
                corrDp.Add("MemberNameLike", memberNameLike);
            }
            else
            {
                corrClauses.Add("(oc.AdminUserId IN @MemberIds OR io.InvestorUserId IN @MemberIds)");
            }
            corrDp.Add("MemberIds", memberIds);
        }

        if (fromUtc.HasValue)
        {
            corrClauses.Add("oc.CreatedAt >= @FromUtc");
            corrDp.Add("FromUtc", fromUtc.Value);
        }
        if (toExclusiveUtc.HasValue)
        {
            corrClauses.Add("oc.CreatedAt < @ToUtc");
            corrDp.Add("ToUtc", toExclusiveUtc.Value);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            corrClauses.Add("(oc.OrderNumber LIKE @Q OR oc.ActionType LIKE @Q OR oc.ChangeSummary LIKE @Q OR oc.Reason LIKE @Q OR oc.AdminName LIKE @Q)");
            corrDp.Add("Q", $"%{search.Trim()}%");
        }
        corrDp.Add("Limit", safeLimit);
        var corrWhere = corrClauses.Count > 0 ? "WHERE " + string.Join(" AND ", corrClauses) : string.Empty;

        var corrRows = hasCorrTable
            ? (await conn.QueryAsync<CorrectionSqlRow>(new CommandDefinition($@"
            SELECT oc.Id, oc.OrderId, oc.OrderNumber, oc.ActionType, oc.AdminUserId, oc.AdminName,
                   io.InvestorUserId, io.InvestorName, oc.ChangeSummary, oc.Reason, oc.CreatedAt
            FROM ordercorrectionlogs oc
            LEFT JOIN investmentorders io ON io.Id = oc.OrderId
            {corrWhere}
            ORDER BY oc.CreatedAt DESC, oc.Id DESC
            LIMIT @Limit", corrDp, cancellationToken: ct))).ToList()
            : new List<CorrectionSqlRow>();

        var correctionLogs = corrRows.Select(r => new SystemOrderCorrectionLogDto
        {
            Id = r.Id,
            OrderId = r.OrderId,
            OrderNumber = r.OrderNumber,
            ActionType = r.ActionType,
            AdminUserId = r.AdminUserId,
            AdminName = r.AdminName,
            InvestorUserId = r.InvestorUserId,
            InvestorName = r.InvestorName ?? ResolveDisplayName(null, r.InvestorUserId, nameLookup),
            ChangeSummary = r.ChangeSummary,
            Reason = r.Reason,
            CreatedAtIst = LogTimeHelper.FormatUtcAsIst(r.CreatedAt)
        }).ToList();

        // 2. Background Job Execution Logs (system-wide NAV / Digest workers)
        var jobClauses = new List<string>();
        var jobDp = new DynamicParameters();

        if (fromUtc.HasValue)
        {
            jobClauses.Add("StartedAt >= @FromUtc");
            jobDp.Add("FromUtc", fromUtc.Value);
        }
        if (toExclusiveUtc.HasValue)
        {
            jobClauses.Add("StartedAt < @ToUtc");
            jobDp.Add("ToUtc", toExclusiveUtc.Value);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            jobClauses.Add("(JobName LIKE @Q OR COALESCE(ErrorMessage, '') LIKE @Q OR COALESCE(Details, '') LIKE @Q)");
            jobDp.Add("Q", $"%{search.Trim()}%");
        }
        jobDp.Add("Limit", safeLimit);
        var jobWhere = jobClauses.Count > 0 ? "WHERE " + string.Join(" AND ", jobClauses) : string.Empty;

        var jobRows = hasJobTable
            ? (await conn.QueryAsync<JobSqlRow>(new CommandDefinition($@"
            SELECT Id, JobName, StartedAt, CompletedAt, IsSuccess, ErrorMessage, ElapsedSeconds, Details
            FROM jobexecutionlogs
            {jobWhere}
            ORDER BY StartedAt DESC, Id DESC
            LIMIT @Limit", jobDp, cancellationToken: ct))).ToList()
            : new List<JobSqlRow>();

        var jobLogs = jobRows.Select(j => new JobExecutionLogViewDto
        {
            Id = j.Id,
            JobName = j.JobName,
            StartedAtIst = LogTimeHelper.FormatLocalOrUtcAsIst(j.StartedAt),
            CompletedAtIst = j.CompletedAt.HasValue ? LogTimeHelper.FormatLocalOrUtcAsIst(j.CompletedAt.Value) : null,
            IsSuccess = j.IsSuccess != 0,
            ErrorMessage = j.ErrorMessage,
            ElapsedSeconds = Math.Round(j.ElapsedSeconds, 2),
            Details = j.Details
        }).ToList();

        return new SystemLogsResponseDto
        {
            CorrectionLogs = correctionLogs,
            JobLogs = jobLogs,
            CorrectionTotal = correctionLogs.Count,
            JobTotal = jobLogs.Count,
            FailedJobCount = jobLogs.Count(j => !j.IsSuccess)
        };
    }

    private ApiLogsResponseDto QueryBufferedApiLogs(
        List<string> memberIds,
        Dictionary<string, string> nameLookup,
        string? level,
        string? search,
        DateTime? fromUtc,
        DateTime? toExclusiveUtc,
        int limit)
    {
        var memberSet = memberIds.Count > 0 ? new HashSet<string>(memberIds, StringComparer.OrdinalIgnoreCase) : null;
        var q = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var raw = _logQueue?.GetBufferedApiLogs() ?? Array.Empty<ApiRequestLogEntry>();

        long syntheticId = 1;
        var items = raw
            .Reverse()
            .Where(r =>
            {
                if (memberSet != null &&
                    !memberSet.Contains(r.ActorUserId ?? string.Empty) &&
                    !memberSet.Contains(r.TargetInvestorUserId ?? string.Empty))
                    return false;
                if (fromUtc.HasValue && r.TimestampUtc < fromUtc.Value) return false;
                if (toExclusiveUtc.HasValue && r.TimestampUtc >= toExclusiveUtc.Value) return false;
                if (!string.IsNullOrWhiteSpace(level) && !string.Equals(level, "All", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(level, "Error", StringComparison.OrdinalIgnoreCase) && !(r.Level == "Error" || r.StatusCode >= 500)) return false;
                    if (string.Equals(level, "Warning", StringComparison.OrdinalIgnoreCase) && !(r.Level == "Warning" || (r.StatusCode >= 400 && r.StatusCode < 500))) return false;
                    if ((string.Equals(level, "Info", StringComparison.OrdinalIgnoreCase) || string.Equals(level, "Information", StringComparison.OrdinalIgnoreCase)) && !(r.Level == "Information" && r.StatusCode < 400)) return false;
                }
                if (q != null)
                {
                    var actor = ResolveDisplayName(r.ActorName, r.ActorUserId, nameLookup) ?? string.Empty;
                    if (!r.Path.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !r.TraceId.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !(r.ErrorCode?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) &&
                        !(r.Message?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) &&
                        !actor.Contains(q, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            })
            .Take(limit)
            .Select(r => new ApiRequestLogDto
            {
                Id = syntheticId++,
                TraceId = r.TraceId,
                TimestampUtc = r.TimestampUtc,
                TimestampIst = LogTimeHelper.FormatUtcAsIst(r.TimestampUtc),
                Level = r.Level,
                Method = r.Method,
                Path = r.Path,
                QueryString = r.QueryString,
                StatusCode = r.StatusCode,
                DurationMs = r.DurationMs,
                ActorUserId = r.ActorUserId,
                ActorName = ResolveDisplayName(r.ActorName, r.ActorUserId, nameLookup),
                TargetInvestorUserId = r.TargetInvestorUserId,
                TargetInvestorName = ResolveDisplayName(null, r.TargetInvestorUserId, nameLookup),
                ErrorCode = r.ErrorCode,
                Message = r.Message,
                ExceptionDetail = r.ExceptionDetail
            })
            .ToList();

        return new ApiLogsResponseDto
        {
            Items = items,
            TotalCount = items.Count,
            ErrorCount = items.Count(i => i.Level == "Error" || i.StatusCode >= 500),
            WarningCount = items.Count(i => i.Level == "Warning" || (i.StatusCode >= 400 && i.StatusCode < 500)),
            AvgDurationMs = items.Count > 0 ? (int)Math.Round(items.Average(i => i.DurationMs)) : 0
        };
    }

    private ActivityLogsResponseDto QueryBufferedActivityLogs(
        List<string> memberIds,
        Dictionary<string, string> nameLookup,
        string? category,
        string? search,
        DateTime? fromUtc,
        DateTime? toExclusiveUtc,
        int limit)
    {
        var memberSet = memberIds.Count > 0 ? new HashSet<string>(memberIds, StringComparer.OrdinalIgnoreCase) : null;
        var q = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var raw = _logQueue?.GetBufferedActivityLogs() ?? Array.Empty<ActivityAuditLogEntry>();

        long syntheticId = 1;
        var items = raw
            .Reverse()
            .Where(r =>
            {
                if (memberSet != null &&
                    !memberSet.Contains(r.ActorUserId ?? string.Empty) &&
                    !memberSet.Contains(r.TargetUserId ?? string.Empty))
                    return false;
                if (fromUtc.HasValue && r.TimestampUtc < fromUtc.Value) return false;
                if (toExclusiveUtc.HasValue && r.TimestampUtc >= toExclusiveUtc.Value) return false;
                if (!string.IsNullOrWhiteSpace(category) && !string.Equals(category, "All", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(r.Category, category.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;
                if (q != null)
                {
                    var actor = ResolveDisplayName(r.ActorName, r.ActorUserId, nameLookup) ?? string.Empty;
                    var target = ResolveDisplayName(r.TargetUserName, r.TargetUserId, nameLookup) ?? string.Empty;
                    if (!r.ActionType.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !r.Summary.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !actor.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !target.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !(r.IpAddress?.Contains(q, StringComparison.OrdinalIgnoreCase) == true))
                        return false;
                }
                return true;
            })
            .Take(limit)
            .Select(r => new ActivityAuditLogDto
            {
                Id = syntheticId++,
                TimestampUtc = r.TimestampUtc,
                TimestampIst = LogTimeHelper.FormatUtcAsIst(r.TimestampUtc),
                ActionType = r.ActionType,
                Category = r.Category,
                ActorUserId = r.ActorUserId,
                ActorName = ResolveDisplayName(r.ActorName, r.ActorUserId, nameLookup),
                TargetUserId = r.TargetUserId,
                TargetUserName = ResolveDisplayName(r.TargetUserName, r.TargetUserId, nameLookup),
                Summary = r.Summary,
                IpAddress = r.IpAddress,
                IsSuccess = r.IsSuccess
            })
            .ToList();

        return new ActivityLogsResponseDto
        {
            Items = items,
            TotalCount = items.Count,
            AuthCount = items.Count(i => string.Equals(i.Category, "Auth", StringComparison.OrdinalIgnoreCase)),
            OrderCount = items.Count(i => i.Category.StartsWith("Order", StringComparison.OrdinalIgnoreCase)),
            AdminCount = items.Count(i => string.Equals(i.Category, "Admin", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(i.Category, "Portfolio", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(i.Category, "Scheme", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(i.Category, "System", StringComparison.OrdinalIgnoreCase))
        };
    }

    private static async Task<List<string>> ResolveMemberIdentifiersAsync(
        MySqlConnection conn,
        string? memberUserId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(memberUserId)
            || string.Equals(memberUserId, "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberUserId, "family", StringComparison.OrdinalIgnoreCase))
        {
            return new List<string>();
        }

        var id = memberUserId.Trim();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };

        var pan = await conn.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT PanNumber FROM users WHERE Id = @Id LIMIT 1",
            new { Id = id },
            cancellationToken: ct));

        if (!string.IsNullOrWhiteSpace(pan))
        {
            ids.Add(pan.Trim());
        }

        return ids.ToList();
    }

    private static async Task<Dictionary<string, string>> LoadMemberNameLookupAsync(
        MySqlConnection conn,
        CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var users = await conn.QueryAsync<(string Id, string FullName, string? PanNumber)>(new CommandDefinition(@"
            SELECT Id,
                   TRIM(CONCAT(COALESCE(FirstName, ''), ' ', COALESCE(LastName, ''))) AS FullName,
                   PanNumber
            FROM users", cancellationToken: ct));

        foreach (var u in users)
        {
            if (string.IsNullOrWhiteSpace(u.FullName)) continue;
            map[u.Id] = u.FullName;
            if (!string.IsNullOrWhiteSpace(u.PanNumber))
                map[u.PanNumber.Trim()] = u.FullName;
        }
        return map;
    }

    private static string? ResolveDisplayName(string? storedName, string? id, Dictionary<string, string> lookup)
    {
        if (!string.IsNullOrWhiteSpace(storedName)) return storedName;
        if (!string.IsNullOrWhiteSpace(id) && lookup.TryGetValue(id, out var found)) return found;
        return id;
    }

    private sealed class MemberSqlRow
    {
        public string UserId { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string PanNumber { get; set; } = string.Empty;
        public int RoleInt { get; set; }
        public int? RelationInt { get; set; }
        public string? DisplayLabel { get; set; }
    }

    private sealed class ApiLogSqlRow
    {
        public long Id { get; set; }
        public string TraceId { get; set; } = string.Empty;
        public DateTime TimestampUtc { get; set; }
        public string Level { get; set; } = string.Empty;
        public string Method { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string? QueryString { get; set; }
        public int StatusCode { get; set; }
        public int DurationMs { get; set; }
        public string? ActorUserId { get; set; }
        public string? ActorName { get; set; }
        public string? TargetInvestorUserId { get; set; }
        public string? ErrorCode { get; set; }
        public string? Message { get; set; }
        public string? ExceptionDetail { get; set; }
    }

    private sealed class ActivitySqlRow
    {
        public long Id { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string ActionType { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string? ActorUserId { get; set; }
        public string? ActorName { get; set; }
        public string? TargetUserId { get; set; }
        public string? TargetUserName { get; set; }
        public string Summary { get; set; } = string.Empty;
        public string? IpAddress { get; set; }
        public sbyte IsSuccess { get; set; }
    }

    private sealed class CorrectionSqlRow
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
        public DateTime CreatedAt { get; set; }
    }

    private sealed class JobSqlRow
    {
        public int Id { get; set; }
        public string JobName { get; set; } = string.Empty;
        public DateTime StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
        public sbyte IsSuccess { get; set; }
        public string? ErrorMessage { get; set; }
        public double ElapsedSeconds { get; set; }
        public string? Details { get; set; }
    }
}
