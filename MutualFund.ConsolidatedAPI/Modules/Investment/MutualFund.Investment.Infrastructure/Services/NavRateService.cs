using MutualFund.Investment.Domain.Interfaces;
using Dapper;
using MySqlConnector;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MutualFund.Investment.Infrastructure.Services
{
    public class NavRateService : INavRateService
    {
        private readonly string _connectionString;
        private readonly ILogger<NavRateService> _logger;
        private readonly IMemoryCache? _cache;

        public NavRateService(
            IConfiguration configuration,
            ILogger<NavRateService> logger,
            IMemoryCache? cache = null)
        {
            _connectionString = configuration
                .GetConnectionString("DefaultConnection")!;
            _logger = logger;
            _cache = cache;
        }

        /// <summary>
        /// Fetches latest NAV for each scheme from DetailedSchemes table.
        /// This table is populated daily by App 2 (SchemeAPI)
        /// when it consumes the NavFileProcessedEvent from App 1.
        /// </summary>
        public async Task<Dictionary<string, decimal>> GetLatestNavAsync(
            List<string> schemeCodes)
        {
            var result = new Dictionary<string, decimal>();

            if (!schemeCodes.Any()) return result;

            try
            {
                using var connection = new MySqlConnection(_connectionString);

                // Get the latest NAV per scheme from DetailedSchemes
                // DetailedSchemes is App 2's table — shared DB
                var sql = @"
                    SELECT ds.SchemeCode, ds.NAV
                    FROM detailedschemes ds
                    INNER JOIN (
                        SELECT SchemeCode, MAX(NavDate) AS LatestDate
                        FROM detailedschemes
                        WHERE SchemeCode IN @SchemeCodes
                        GROUP BY SchemeCode
                    ) latest
                        ON  ds.SchemeCode = latest.SchemeCode
                        AND ds.NavDate    = latest.LatestDate";

                var rows = await connection.QueryAsync<NavRow>(
                    sql, new { SchemeCodes = schemeCodes });

                foreach (var row in rows)
                    result[row.SchemeCode] = row.NAV;

                _logger.LogInformation(
                    "Fetched NAV for {Count}/{Total} schemes " +
                    "from DetailedSchemes",
                    result.Count, schemeCodes.Count);

                // Log any missing schemes
                var missing = schemeCodes
                    .Except(result.Keys)
                    .ToList();

                if (missing.Any())
                    _logger.LogWarning(
                        "No NAV found for {Count} schemes: {Schemes}",
                        missing.Count,
                        string.Join(", ", missing.Take(5)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Error fetching NAV from DetailedSchemes");
            }

            return result;
        }

        /// <summary>
        /// Fetches the latest non-empty official AMC/fund house name per scheme from DetailedSchemes.
        /// </summary>
        public async Task<Dictionary<string, string>> GetLatestFundNamesAsync(
            List<string> schemeCodes)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var distinctCodes = schemeCodes?
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctCodes == null || distinctCodes.Count == 0)
                return result;

            var missingCodes = new List<string>(distinctCodes.Count);
            foreach (var code in distinctCodes)
            {
                var cacheKey = $"nav:fundname:{code.ToUpperInvariant()}";
                if (_cache != null && _cache.TryGetValue(cacheKey, out string? cachedName))
                {
                    if (!string.IsNullOrEmpty(cachedName))
                        result[code] = cachedName;
                }
                else
                {
                    missingCodes.Add(code);
                }
            }

            if (missingCodes.Count == 0)
                return result;

            try
            {
                using var connection = new MySqlConnection(_connectionString);

                // Query recent 60 days first to avoid scanning multi-year detailedschemes history.
                var recentSql = @"
                    SELECT ds.SchemeCode, ds.FundName
                    FROM detailedschemes ds
                    INNER JOIN (
                        SELECT SchemeCode, MAX(NavDate) AS LatestDate
                        FROM detailedschemes
                        WHERE SchemeCode IN @SchemeCodes
                          AND NavDate >= @CutoffDate
                          AND FundName IS NOT NULL
                          AND FundName <> ''
                        GROUP BY SchemeCode
                    ) latest
                        ON  ds.SchemeCode = latest.SchemeCode
                        AND ds.NavDate    = latest.LatestDate
                    WHERE ds.FundName IS NOT NULL
                      AND ds.FundName <> ''";

                var recentRows = await connection.QueryAsync<FundNameRow>(
                    recentSql,
                    new { SchemeCodes = missingCodes, CutoffDate = DateTime.Today.AddDays(-60) });

                foreach (var row in recentRows)
                {
                    if (!string.IsNullOrWhiteSpace(row.FundName))
                    {
                        var trimmed = row.FundName.Trim();
                        result[row.SchemeCode] = trimmed;
                        _cache?.Set($"nav:fundname:{row.SchemeCode.Trim().ToUpperInvariant()}", trimmed, TimeSpan.FromMinutes(30));
                    }
                }

                var stillMissing = missingCodes
                    .Where(c => !result.ContainsKey(c))
                    .ToList();

                if (stillMissing.Count > 0)
                {
                    var fallbackSql = @"
                        SELECT ds.SchemeCode, ds.FundName
                        FROM detailedschemes ds
                        INNER JOIN (
                            SELECT SchemeCode, MAX(NavDate) AS LatestDate
                            FROM detailedschemes
                            WHERE SchemeCode IN @SchemeCodes
                              AND FundName IS NOT NULL
                              AND FundName <> ''
                            GROUP BY SchemeCode
                        ) latest
                            ON  ds.SchemeCode = latest.SchemeCode
                            AND ds.NavDate    = latest.LatestDate
                        WHERE ds.FundName IS NOT NULL
                          AND ds.FundName <> ''";

                    var fallbackRows = await connection.QueryAsync<FundNameRow>(
                        fallbackSql, new { SchemeCodes = stillMissing });

                    foreach (var row in fallbackRows)
                    {
                        if (!string.IsNullOrWhiteSpace(row.FundName))
                        {
                            var trimmed = row.FundName.Trim();
                            result[row.SchemeCode] = trimmed;
                            _cache?.Set($"nav:fundname:{row.SchemeCode.Trim().ToUpperInvariant()}", trimmed, TimeSpan.FromMinutes(30));
                        }
                    }
                }

                // Short-cache genuine misses so missing fund metadata doesn't re-scan history each request.
                foreach (var code in missingCodes)
                {
                    if (!result.ContainsKey(code))
                        _cache?.Set($"nav:fundname:{code.ToUpperInvariant()}", string.Empty, TimeSpan.FromMinutes(2));
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Error fetching FundName values from DetailedSchemes");
            }

            return result;
        }

        private class NavRow
        {
            public string SchemeCode { get; set; } = string.Empty;
            public decimal NAV { get; set; }
        }

        private class FundNameRow
        {
            public string SchemeCode { get; set; } = string.Empty;
            public string FundName { get; set; } = string.Empty;
        }
    }
}