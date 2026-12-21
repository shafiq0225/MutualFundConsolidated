using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MutualFund.Investment.Application.Portfolio.Dtos;
using MutualFund.Investment.Domain.Common;
using MySqlConnector;

namespace MutualFund.Investment.Application.Portfolio.Queries
{
    /// <summary>
    /// Builds a daily time-series comparing Cumulative Invested vs Current Market Value
    /// across order/NAV dates, respecting Member, Scheme, and Order Date Range filters.
    /// Reuses PortfolioMapper.CalculateAggregateCurrentValue for exact CAMS folio parity.
    /// </summary>
    public class GetPortfolioHistoryQuery
    {
        private readonly string _connString;
        private readonly ILogger<GetPortfolioHistoryQuery> _logger;
        private readonly IMemoryCache? _cache;

        public GetPortfolioHistoryQuery(
            IConfiguration configuration,
            ILogger<GetPortfolioHistoryQuery> logger,
            IMemoryCache? cache = null)
        {
            _connString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured.");
            _logger = logger;
            _cache = cache;
        }

        public async Task<Result<PortfolioHistoryResponseDto>> ExecuteAsync(
            string? investorUserId = null,
            string? alternatePan = null,
            string? schemeCode = null,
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

                var normalizedScheme = !string.IsNullOrWhiteSpace(schemeCode)
                    && !string.Equals(schemeCode, "all", StringComparison.OrdinalIgnoreCase)
                    ? schemeCode.Trim()
                    : null;

                var stamp = await conn.QuerySingleAsync<HistoryCacheStamp>(
                    new CommandDefinition(@"
                        SELECT
                            (SELECT COUNT(*) FROM holdings WHERE IsActive = 1) AS HoldingCount,
                            (SELECT COALESCE(MAX(CreatedAt), '1970-01-01') FROM holdings WHERE IsActive = 1) AS MaxHoldingCreated,
                            (SELECT COALESCE(MAX(UpdatedAt), '1970-01-01') FROM investmentorders) AS MaxOrderUpdated,
                            (SELECT COUNT(*) FROM detailedschemes) AS DetailedCount,
                            (SELECT COALESCE(MAX(NavDate), '1970-01-01') FROM detailedschemes) AS MaxNavDate",
                        cancellationToken: ct));

                var cacheKey =
                    $"PORTFOLIO_HIST:{(hasInvestor ? investorUserId : "ALL")}:{alternatePan ?? ""}:{normalizedScheme ?? "ALL"}:{fromDate?.ToString("yyyyMMdd") ?? ""}:{toDate?.ToString("yyyyMMdd") ?? ""}:{stamp.HoldingCount}:{stamp.MaxHoldingCreated.Ticks}:{stamp.MaxOrderUpdated.Ticks}:{stamp.DetailedCount}:{stamp.MaxNavDate.Ticks}";

                if (_cache != null
                    && _cache.TryGetValue(cacheKey, out PortfolioHistoryResponseDto? cached)
                    && cached != null)
                {
                    return Result<PortfolioHistoryResponseDto>.Success(cached);
                }

                var holdingSql = $@"
                    SELECT h.InvestorUserId,
                           h.SchemeCode,
                           COALESCE(h.FolioNumber, '') AS FolioNumber,
                           h.PurchaseDate,
                           h.PurchaseNAV,
                           h.InvestedAmount,
                           h.Units
                    FROM holdings h
                    WHERE h.IsActive = 1
                      {(hasInvestor ? "AND (h.InvestorUserId = @InvestorId OR (@AltPan <> '' AND h.InvestorUserId = @AltPan))" : string.Empty)}
                      {(normalizedScheme != null ? "AND h.SchemeCode = @SchemeCode" : string.Empty)}
                      {(fromDate.HasValue ? "AND h.PurchaseDate >= @FromDate" : string.Empty)}
                      {(toDate.HasValue ? "AND h.PurchaseDate < @ToDateExclusive" : string.Empty)}
                    ORDER BY h.PurchaseDate ASC, h.Id ASC";

                var holdings = (await conn.QueryAsync<HoldingLotRow>(
                    new CommandDefinition(holdingSql, new
                    {
                        InvestorId = investorUserId ?? string.Empty,
                        AltPan = alternatePan ?? string.Empty,
                        SchemeCode = normalizedScheme ?? string.Empty,
                        FromDate = fromDate?.Date,
                        ToDateExclusive = toDate?.Date.AddDays(1)
                    }, cancellationToken: ct))).ToList();

                if (!holdings.Any())
                {
                    var emptyDto = new PortfolioHistoryResponseDto
                    {
                        HasCompleteNavHistory = true
                    };
                    _cache?.Set(cacheKey, emptyDto, TimeSpan.FromMinutes(30));
                    return Result<PortfolioHistoryResponseDto>.Success(emptyDto);
                }

                var minPurchaseDate = holdings.Min(h => h.PurchaseDate.Date);
                var schemeCodes = holdings.Select(h => h.SchemeCode).Distinct().ToList();

                var navRows = (await conn.QueryAsync<NavPointRow>(
                    new CommandDefinition(@"
                        SELECT SchemeCode, NavDate, Nav
                        FROM detailedschemes
                        WHERE SchemeCode IN @SchemeCodes
                          AND NavDate >= @NavStart
                        ORDER BY SchemeCode ASC, NavDate ASC",
                        new
                        {
                            SchemeCodes = schemeCodes,
                            NavStart = minPurchaseDate.AddDays(-10)
                        }, cancellationToken: ct))).ToList();

                var navByScheme = new Dictionary<string, List<(DateTime Date, decimal Nav)>>();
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
                    {
                        list[^1] = (day, row.Nav);
                    }
                    else
                    {
                        list.Add((day, row.Nav));
                    }

                    if (day >= minPurchaseDate)
                    {
                        dateSet.Add(day);
                    }
                }

