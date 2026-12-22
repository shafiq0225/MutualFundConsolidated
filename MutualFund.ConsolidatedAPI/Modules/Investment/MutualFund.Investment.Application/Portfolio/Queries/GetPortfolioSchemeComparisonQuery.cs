using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MutualFund.Investment.Application.Portfolio.Dtos;
using MutualFund.Investment.Application.Portfolio.Helpers;
using MutualFund.Investment.Domain.Common;
using MySqlConnector;

namespace MutualFund.Investment.Application.Portfolio.Queries
{
    /// <summary>
    /// Computes aligned daily time-series across 1 to 4 selected schemes so the Analyse chart
    /// can compare scheme cumulative return %, current value, and invested capital side by side.
    /// </summary>
    public class GetPortfolioSchemeComparisonQuery
    {
        private static readonly string[] SeriesPalette = { "#5C6EA8", "#2F6F62", "#C08A2E", "#9C3B26" };
        private const int MaxCompareSchemes = 4;

        private readonly string _connString;
        private readonly ILogger<GetPortfolioSchemeComparisonQuery> _logger;
        private readonly IMemoryCache? _cache;

        public GetPortfolioSchemeComparisonQuery(
            IConfiguration configuration,
            ILogger<GetPortfolioSchemeComparisonQuery> logger,
            IMemoryCache? cache = null)
        {
            _connString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured.");
            _logger = logger;
            _cache = cache;
        }

