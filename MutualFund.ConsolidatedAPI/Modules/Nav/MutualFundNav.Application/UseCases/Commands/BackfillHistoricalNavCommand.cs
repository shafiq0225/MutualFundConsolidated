using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MutualFund.Scheme.Domain.Helpers;
using MutualFundNav.Domain.Common;
using MySqlConnector;

namespace MutualFundNav.Application.UseCases.Commands
{
    public sealed record HistoricalNavBackfillResult(
        int SchemesChecked,
        int SchemesBackfilled,
        int RowsInserted,
        string Message);

    /// <summary>
    /// Backfills missing historical NAV rows into detailedschemes from api.mfapi.in
    /// from each approved scheme's earliest holding/order date through its latest stored NAV date.
    /// Idempotent via unique key IX_DetailedSchemes_SchemeCode_NavDate + INSERT IGNORE.
    /// </summary>
    public class BackfillHistoricalNavCommand
    {
        private static readonly SemaphoreSlim RunLock = new(1, 1);

        private readonly string _connString;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<BackfillHistoricalNavCommand> _logger;
        private readonly IMemoryCache? _cache;
        private readonly bool _readOnlyMode;

        public BackfillHistoricalNavCommand(
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory,
            ILogger<BackfillHistoricalNavCommand> logger,
            IMemoryCache? cache = null)
        {
            _connString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured.");
            _httpClientFactory = httpClientFactory;
            _logger = logger;
            _cache = cache;
            _readOnlyMode = configuration.GetValue<bool>("Database:ReadOnlyMode");
        }

