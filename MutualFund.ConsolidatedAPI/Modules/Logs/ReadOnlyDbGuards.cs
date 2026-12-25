using System.Data.Common;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MutualFund.ConsolidatedAPI.Modules.Logs;

/// <summary>
/// EF Core command interceptor activated only when `Database:ReadOnlyMode` is true.
/// Rejects any non-read SQL command (INSERT, UPDATE, DELETE, CREATE, ALTER, DROP, TRUNCATE, etc.)
/// before execution so read-only live database testing cannot mutate production data.
/// </summary>
public sealed class ReadOnlyEfCommandInterceptor : DbCommandInterceptor
{
    public static readonly ReadOnlyEfCommandInterceptor Instance = new();

    private static readonly Regex LeadingCommentRegex = new(
        @"^(?:\s|--[^\r\n]*(?:\r?\n|$)|/\*[\s\S]*?\*/)+",
        RegexOptions.Compiled);

    private static readonly Regex UnsafeMutationRegex = new(
        @";\s*(?:INSERT|UPDATE|DELETE|CREATE|ALTER|DROP|TRUNCATE|REPLACE|MERGE|RENAME|GRANT|REVOKE|CALL)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedFirstKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT",
        "SHOW",
        "DESCRIBE",
        "DESC",
        "EXPLAIN",
        "WITH"
    };

    private static void EnforceReadOnly(DbCommand command)
    {
        var sql = command.CommandText ?? string.Empty;
        var trimmed = LeadingCommentRegex.Replace(sql, string.Empty).TrimStart('(', ' ', '\t', '\r', '\n');
        var end = 0;
        while (end < trimmed.Length && char.IsLetter(trimmed[end])) end++;
        var firstWord = trimmed[..end];

        if (!AllowedFirstKeywords.Contains(firstWord) || UnsafeMutationRegex.IsMatch(sql))
        {
            throw new InvalidOperationException(
                $"[ReadOnlyMode] Blocked non-read SQL command starting with '{(string.IsNullOrEmpty(firstWord) ? "<empty>" : firstWord)}'.");
        }
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        EnforceReadOnly(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        EnforceReadOnly(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        EnforceReadOnly(command);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        EnforceReadOnly(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        EnforceReadOnly(command);
        return base.ScalarExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        EnforceReadOnly(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }
}

/// <summary>
/// Middleware active only when `Database:ReadOnlyMode` is true.
/// Blocks all state-changing HTTP methods (POST, PUT, PATCH, DELETE) except read-only sign-in/out.
/// </summary>
public sealed class ReadOnlyHttpGuardMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IConfiguration _config;
    private readonly ILogger<ReadOnlyHttpGuardMiddleware> _logger;

    public ReadOnlyHttpGuardMiddleware(
        RequestDelegate next,
        IConfiguration config,
        ILogger<ReadOnlyHttpGuardMiddleware> logger)
    {
        _next = next;
        _config = config;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_config.GetValue<bool>("Database:ReadOnlyMode"))
        {
            await _next(context);
            return;
        }

        var method = context.Request.Method;
        if (!HttpMethods.IsGet(method) &&
            !HttpMethods.IsHead(method) &&
            !HttpMethods.IsOptions(method))
        {
            var path = context.Request.Path.Value ?? string.Empty;
            var isReadOnlyAuthRoute =
                path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/api/auth/demo-login", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase);

            if (!isReadOnlyAuthRoute)
            {
                _logger.LogWarning("[ReadOnlyMode] Blocked write request {Method} {Path}", method, path);
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    errorCode = "READ_ONLY_LOCAL_MODE",
                    error = "Strict read-only testing mode is active. Write operations are disabled against the production database.",
                    message = "Strict read-only testing mode is active. Write operations are disabled against the production database."
                }));
                return;
            }
        }

        await _next(context);
    }
}