        public async Task<Result<PortfolioSchemeComparisonResponseDto>> ExecuteAsync(
            string? investorUserId = null,
            string? alternatePan = null,
            string? schemeCodesCsv = null,
            DateTime? fromDate = null,
            DateTime? toDate = null,
            CancellationToken ct = default)
        {
            try
            {
                await using var conn = new MySqlConnection(_connString);
                await conn.OpenAsync(ct);

                var hasInvestor = !string.IsNullOrWhiteSpace(investorUserId)
                    && !string.Equals(investorUserId, "all", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(investorUserId, "family", StringComparison.OrdinalIgnoreCase);

                var requestedCodes = (schemeCodesCsv ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(MaxCompareSchemes)
                    .ToList();

                var stamp = await conn.QuerySingleAsync<ComparisonCacheStamp>(
                    new CommandDefinition(@"
                        SELECT
                            (SELECT COUNT(*) FROM holdings WHERE IsActive = 1) AS HoldingCount,
                            (SELECT COALESCE(MAX(CreatedAt), '1970-01-01') FROM holdings WHERE IsActive = 1) AS MaxHoldingCreated,
                            (SELECT COALESCE(MAX(UpdatedAt), '1970-01-01') FROM investmentorders) AS MaxOrderUpdated,
                            (SELECT COUNT(*) FROM detailedschemes) AS DetailedCount,
                            (SELECT COALESCE(MAX(NavDate), '1970-01-01') FROM detailedschemes) AS MaxNavDate",
                        cancellationToken: ct));

                var codesKey = requestedCodes.Any() ? string.Join(",", requestedCodes) : "AUTO_TOP3";
                var cacheKey =
                    $"PORTFOLIO_SCHEME_CMP:{(hasInvestor ? investorUserId : "ALL")}:{alternatePan ?? ""}:{codesKey}:{fromDate?.ToString("yyyyMMdd") ?? ""}:{toDate?.ToString("yyyyMMdd") ?? ""}:{stamp.HoldingCount}:{stamp.MaxHoldingCreated.Ticks}:{stamp.MaxOrderUpdated.Ticks}:{stamp.DetailedCount}:{stamp.MaxNavDate.Ticks}";

                if (_cache != null
                    && _cache.TryGetValue(cacheKey, out PortfolioSchemeComparisonResponseDto? cached)
                    && cached != null)
                {
                    return Result<PortfolioSchemeComparisonResponseDto>.Success(cached);
                }

                var holdingSql = $@"
                    SELECT h.InvestorUserId,
                           h.SchemeCode,
                           h.SchemeName,
                           COALESCE(h.FolioNumber, '') AS FolioNumber,
                           h.PurchaseDate,
                           h.PurchaseNAV,
                           h.InvestedAmount,
                           h.Units
                    FROM holdings h
                    WHERE h.IsActive = 1
                      {(hasInvestor ? "AND (h.InvestorUserId = @InvestorId OR (@AltPan <> '' AND h.InvestorUserId = @AltPan))" : string.Empty)}
                      {(requestedCodes.Any() ? "AND h.SchemeCode IN @SchemeCodes" : string.Empty)}
                      {(fromDate.HasValue ? "AND h.PurchaseDate >= @FromDate" : string.Empty)}
                      {(toDate.HasValue ? "AND h.PurchaseDate < @ToDateExclusive" : string.Empty)}
                    ORDER BY h.PurchaseDate ASC, h.Id ASC";

                var allHoldings = (await conn.QueryAsync<CompareHoldingRow>(
                    new CommandDefinition(holdingSql, new
                    {
                        InvestorId = investorUserId ?? string.Empty,
                        AltPan = alternatePan ?? string.Empty,
                        SchemeCodes = requestedCodes,
                        FromDate = fromDate?.Date,
                        ToDateExclusive = toDate?.Date.AddDays(1)
                    }, cancellationToken: ct))).ToList();

                if (!allHoldings.Any())
                {
                    var empty = new PortfolioSchemeComparisonResponseDto();
                    _cache?.Set(cacheKey, empty, TimeSpan.FromMinutes(30));
                    return Result<PortfolioSchemeComparisonResponseDto>.Success(empty);
                }

                // If caller didn't pick specific codes, default to top 3 schemes by invested amount
                var targetCodes = requestedCodes.Any()
                    ? requestedCodes.Where(c => allHoldings.Any(h => string.Equals(h.SchemeCode, c, StringComparison.OrdinalIgnoreCase))).ToList()
                    : allHoldings
                        .GroupBy(h => h.SchemeCode)
                        .OrderByDescending(g => g.Sum(x => x.InvestedAmount))
                        .Take(3)
                        .Select(g => g.Key)
                        .ToList();

                var holdingsByScheme = targetCodes.ToDictionary(
                    c => c,
                    c => allHoldings.Where(h => string.Equals(h.SchemeCode, c, StringComparison.OrdinalIgnoreCase)).ToList());

                var minPurchaseDate = allHoldings
                    .Where(h => targetCodes.Contains(h.SchemeCode, StringComparer.OrdinalIgnoreCase))
                    .Min(h => h.PurchaseDate.Date);

                var navRows = (await conn.QueryAsync<CompareNavRow>(
                    new CommandDefinition(@"
                        SELECT SchemeCode, NavDate, Nav
                        FROM detailedschemes
                        WHERE SchemeCode IN @SchemeCodes
                          AND NavDate >= @NavStart
                        ORDER BY SchemeCode ASC, NavDate ASC",
                        new
                        {
                            SchemeCodes = targetCodes,
                            NavStart = minPurchaseDate.AddDays(-10)
                        }, cancellationToken: ct))).ToList();

                var navByScheme = new Dictionary<string, List<(DateTime Date, decimal Nav)>>(StringComparer.OrdinalIgnoreCase);
                var dateSet = new SortedSet<DateTime>();

                foreach (var row in navRows)
                {
                    var day = row.NavDate.Date;
                    if (!navByScheme.TryGetValue(row.SchemeCode, out var list))
                    {
                        list = new List<(DateTime Date, decimal Nav)>();
                        navByScheme[row.SchemeCode] = list;
                    }
                    if (list.Count > 0 && list[^1].Date == day)
                        list[^1] = (day, row.Nav);
                    else
                        list.Add((day, row.Nav));

                    if (day >= minPurchaseDate)
                        dateSet.Add(day);
                }

                foreach (var code in targetCodes)
                {
                    foreach (var lot in holdingsByScheme[code])
                        dateSet.Add(lot.PurchaseDate.Date);
                }

                var sortedDates = dateSet.ToList();
                var response = new PortfolioSchemeComparisonResponseDto
                {
                    Dates = sortedDates.Select(d => d.ToString("yyyy-MM-dd")).ToList()
                };

                for (int sIdx = 0; sIdx < targetCodes.Count; sIdx++)
                {
                    var code = targetCodes[sIdx];
                    var lots = holdingsByScheme[code];
                    var canonicalName = lots
                        .Select(l => l.SchemeName)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .OrderByDescending(n => n.Length)
                        .FirstOrDefault() ?? code;

                    var navList = navByScheme.GetValueOrDefault(code) ?? new List<(DateTime Date, decimal Nav)>();
                    int navPtr = -1;
                    decimal latestNav = 0m;
                    int lotPtr = 0;
                    decimal cumInvested = 0m;
                    var activeLots = new List<CompareHoldingRow>(lots.Count);

                    var retList = new List<decimal?>(sortedDates.Count);
                    var curList = new List<decimal?>(sortedDates.Count);
                    var invList = new List<decimal?>(sortedDates.Count);

                    decimal lastCur = 0m, lastInv = 0m, lastPl = 0m, lastPct = 0m;

                    foreach (var d in sortedDates)
                    {
                        while (navPtr + 1 < navList.Count && navList[navPtr + 1].Date <= d)
                        {
                            navPtr++;
                            latestNav = navList[navPtr].Nav;
                        }

                        while (lotPtr < lots.Count && lots[lotPtr].PurchaseDate.Date <= d)
                        {
                            activeLots.Add(lots[lotPtr]);
                            cumInvested += lots[lotPtr].InvestedAmount;
                            lotPtr++;
                        }

                        if (activeLots.Count == 0)
                        {
                            retList.Add(null);
                            curList.Add(null);
                            invList.Add(null);
                            continue;
                        }

                        var curVal = PortfolioMapper.CalculateAggregateCurrentValue(
                            activeLots.Select(h => new PortfolioMapper.ValuationItem(
                                h.InvestorUserId,
                                h.SchemeCode,
                                h.FolioNumber,
                                h.Units,
                                h.PurchaseNAV,
                                h.InvestedAmount,
                                latestNav,
                                h.InvestedAmount)));

                        var invRounded = Math.Round(cumInvested, 2, MidpointRounding.AwayFromZero);
                        var pl = Math.Round(curVal - invRounded, 2, MidpointRounding.AwayFromZero);
                        var pct = invRounded > 0m
                            ? Math.Round((pl / invRounded) * 100m, 2, MidpointRounding.AwayFromZero)
                            : 0m;

                        retList.Add(pct);
                        curList.Add(curVal);
                        invList.Add(invRounded);

                        lastCur = curVal;
                        lastInv = invRounded;
                        lastPl = pl;
                        lastPct = pct;
                    }

                    response.Series.Add(new SchemeComparisonSeriesDto
                    {
                        SchemeCode = code,
                        SchemeName = canonicalName,
                        AssetClass = SchemeAssetClassifier.ResolveAssetClass(canonicalName),
                        Color = SeriesPalette[sIdx % SeriesPalette.Length],
                        LatestInvested = lastInv,
                        LatestCurrentValue = lastCur,
                        LatestProfitLoss = lastPl,
                        LatestReturnPercent = lastPct,
                        ReturnPercents = retList,
                        CurrentValues = curList,
                        InvestedAmounts = invList
                    });
                }

                _cache?.Set(cacheKey, response, TimeSpan.FromMinutes(30));
                return Result<PortfolioSchemeComparisonResponseDto>.Success(response);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error computing scheme comparison for investor {InvestorUserId}", investorUserId);
                return Result<PortfolioSchemeComparisonResponseDto>.Failure("Failed to compute scheme comparison.");
            }
        }

        private sealed class ComparisonCacheStamp
        {
            public long HoldingCount { get; set; }
            public DateTime MaxHoldingCreated { get; set; }
            public DateTime MaxOrderUpdated { get; set; }
            public long DetailedCount { get; set; }
            public DateTime MaxNavDate { get; set; }
        }

        private sealed class CompareHoldingRow
        {
            public string InvestorUserId { get; set; } = string.Empty;
            public string SchemeCode { get; set; } = string.Empty;
            public string SchemeName { get; set; } = string.Empty;
            public string FolioNumber { get; set; } = string.Empty;
            public DateTime PurchaseDate { get; set; }
            public decimal PurchaseNAV { get; set; }
            public decimal InvestedAmount { get; set; }
            public decimal Units { get; set; }
        }

        private sealed class CompareNavRow
        {
            public string SchemeCode { get; set; } = string.Empty;
            public DateTime NavDate { get; set; }
            public decimal Nav { get; set; }
        }
    }
}
