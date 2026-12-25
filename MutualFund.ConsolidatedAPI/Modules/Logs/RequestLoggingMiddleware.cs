using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace MutualFund.ConsolidatedAPI.Modules.Logs;

/// <summary>
/// Captures API requests, latency, error codes, actor identity, and target family member
/// scope into the non-blocking application log queue.
/// </summary>
public sealed class RequestLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IAppLogQueue _logQueue;

    public RequestLoggingMiddleware(RequestDelegate next, IAppLogQueue logQueue)
    {
        _next = next;
        _logQueue = logQueue;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (HttpMethods.IsOptions(context.Request.Method))
        {
            await _next(context);
            return;
        }

        var path = context.Request.Path.Value ?? "/";
        if (path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        var sw = Stopwatch.StartNew();
        await _next(context);
        sw.Stop();

        var statusCode = context.Response.StatusCode;

        // Avoid flooding logs with healthy /health probes or routine log-viewer GETs
        if (statusCode < 400 &&
            (path.Equals("/health", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/", StringComparison.OrdinalIgnoreCase) ||
             path.StartsWith("/api/logs", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var actorId = ResolveActorId(context);
        var actorName = ResolveActorName(context);
        var targetInvestorId = ResolveTargetInvestorId(context);

        var level = statusCode >= 500
            ? "Error"
            : statusCode >= 400
                ? "Warning"
                : "Information";

        var errorCode = context.Items["LogErrorCode"] as string;
        var errorMsg = context.Items["LogErrorMessage"] as string;
        var exDetail = context.Items["LogExceptionDetail"] as string;

        _logQueue.EnqueueApiRequest(new ApiRequestLogEntry
        {
            TraceId = context.TraceIdentifier,
            TimestampUtc = DateTime.UtcNow,
            Level = level,
            Method = LogTimeHelper.Truncate(context.Request.Method, 16) ?? "GET",
            Path = LogTimeHelper.Truncate(path, 512) ?? "/",
            QueryString = context.Request.QueryString.HasValue
                ? LogTimeHelper.Truncate(context.Request.QueryString.Value, 512)
                : null,
            StatusCode = statusCode,
            DurationMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds),
            ActorUserId = LogTimeHelper.Truncate(actorId, 128),
            ActorName = LogTimeHelper.Truncate(actorName, 255),
            TargetInvestorUserId = LogTimeHelper.Truncate(targetInvestorId, 128),
            ErrorCode = LogTimeHelper.Truncate(errorCode, 64),
            Message = LogTimeHelper.Truncate(errorMsg, 1000),
            ExceptionDetail = LogTimeHelper.Truncate(exDetail, 8000)
        });

        // Guarantee every user state mutation or access denial is audited even if a controller action had no custom hook
        var alreadyRecorded = context.Items["LogActivityRecorded"] is true;
        var isMutation = !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method);
        var isAuthDenied = statusCode == 401 || statusCode == 403;
        var isIgnoredPath = path.StartsWith("/api/logs/access", StringComparison.OrdinalIgnoreCase)
                         || (path.StartsWith("/api/logs", StringComparison.OrdinalIgnoreCase) && statusCode < 400)
                         || path.Equals("/api/auth/refresh", StringComparison.OrdinalIgnoreCase)
                         || path.Equals("/health", StringComparison.OrdinalIgnoreCase);

        if (!alreadyRecorded && !isIgnoredPath && (isMutation || isAuthDenied))
        {
            var ip = context.Request.Headers.TryGetValue("X-Forwarded-For", out var fwd)
                ? fwd.ToString()
                : context.Connection.RemoteIpAddress?.ToString();

            var category = InferCategory(path);
            var actionType = isAuthDenied && statusCode == 403
                ? "ACCESS_DENIED"
                : InferActionType(context.Request.Method, path, statusCode < 400);

            var summary = isAuthDenied
                ? $"Access denied ({statusCode}) on {context.Request.Method} {path}"
                : statusCode < 400
                    ? $"{context.Request.Method} {path} completed ({statusCode}, {sw.ElapsedMilliseconds} ms)"
                    : $"{context.Request.Method} {path} failed ({statusCode}): {errorMsg ?? errorCode ?? "Request rejected"}";

            _logQueue.EnqueueActivity(new ActivityAuditLogEntry
            {
                TimestampUtc = DateTime.UtcNow,
                ActionType = LogTimeHelper.Truncate(actionType, 64) ?? "API_MUTATION",
                Category = category,
                ActorUserId = LogTimeHelper.Truncate(actorId, 128),
                ActorName = LogTimeHelper.Truncate(actorName, 255),
                TargetUserId = LogTimeHelper.Truncate(targetInvestorId, 128),
                Summary = LogTimeHelper.Truncate(summary, 500) ?? actionType,
                IpAddress = LogTimeHelper.Truncate(ip, 64),
                IsSuccess = statusCode < 400
            });
        }
    }

    private static string? ResolveActorId(HttpContext ctx)
    {
        if (ctx.Items["LogActorUserId"] is string itemUid && !string.IsNullOrWhiteSpace(itemUid))
            return itemUid;
        return ctx.User.FindFirstValue("sub");
    }

    private static string? ResolveActorName(HttpContext ctx)
    {
        if (ctx.Items["LogActorName"] is string itemName && !string.IsNullOrWhiteSpace(itemName))
            return itemName;

        var first = ctx.User.FindFirstValue("firstName");
        var last = ctx.User.FindFirstValue("lastName");
        var combined = $"{first} {last}".Trim();
        if (!string.IsNullOrEmpty(combined))
            return combined;

        return ctx.User.FindFirstValue("email") ?? ctx.User.FindFirstValue("unique_name");
    }

    private static string? ResolveTargetInvestorId(HttpContext ctx)
    {
        if (ctx.Items["LogTargetUserId"] is string explicitTarget && IsConcreteMemberId(explicitTarget))
            return explicitTarget;

        foreach (var key in new[] { "investorUserId", "investorId", "memberUserId", "targetUserId", "userId" })
        {
            if (ctx.Request.Query.TryGetValue(key, out var qVal) && IsConcreteMemberId(qVal.ToString()))
                return qVal.ToString().Trim();
        }

        if (ctx.Request.RouteValues.TryGetValue("userId", out var rVal) && IsConcreteMemberId(rVal?.ToString()))
            return rVal!.ToString()!.Trim();

        return null;
    }

    private static string InferCategory(string path)
    {
        if (path.StartsWith("/api/auth", StringComparison.OrdinalIgnoreCase)) return "Auth";
        if (path.StartsWith("/api/orders", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/statements", StringComparison.OrdinalIgnoreCase)) return "Orders";
        if (path.StartsWith("/api/portfolio", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/familyportfolio", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/analytics", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/jobs", StringComparison.OrdinalIgnoreCase)) return "Portfolio";
        if (path.StartsWith("/api/scheme", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/fundapproval", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/navcomparison", StringComparison.OrdinalIgnoreCase)) return "Scheme";
        if (path.StartsWith("/api/users", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/permissions", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/family", StringComparison.OrdinalIgnoreCase)) return "Admin";
        return "System";
    }

    private static string InferActionType(string method, string path, bool ok)
    {
        var verb = method.ToUpperInvariant();
        if (path.Contains("/sanity-check", StringComparison.OrdinalIgnoreCase)) return "SANITY_CHECK";
        if (path.Contains("/correction-impact", StringComparison.OrdinalIgnoreCase)) return "CORRECTION_IMPACT_CHECK";
        if (path.Contains("/bulk-import/preview", StringComparison.OrdinalIgnoreCase)) return "BULK_IMPORT_PREVIEW";
        if (path.StartsWith("/api/holidays/refresh", StringComparison.OrdinalIgnoreCase)) return "HOLIDAYS_REFRESHED";
        if (!ok) return $"{verb}_FAILED";
        return $"{verb}_ACTION";
    }

    private static bool IsConcreteMemberId(string? val) =>
        !string.IsNullOrWhiteSpace(val)
        && !string.Equals(val.Trim(), "all", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(val.Trim(), "family", StringComparison.OrdinalIgnoreCase);
}