                foreach (var h in holdings)
                {
                    dateSet.Add(h.PurchaseDate.Date);
                }

                bool hasCompleteNav = true;
                foreach (var code in schemeCodes)
                {
                    var firstSchemePurchase = holdings
                        .Where(h => h.SchemeCode == code)
                        .Min(h => h.PurchaseDate.Date);

                    if (!navByScheme.TryGetValue(code, out var list)
                        || list.Count == 0
                        || list[0].Date > firstSchemePurchase.AddDays(7))
                    {
                        hasCompleteNav = false;
                        break;
                    }
                }

                var navIndex = schemeCodes.ToDictionary(c => c, _ => -1);
                var latestNav = schemeCodes.ToDictionary(c => c, _ => 0m);
                var activeHoldings = new List<HoldingLotRow>(holdings.Count);
                int holdingCursor = 0;
                decimal cumulativeInvested = 0m;

                var points = new List<PortfolioHistoryPointDto>(dateSet.Count);

                foreach (var d in dateSet)
                {
                    foreach (var code in schemeCodes)
                    {
                        if (!navByScheme.TryGetValue(code, out var list)) continue;
                        int idx = navIndex[code];
                        while (idx + 1 < list.Count && list[idx + 1].Date <= d)
                        {
                            idx++;
                        }
                        if (idx >= 0 && idx != navIndex[code])
                        {
                            navIndex[code] = idx;
                            latestNav[code] = list[idx].Nav;
                        }
                    }

                    while (holdingCursor < holdings.Count && holdings[holdingCursor].PurchaseDate.Date <= d)
                    {
                        var lot = holdings[holdingCursor];
                        activeHoldings.Add(lot);
                        cumulativeInvested += lot.InvestedAmount;
                        holdingCursor++;
                    }

                    var currentValue = PortfolioMapper.CalculateAggregateCurrentValue(
                        activeHoldings.Select(h =>
                        {
                            var nav = latestNav.GetValueOrDefault(h.SchemeCode, 0m);
                            return new PortfolioMapper.ValuationItem(
                                h.InvestorUserId,
                                h.SchemeCode,
                                h.FolioNumber,
                                h.Units,
                                h.PurchaseNAV,
                                h.InvestedAmount,
                                nav,
                                h.InvestedAmount);
                        }));

                    var investedRounded = Math.Round(cumulativeInvested, 2, MidpointRounding.AwayFromZero);
                    var profitLoss = Math.Round(currentValue - investedRounded, 2, MidpointRounding.AwayFromZero);
                    var returnPct = investedRounded > 0m
                        ? Math.Round((profitLoss / investedRounded) * 100m, 2, MidpointRounding.AwayFromZero)
                        : 0m;

                    points.Add(new PortfolioHistoryPointDto
                    {
                        Date = d.ToString("yyyy-MM-dd"),
                        Invested = investedRounded,
                        CurrentValue = currentValue,
                        ProfitLoss = profitLoss,
                        ReturnPercent = returnPct
                    });
                }

                var last = points[^1];
                var dto = new PortfolioHistoryResponseDto
                {
                    StartDate = dateSet.Min,
                    EndDate = dateSet.Max,
                    LatestInvested = last.Invested,
                    LatestCurrentValue = last.CurrentValue,
                    LatestProfitLoss = last.ProfitLoss,
                    LatestReturnPercent = last.ReturnPercent,
                    IsLatestProfit = last.ProfitLoss >= 0m,
                    HasCompleteNavHistory = hasCompleteNav,
                    PointCount = points.Count,
                    Points = points
                };

                _cache?.Set(cacheKey, dto, TimeSpan.FromMinutes(30));
                return Result<PortfolioHistoryResponseDto>.Success(dto);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error computing portfolio history for investor {InvestorUserId}", investorUserId);
                return Result<PortfolioHistoryResponseDto>.Failure("Failed to compute portfolio history.");
            }
        }

        private sealed class HistoryCacheStamp
        {
            public long HoldingCount { get; set; }
            public DateTime MaxHoldingCreated { get; set; }
            public DateTime MaxOrderUpdated { get; set; }
            public long DetailedCount { get; set; }
            public DateTime MaxNavDate { get; set; }
        }

        private sealed class HoldingLotRow
        {
            public string InvestorUserId { get; set; } = string.Empty;
            public string SchemeCode { get; set; } = string.Empty;
            public string FolioNumber { get; set; } = string.Empty;
            public DateTime PurchaseDate { get; set; }
            public decimal PurchaseNAV { get; set; }
            public decimal InvestedAmount { get; set; }
            public decimal Units { get; set; }
        }

        private sealed class NavPointRow
        {
            public string SchemeCode { get; set; } = string.Empty;
            public DateTime NavDate { get; set; }
            public decimal Nav { get; set; }
        }
    }
}
