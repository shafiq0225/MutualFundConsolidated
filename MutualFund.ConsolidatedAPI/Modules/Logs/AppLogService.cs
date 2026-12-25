using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading.Channels;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace MutualFund.ConsolidatedAPI.Modules.Logs;

public interface IAppLogQueue
{
    void EnqueueApiRequest(ApiRequestLogEntry entry);
    void EnqueueActivity(ActivityAuditLogEntry entry);
}

public static class AppLogQueueExtensions
{
    public static void RecordControllerActivity(
        this IAppLogQueue? queue,
        HttpContext http,
        string actionType,
        string category,
        string? targetUserId,
        string? targetUserName,
        string summary,
        bool isSuccess = true)
    {
        if (queue == null) return;

        if (!string.IsNullOrWhiteSpace(targetUserId))
        {
            http.Items["LogTargetUserId"] = targetUserId;
        }
        http.Items["LogActivityRecorded"] = true;

        var actorId = http.User.FindFirstValue("sub");
        var first = http.User.FindFirstValue("firstName");
        var last = http.User.FindFirstValue("lastName");
        var actorName = $"{first} {last}".Trim();
        if (string.IsNullOrEmpty(actorName))
            actorName = http.User.FindFirstValue("email") ?? http.User.FindFirstValue("unique_name");

        var ip = http.Request.Headers.TryGetValue("X-Forwarded-For", out var fwd)
            ? fwd.ToString()
            : http.Connection.RemoteIpAddress?.ToString();

        queue.EnqueueActivity(new ActivityAuditLogEntry
        {
            TimestampUtc = DateTime.UtcNow,
            ActionType = actionType,
            Category = category,
            ActorUserId = LogTimeHelper.Truncate(actorId, 128),
            ActorName = LogTimeHelper.Truncate(actorName, 255),
            TargetUserId = LogTimeHelper.Truncate(targetUserId, 128),
            TargetUserName = LogTimeHelper.Truncate(targetUserName, 255),
            Summary = LogTimeHelper.Truncate(summary, 500) ?? actionType,
            IpAddress = LogTimeHelper.Truncate(ip, 64),
            IsSuccess = isSuccess
        });
    }
}

/// <summary>
/// Bounded non-blocking queue for API request logs and user/admin activity audit logs.
/// Backed by a Channel so HTTP request latency is unaffected by remote database round-trips.
/// </summary>
public sealed class AppLogQueue : IAppLogQueue
{
    private const int MaxInMemoryBuffer = 300;
    private readonly ConcurrentQueue<ApiRequestLogEntry> _recentApi = new();
    private readonly ConcurrentQueue<ActivityAuditLogEntry> _recentActivity = new();