        public async Task<Result<HistoricalNavBackfillResult>> ExecuteAsync(
            CancellationToken ct = default,
            string? schemeCode = null)
        {
            if (_readOnlyMode)
            {
                return Result<HistoricalNavBackfillResult>.Failure(
                    "[ReadOnlyMode] Historical NAV backfill is disabled in read-only mode.");
            }

            await RunLock.WaitAsync(ct);
            try
            {
                await using var conn = new MySqlConnection(_connString);
                await conn.OpenAsync(ct);

                var trimmedCode = string.IsNullOrWhiteSpace(schemeCode) ? null : schemeCode.Trim();

                const string schemeSql = @"
                    SELECT
                        se.SchemeCode,
                        se.SchemeName,
                        se.FundName,
                        se.IsApproved,
                        COALESCE(
                            (SELECT MIN(h.PurchaseDate) FROM holdings h WHERE h.IsActive = 1 AND h.SchemeCode = se.SchemeCode),
                            (SELECT MIN(o.OrderDate) FROM investmentorders o WHERE o.Status = 'Active' AND o.SchemeCode = se.SchemeCode)
                        ) AS EarliestOrderDate,
                        (SELECT MIN(ds.NavDate) FROM detailedschemes ds WHERE ds.SchemeCode = se.SchemeCode) AS MinNavDate,
                        (SELECT MAX(ds.NavDate) FROM detailedschemes ds WHERE ds.SchemeCode = se.SchemeCode) AS MaxNavDate,
                        COALESCE(
                            (SELECT ds2.FundCode FROM detailedschemes ds2
                             WHERE ds2.SchemeCode = se.SchemeCode AND ds2.FundCode LIKE '%#_MF' ESCAPE '#'
                             ORDER BY ds2.Id DESC LIMIT 1),
                            (SELECT ds3.FundCode FROM detailedschemes ds3
                             WHERE ds3.SchemeCode = se.SchemeCode
                             ORDER BY ds3.Id DESC LIMIT 1)
                        ) AS ExistingFundCode
                    FROM schemeenrollments se
                    WHERE se.IsApproved = 1
                      AND (@SchemeCode IS NULL OR se.SchemeCode = @SchemeCode)
                    ORDER BY se.SchemeCode";

                var schemes = (await conn.QueryAsync<SchemeBackfillMeta>(
                    new CommandDefinition(schemeSql, new { SchemeCode = trimmedCode }, cancellationToken: ct))).ToList();
                if (!schemes.Any())
                {
                    return Result<HistoricalNavBackfillResult>.Success(
                        new HistoricalNavBackfillResult(0, 0, 0, "No approved schemes found."));
                }

                var globalMaxDate = await conn.ExecuteScalarAsync<DateTime?>(
                    new CommandDefinition("SELECT MAX(NavDate) FROM detailedschemes", cancellationToken: ct)) ?? DateTime.Today;

                Dictionary<string, ParsedAmfiNavRow>? amfiLookup = null;
                var http = _httpClientFactory.CreateClient();
                http.Timeout = TimeSpan.FromSeconds(15);

                int schemesBackfilled = 0;
                int totalInserted = 0;

                foreach (var scheme in schemes)
                {
                    ct.ThrowIfCancellationRequested();

                    var targetStart = (scheme.EarliestOrderDate?.Date ?? DateTime.Today.AddDays(-400)).AddDays(-7);
                    var targetEnd = (scheme.MaxNavDate ?? globalMaxDate).Date;
                    if (targetEnd < targetStart)
                    {
                        targetEnd = DateTime.Today;
                    }

                    var existingDates = (await conn.QueryAsync<DateTime>(
                        @"SELECT NavDate FROM detailedschemes
                          WHERE SchemeCode = @SchemeCode
                            AND NavDate >= @StartDate
                            AND NavDate <= @EndDate",
                        new
                        {
                            scheme.SchemeCode,
                            StartDate = targetStart,
                            EndDate = targetEnd.AddDays(1)
                        }))
                        .Select(d => d.Date)
                        .ToHashSet();

                    var minExisting = existingDates.Count > 0 ? existingDates.Min() : (DateTime?)null;
                    int expectedWeekdays = CountWeekdays(targetStart, targetEnd);
                    bool needsBackfill = minExisting == null
                        || minExisting.Value > targetStart.AddDays(10)
                        || existingDates.Count < (int)(expectedWeekdays * 0.80);

                    if (!needsBackfill)
                    {
                        continue;
                    }

                    var url = $"https://api.mfapi.in/mf/{Uri.EscapeDataString(scheme.SchemeCode)}";
                    string json;
                    try
                    {
                        using var response = await http.GetAsync(url, ct);
                        if (!response.IsSuccessStatusCode)
                        {
                            _logger.LogWarning(
                                "MFAPI returned HTTP {StatusCode} for scheme {SchemeCode} during historical backfill.",
                                (int)response.StatusCode,
                                scheme.SchemeCode);
                            continue;
                        }
                        json = await response.Content.ReadAsStringAsync(ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(
                            ex,
                            "Failed to fetch historical NAV from MFAPI for scheme {SchemeCode}.",
                            scheme.SchemeCode);
                        continue;
                    }

                    var mfApi = ParseMfApiResponse(json, targetStart, targetEnd, existingDates);
                    if (mfApi.Rows.Count == 0)
                    {
                        continue;
                    }

                    ParsedAmfiNavRow? amfiMeta = null;
                    if (string.IsNullOrWhiteSpace(scheme.FundName) || string.IsNullOrWhiteSpace(scheme.ExistingFundCode))
                    {
                        amfiLookup ??= await LoadLatestAmfiLookupAsync(conn, schemes, ct);
                        amfiLookup.TryGetValue(scheme.SchemeCode, out amfiMeta);
                    }

                    var fundName = Truncate(
                        FirstNonEmpty(scheme.FundName, amfiMeta?.FundName, mfApi.FundHouse, "Mutual Fund"),
                        500);
                    var derivedCode = FundCodeGenerator.Generate(fundName);
                    var fundCode = Truncate(
                        FirstNonEmpty(
                            scheme.ExistingFundCode,
                            amfiMeta?.FundCode,
                            string.IsNullOrWhiteSpace(derivedCode) || string.Equals(derivedCode, "_MF", StringComparison.OrdinalIgnoreCase)
                                ? "UNKNOWN_MF"
                                : derivedCode),
                        100);
                    var schemeName = Truncate(
                        FirstNonEmpty(amfiMeta?.SchemeName, scheme.SchemeName, mfApi.SchemeName, scheme.SchemeCode),
                        500);
                    var isApproved = scheme.IsApproved ? 1 : 0;

                    if (string.IsNullOrWhiteSpace(scheme.FundName)
                        && !string.Equals(fundName, "Mutual Fund", StringComparison.OrdinalIgnoreCase))
                    {
                        await conn.ExecuteAsync(
                            new CommandDefinition(
                                @"UPDATE schemeenrollments
                                  SET FundName = @FundName
                                  WHERE SchemeCode = @SchemeCode
                                    AND (FundName IS NULL OR FundName = '')",
                                new { scheme.SchemeCode, FundName = fundName },
                                cancellationToken: ct));
                    }

                    int schemeInserted = await InsertBatchAsync(
                        conn,
                        fundCode,
                        fundName,
                        scheme.SchemeCode,
                        schemeName,
                        isApproved,
                        mfApi.Rows,
                        ct);

                    if (schemeInserted > 0)
                    {
                        schemesBackfilled++;
                        totalInserted += schemeInserted;
                        _cache?.Remove($"scheme_detail_{scheme.SchemeCode}");
                        _logger.LogInformation(
                            "Backfilled {Count} historical NAV rows for {SchemeCode} ({SchemeName}).",
                            schemeInserted,
                            scheme.SchemeCode,
                            schemeName);
                    }
                }

                if (totalInserted > 0)
                {
                    _cache?.Remove("navcomparison_daily");
                }

                var message = totalInserted > 0
                    ? $"Backfilled {totalInserted} historical NAV row(s) across {schemesBackfilled} scheme(s)."
                    : "Historical NAV coverage already up to date.";

                return Result<HistoricalNavBackfillResult>.Success(
                    new HistoricalNavBackfillResult(schemes.Count, schemesBackfilled, totalInserted, message));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Historical NAV backfill failed.");
                return Result<HistoricalNavBackfillResult>.Failure($"Historical NAV backfill failed: {ex.Message}");
            }
            finally
            {
                RunLock.Release();
            }
        }

        private static ParsedMfApiResponse ParseMfApiResponse(
            string json,
            DateTime targetStart,
            DateTime targetEnd,
            HashSet<DateTime> existingDates)
        {
            var result = new List<(DateTime NavDate, decimal Nav)>();
            var seenDates = new HashSet<DateTime>(existingDates);
            string? fundHouse = null;
            string? schemeName = null;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("meta", out var metaElem)
                && metaElem.ValueKind == JsonValueKind.Object)
            {
                if (metaElem.TryGetProperty("fund_house", out var fhProp) && fhProp.ValueKind == JsonValueKind.String)
                    fundHouse = fhProp.GetString();
                if (metaElem.TryGetProperty("scheme_name", out var snProp) && snProp.ValueKind == JsonValueKind.String)
                    schemeName = snProp.GetString();
            }

            if (!doc.RootElement.TryGetProperty("data", out var dataElem)
                || dataElem.ValueKind != JsonValueKind.Array)
            {
                return new ParsedMfApiResponse(result, fundHouse, schemeName);
            }

            foreach (var item in dataElem.EnumerateArray())
            {
                if (!item.TryGetProperty("date", out var dateProp)
                    || !item.TryGetProperty("nav", out var navProp))
                {
                    continue;
                }

                var dateStr = dateProp.GetString();
                var navStr = navProp.GetString();

                if (!DateTime.TryParseExact(
                        dateStr,
                        "dd-MM-yyyy",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var navDate))
                {
                    continue;
                }

                var day = navDate.Date;
                if (day < targetStart || day > targetEnd || seenDates.Contains(day))
                {
                    continue;
                }

                if (!decimal.TryParse(navStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var nav)
                    || nav <= 0m)
                {
                    continue;
                }

                seenDates.Add(day);
                result.Add((day, decimal.Round(nav, 4, MidpointRounding.AwayFromZero)));
            }

            result.Sort((a, b) => a.NavDate.CompareTo(b.NavDate));
            return new ParsedMfApiResponse(result, fundHouse, schemeName);
        }

