using System.Security.Claims;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using MySqlConnector;

namespace MutualFund.ConsolidatedAPI.Modules.Logs;

public sealed class LogsViewRequirement : IAuthorizationRequirement
{
}

/// <summary>
/// Enforces Admin-by-default access and checks `userpermissions` live against MySQL/TiDB
/// for non-Admin users so granting or revoking `logs.view` takes effect immediately
/// without waiting for an existing JWT token to expire.
/// </summary>
public sealed class LogsViewAuthorizationHandler : AuthorizationHandler<LogsViewRequirement>
{
    private readonly string _connString;

    public LogsViewAuthorizationHandler(IConfiguration configuration)
    {
        _connString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");
    }

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        LogsViewRequirement requirement)
    {
        if (context.User?.Identity?.IsAuthenticated != true)
            return;

        if (context.User.HasClaim("role", "Admin"))
        {
            context.Succeed(requirement);
            return;
        }

        var userId = context.User.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(userId))
            return;

        await using var conn = new MySqlConnection(_connString);
        await conn.OpenAsync();

        var hasGrant = await conn.QueryFirstOrDefaultAsync<int?>(@"
            SELECT 1
            FROM userpermissions up
            INNER JOIN permissions p ON p.Id = up.PermissionId
            WHERE up.UserId = @UserId
              AND LOWER(p.Code) = 'logs.view'
              AND up.RevokedAt IS NULL
            LIMIT 1",
            new { UserId = userId });

        if (hasGrant.HasValue)
        {
            context.Succeed(requirement);
        }
    }
}