    private readonly Channel<object> _channel = Channel.CreateBounded<object>(
        new BoundedChannelOptions(2000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    public ChannelReader<object> Reader => _channel.Reader;

    public void EnqueueApiRequest(ApiRequestLogEntry entry)
    {
        _recentApi.Enqueue(entry);
        while (_recentApi.Count > MaxInMemoryBuffer && _recentApi.TryDequeue(out _)) { }
        _channel.Writer.TryWrite(entry);
    }

    public void EnqueueActivity(ActivityAuditLogEntry entry)
    {
        _recentActivity.Enqueue(entry);
        while (_recentActivity.Count > MaxInMemoryBuffer && _recentActivity.TryDequeue(out _)) { }
        _channel.Writer.TryWrite(entry);
    }

    public IReadOnlyList<ApiRequestLogEntry> GetBufferedApiLogs() =>
        _recentApi.ToArray();

    public IReadOnlyList<ActivityAuditLogEntry> GetBufferedActivityLogs() =>
        _recentActivity.ToArray();
}

internal static class AppLogSchemaHelper
{
    private static readonly SemaphoreSlim SchemaLock = new(1, 1);
    private static volatile bool _initialized;

    public static async Task EnsureTablesAsync(MySqlConnection conn, CancellationToken ct = default)
    {
        if (_initialized) return;
        await SchemaLock.WaitAsync(ct);
        try
        {
            if (_initialized) return;

            await conn.ExecuteAsync(new CommandDefinition(@"
                CREATE TABLE IF NOT EXISTS apirequestlogs (
                    Id BIGINT AUTO_INCREMENT PRIMARY KEY,
                    TraceId VARCHAR(128) NOT NULL,
                    TimestampUtc DATETIME NOT NULL,
                    Level VARCHAR(16) NOT NULL,
                    Method VARCHAR(16) NOT NULL,
                    Path VARCHAR(512) NOT NULL,
                    QueryString VARCHAR(512) NULL,
                    StatusCode INT NOT NULL,
                    DurationMs INT NOT NULL,
                    ActorUserId VARCHAR(128) NULL,
                    ActorName VARCHAR(255) NULL,
                    TargetInvestorUserId VARCHAR(128) NULL,
                    ErrorCode VARCHAR(64) NULL,
                    Message VARCHAR(1000) NULL,
                    ExceptionDetail TEXT NULL,
                    INDEX IX_apirequestlogs_TimestampUtc (TimestampUtc),
                    INDEX IX_apirequestlogs_Level (Level),
                    INDEX IX_apirequestlogs_ActorUserId (ActorUserId),
                    INDEX IX_apirequestlogs_TargetInvestorUserId (TargetInvestorUserId)
                )", cancellationToken: ct));

            await conn.ExecuteAsync(new CommandDefinition(@"
                CREATE TABLE IF NOT EXISTS activityauditlogs (
                    Id BIGINT AUTO_INCREMENT PRIMARY KEY,
                    TimestampUtc DATETIME NOT NULL,
                    ActionType VARCHAR(64) NOT NULL,
                    Category VARCHAR(32) NOT NULL,
                    ActorUserId VARCHAR(128) NULL,
                    ActorName VARCHAR(255) NULL,
                    TargetUserId VARCHAR(128) NULL,
                    TargetUserName VARCHAR(255) NULL,
                    Summary VARCHAR(500) NOT NULL,
                    MetadataJson TEXT NULL,
                    IpAddress VARCHAR(64) NULL,
                    IsSuccess TINYINT(1) NOT NULL DEFAULT 1,
                    INDEX IX_activityauditlogs_TimestampUtc (TimestampUtc),
                    INDEX IX_activityauditlogs_Category (Category),
                    INDEX IX_activityauditlogs_ActorUserId (ActorUserId),
                    INDEX IX_activityauditlogs_TargetUserId (TargetUserId)
                )", cancellationToken: ct));

            _initialized = true;
        }
        finally
        {
            SchemaLock.Release();
        }
    }
}

/// <summary>
/// Drains queued API/activity log events in batches and periodically prunes stale API request logs.
/// </summary>
public sealed class AppLogWriterHostedService : BackgroundService
{
    private readonly AppLogQueue _queue;
    private readonly string _connString;
    private readonly ILogger<AppLogWriterHostedService> _logger;
    private DateTime _lastPruneUtc = DateTime.MinValue;

    public AppLogWriterHostedService(
        AppLogQueue queue,
        IConfiguration configuration,
        ILogger<AppLogWriterHostedService> logger)
    {
        _queue = queue;
        _connString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reader = _queue.Reader;
        var apiBatch = new List<ApiRequestLogEntry>(32);
        var activityBatch = new List<ActivityAuditLogEntry>(32);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await reader.WaitToReadAsync(stoppingToken))
                    break;

                // Small coalesce delay so bursts write together cleanly in one DB round-trip
                await Task.Delay(TimeSpan.FromMilliseconds(400), stoppingToken);

                apiBatch.Clear();
                activityBatch.Clear();
                while (apiBatch.Count + activityBatch.Count < 40 && reader.TryRead(out var item))
                {
                    if (item is ApiRequestLogEntry apiEntry) apiBatch.Add(apiEntry);
                    else if (item is ActivityAuditLogEntry actEntry) activityBatch.Add(actEntry);
                }

                if (apiBatch.Count == 0 && activityBatch.Count == 0)
                    continue;

                await PersistBatchAsync(apiBatch, activityBatch, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AppLogWriterHostedService flush failed — skipping batch.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private async Task PersistBatchAsync(
        List<ApiRequestLogEntry> apiBatch,
        List<ActivityAuditLogEntry> activityBatch,
        CancellationToken ct)
    {
        await using var conn = new MySqlConnection(_connString);
        await conn.OpenAsync(ct);
        await AppLogSchemaHelper.EnsureTablesAsync(conn, ct);

        if (apiBatch.Count > 0)
        {
            await conn.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO apirequestlogs
                    (TraceId, TimestampUtc, Level, Method, Path, QueryString, StatusCode, DurationMs,
                     ActorUserId, ActorName, TargetInvestorUserId, ErrorCode, Message, ExceptionDetail)
                VALUES
                    (@TraceId, @TimestampUtc, @Level, @Method, @Path, @QueryString, @StatusCode, @DurationMs,
                     @ActorUserId, @ActorName, @TargetInvestorUserId, @ErrorCode, @Message, @ExceptionDetail)",
                apiBatch, cancellationToken: ct));
        }

        if (activityBatch.Count > 0)
        {
            await conn.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO activityauditlogs
                    (TimestampUtc, ActionType, Category, ActorUserId, ActorName,
                     TargetUserId, TargetUserName, Summary, MetadataJson, IpAddress, IsSuccess)
                VALUES
                    (@TimestampUtc, @ActionType, @Category, @ActorUserId, @ActorName,
                     @TargetUserId, @TargetUserName, @Summary, @MetadataJson, @IpAddress, @IsSuccess)",
                activityBatch, cancellationToken: ct));
        }

        // Keep apirequestlogs lean on free starter storage (30-day retention)
        if (DateTime.UtcNow - _lastPruneUtc > TimeSpan.FromHours(6))
        {
            _lastPruneUtc = DateTime.UtcNow;
            var cutoff = DateTime.UtcNow.AddDays(-30);
            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM apirequestlogs WHERE TimestampUtc < @Cutoff LIMIT 2000",
                new { Cutoff = cutoff },
                cancellationToken: ct));
        }
    }
}