        private async Task<Dictionary<string, ParsedAmfiNavRow>> LoadLatestAmfiLookupAsync(
            MySqlConnection conn,
            List<SchemeBackfillMeta> schemes,
            CancellationToken ct)
        {
            var lookup = new Dictionary<string, ParsedAmfiNavRow>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var latestFile = await conn.QueryFirstOrDefaultAsync<LatestNavFileRow>(
                    new CommandDefinition(
                        @"SELECT NavDate, FileContent
                          FROM navfiles
                          WHERE FileContent IS NOT NULL AND FileContent <> ''
                          ORDER BY NavDate DESC
                          LIMIT 1",
                        cancellationToken: ct));

                if (latestFile == null || string.IsNullOrWhiteSpace(latestFile.FileContent))
                    return lookup;

                var targetCodes = schemes
                    .Select(s => s.SchemeCode)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var row in AmfiNavFileParser.ParseForSchemes(latestFile.FileContent, latestFile.NavDate, targetCodes))
                {
                    lookup.TryAdd(row.SchemeCode, row);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Non-fatal error loading latest AMFI NAV file for metadata lookup.");
            }

            return lookup;
        }

        private static string FirstNonEmpty(params string?[] candidates)
        {
            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c))
                    return c.Trim();
            }
            return string.Empty;
        }

        private static async Task<int> InsertBatchAsync(
            MySqlConnection conn,
            string fundCode,
            string fundName,
            string schemeCode,
            string schemeName,
            int isApproved,
            List<(DateTime NavDate, decimal Nav)> rows,
            CancellationToken ct)
        {
            const int chunkSize = 250;
            int insertedTotal = 0;

            for (int offset = 0; offset < rows.Count; offset += chunkSize)
            {
                var chunk = rows.GetRange(offset, Math.Min(chunkSize, rows.Count - offset));
                var sb = new StringBuilder(
                    "INSERT IGNORE INTO detailedschemes (FundCode, FundName, SchemeCode, SchemeName, IsApproved, Nav, NavDate, ReceivedAt) VALUES ");
                var parameters = new DynamicParameters();
                parameters.Add("FundCode", fundCode);
                parameters.Add("FundName", fundName);
                parameters.Add("SchemeCode", schemeCode);
                parameters.Add("SchemeName", schemeName);
                parameters.Add("IsApproved", isApproved);
                var nowUtc = DateTime.UtcNow;
                parameters.Add("ReceivedAt", nowUtc);

                for (int i = 0; i < chunk.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append($"(@FundCode, @FundName, @SchemeCode, @SchemeName, @IsApproved, @Nav{i}, @NavDate{i}, @ReceivedAt)");
                    parameters.Add($"Nav{i}", chunk[i].Nav);
                    parameters.Add($"NavDate{i}", chunk[i].NavDate);
                }

                var cmd = new CommandDefinition(sb.ToString(), parameters, cancellationToken: ct);
                insertedTotal += await conn.ExecuteAsync(cmd);
            }

            return insertedTotal;
        }

        private static int CountWeekdays(DateTime start, DateTime end)
        {
            if (end < start) return 0;
            int count = 0;
            for (var d = start.Date; d <= end.Date; d = d.AddDays(1))
            {
                if (d.DayOfWeek != DayOfWeek.Saturday && d.DayOfWeek != DayOfWeek.Sunday)
                    count++;
            }
            return count;
        }

        private static string Truncate(string value, int maxLength)
            => value.Length <= maxLength ? value : value[..maxLength];

        private sealed record ParsedMfApiResponse(
            List<(DateTime NavDate, decimal Nav)> Rows,
            string? FundHouse,
            string? SchemeName);

        private sealed class LatestNavFileRow
        {
            public DateTime NavDate { get; set; }
            public string FileContent { get; set; } = string.Empty;
        }

        private sealed class SchemeBackfillMeta
        {
            public string SchemeCode { get; set; } = string.Empty;
            public string SchemeName { get; set; } = string.Empty;
            public string FundName { get; set; } = string.Empty;
            public bool IsApproved { get; set; }
            public DateTime? EarliestOrderDate { get; set; }
            public DateTime? MinNavDate { get; set; }
            public DateTime? MaxNavDate { get; set; }
            public string? ExistingFundCode { get; set; }
        }
    }
}
