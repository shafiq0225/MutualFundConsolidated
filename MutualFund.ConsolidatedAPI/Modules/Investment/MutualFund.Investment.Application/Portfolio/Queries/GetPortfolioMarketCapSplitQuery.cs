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
    /// Computes estimated Large Cap / Mid Cap / Small Cap breakdown across the portfolio's
    /// Equity sleeve weighted by folio-aggregated current market value, respecting Member,
    /// Scheme, and Order Date Range filters.
    /// </summary>
    public class GetPortfolioMarketCapSplitQuery
    {
        private readonly string _connString;
        private readonly ILogger<GetPortfolioMarketCapSplitQuery> _logger;
        private readonly IMemoryCache? _cache;

        public GetPortfolioMarketCapSplitQuery(
            IConfiguration configuration,
            ILogger<GetPortfolioMarketCapSplitQuery> logger,
            IMemoryCache? cache = null)
        {
            _connString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured.");
            _logger = logger;
            _cache = cache;
        }

        public async Task<Result<PortfolioMarketCapSplitResponseDto>> ExecuteAsync(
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

                var stamp = await conn.QuerySingleAsync<MarketCapCacheStamp>(
                    new CommandDefinition(@"
                        SELECT
                            (SELECT COUNT(*) FROM holdings WHERE IsActive = 1) AS HoldingCount,
                            (SELECT COALESCE(MAX(CreatedAt), '1970-01-01') FROM holdings WHERE IsActive = 1) AS MaxHoldingCreated,
                            (SELECT COALESCE(MAX(UpdatedAt), '1970-01-01') FROM investmentorders) AS MaxOrderUpdated,
                            (SELECT COUNT(*) FROM portfoliosnapshots) AS SnapshotCount,
                            (SELECT COALESCE(MAX(SnapshotDate), '1970-01-01') FROM portfoliosnapshots) AS MaxSnapshotDate",
                        cancellationToken: ct));

                var cacheKey =
                    $"PORTFOLIO_MCAP_SPLIT:{(hasInvestor ? investorUserId : "ALL")}:{alternatePan ?? ""}:{normalizedScheme ?? "ALL"}:{fromDate?.ToString("yyyyMMdd") ?? ""}:{toDate?.ToString("yyyyMMdd") ?? ""}:{stamp.HoldingCount}:{stamp.MaxHoldingCreated.Ticks}:{stamp.MaxOrderUpdated.Ticks}:{stamp.SnapshotCount}:{stamp.MaxSnapshotDate.Ticks}";

                if (_cache != null
                    && _cache.TryGetValue(cacheKey, out PortfolioMarketCapSplitResponseDto? cached)
                    && cached != null)
                {
                    return Result<PortfolioMarketCapSplitResponseDto>.Success(cached);
                }

                var sql = $@"
                    SELECT h.InvestorUserId,
                           h.SchemeCode,
                           h.SchemeName,
                           COALESCE(h.FolioNumber, '') AS FolioNumber,
                           h.PurchaseNAV,
                           h.Units,
                           h.InvestedAmount,
                           COALESCE(ps.CurrentNAV, 0) AS CurrentNAV,
                           COALESCE(ps.CurrentValue, h.InvestedAmount) AS CurrentValue
                    FROM holdings h
                    LEFT JOIN (
                        SELECT s1.HoldingId, s1.CurrentNAV, s1.CurrentValue
                        FROM portfoliosnapshots s1
                        INNER JOIN (
                            SELECT HoldingId, MAX(SnapshotDate) AS MaxDate
                            FROM portfoliosnapshots
                            GROUP BY HoldingId
                        ) s2 ON s1.HoldingId = s2.HoldingId AND s1.SnapshotDate = s2.MaxDate
                    ) ps ON ps.HoldingId = h.Id
                    WHERE h.IsActive = 1
                      {(hasInvestor ? "AND (h.InvestorUserId = @InvestorId OR (@AltPan <> '' AND h.InvestorUserId = @AltPan))" : string.Empty)}
                      {(normalizedScheme != null ? "AND h.SchemeCode = @SchemeCode" : string.Empty)}
                      {(fromDate.HasValue ? "AND h.PurchaseDate >= @FromDate" : string.Empty)}
                      {(toDate.HasValue ? "AND h.PurchaseDate < @ToDateExclusive" : string.Empty)}";

                var rows = (await conn.QueryAsync<MarketCapHoldingRow>(
                    new CommandDefinition(sql, new
                    {
                        InvestorId = investorUserId ?? string.Empty,
                        AltPan = alternatePan ?? string.Empty,
                        SchemeCode = normalizedScheme ?? string.Empty,
                        FromDate = fromDate?.Date,
                        ToDateExclusive = toDate?.Date.AddDays(1)
                    }, cancellationToken: ct))).ToList();

                if (!rows.Any())
                {
                    var empty = new PortfolioMarketCapSplitResponseDto();
                    _cache?.Set(cacheKey, empty, TimeSpan.FromMinutes(30));
                    return Result<PortfolioMarketCapSplitResponseDto>.Success(empty);
                }

                var totalPortfolioCurrent = PortfolioMapper.CalculateAggregateCurrentValue(
                    rows.Select(x => new PortfolioMapper.ValuationItem(
                        x.InvestorUserId,
                        x.SchemeCode,
                        x.FolioNumber,
                        x.Units,
                        x.PurchaseNAV,
                        x.InvestedAmount,
                        x.CurrentNAV,
                        x.CurrentValue)));

                var equityGroups = rows
                    .GroupBy(r => r.SchemeCode)
                    .Select(g =>
                    {
                        var canonicalName = g.Select(x => x.SchemeName)
                            .OrderByDescending(n => n?.Length ?? 0)
                            .FirstOrDefault() ?? string.Empty;
                        return new
                        {
                            SchemeCode = g.Key,
                            SchemeName = canonicalName,
                            AssetClass = SchemeAssetClassifier.ResolveAssetClass(canonicalName),
                            Lots = g.ToList()
                        };
                    })
                    .Where(g => g.AssetClass == "Equity")
                    .ToList();

                if (!equityGroups.Any())
                {
                    var nonEquity = new PortfolioMarketCapSplitResponseDto
                    {
                        TotalPortfolioCurrentValue = totalPortfolioCurrent
                    };
                    _cache?.Set(cacheKey, nonEquity, TimeSpan.FromMinutes(30));
                    return Result<PortfolioMarketCapSplitResponseDto>.Success(nonEquity);
                }

                decimal equityInvested = 0m;
                decimal equityCurrent = 0m;
                decimal largeRaw = 0m;
                decimal midRaw = 0m;
                decimal smallRaw = 0m;
                int largeCount = 0;
                int midCount = 0;
                int smallCount = 0;

                foreach (var sg in equityGroups)
                {
                    equityInvested += sg.Lots.Sum(x => x.InvestedAmount);
                    var schemeVal = PortfolioMapper.CalculateAggregateCurrentValue(
                        sg.Lots.Select(x => new PortfolioMapper.ValuationItem(
                            x.InvestorUserId,
                            x.SchemeCode,
                            x.FolioNumber,
                            x.Units,
                            x.PurchaseNAV,
                            x.InvestedAmount,
                            x.CurrentNAV,
                            x.CurrentValue)));
                    equityCurrent += schemeVal;

                    var weights = SchemeAssetClassifier.ResolveMarketCapWeights(sg.SchemeCode, sg.SchemeName);
                    if (weights.Large > 0m)
                    {
                        largeRaw += schemeVal * weights.Large;
                        largeCount++;
                    }
                    if (weights.Mid > 0m)
                    {
                        midRaw += schemeVal * weights.Mid;
                        midCount++;
                    }
                    if (weights.Small > 0m)
                    {
                        smallRaw += schemeVal * weights.Small;
                        smallCount++;
                    }
                }

                equityInvested = Math.Round(equityInvested, 2, MidpointRounding.AwayFromZero);
                equityCurrent = Math.Round(equityCurrent, 2, MidpointRounding.AwayFromZero);

                var items = new List<MarketCapSplitItemDto>();
                void AddBucket(string cap, decimal rawVal, int count)
                {
                    if (rawVal <= 0m && count == 0) return;
                    items.Add(new MarketCapSplitItemDto
                    {
                        MarketCap = cap,
                        EstimatedValue = Math.Round(rawVal, 2, MidpointRounding.AwayFromZero),
                        ContributingSchemes = count,
                        Color = SchemeAssetClassifier.GetMarketCapColor(cap)
                    });
                }

                AddBucket("Large Cap", largeRaw, largeCount);
                AddBucket("Mid Cap", midRaw, midCount);
                AddBucket("Small Cap", smallRaw, smallCount);

                // Reconcile any 1-paise rounding difference onto the largest market-cap sleeve
                if (items.Count > 0 && equityCurrent > 0m)
                {
                    var roundedSum = items.Sum(i => i.EstimatedValue);
                    var diff = equityCurrent - roundedSum;
                    if (diff != 0m)
                    {
                        var largest = items.OrderByDescending(i => i.EstimatedValue).First();
                        largest.EstimatedValue = Math.Round(largest.EstimatedValue + diff, 2, MidpointRounding.AwayFromZero);
                    }
                }

                SchemeAssetClassifier.AllocateRoundedPercentages(
                    items,
                    item => item.EstimatedValue,
                    (item, pct) => item.AllocationPercent = pct);

                var equitySharePct = totalPortfolioCurrent > 0m
                    ? Math.Round((equityCurrent / totalPortfolioCurrent) * 100m, 2, MidpointRounding.AwayFromZero)
                    : 0m;

                var dto = new PortfolioMarketCapSplitResponseDto
                {
                    EquityTotalInvested = equityInvested,
                    EquityTotalCurrentValue = equityCurrent,
                    TotalPortfolioCurrentValue = totalPortfolioCurrent,
                    EquitySharePercent = equitySharePct,
                    EquitySchemeCount = equityGroups.Count,
                    Items = items
                };

                _cache?.Set(cacheKey, dto, TimeSpan.FromMinutes(30));
                return Result<PortfolioMarketCapSplitResponseDto>.Success(dto);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error computing market cap split for investor {InvestorUserId}", investorUserId);
                return Result<PortfolioMarketCapSplitResponseDto>.Failure("Failed to compute market cap split.");
            }
        }

        private sealed class MarketCapCacheStamp
        {
            public long HoldingCount { get; set; }
            public DateTime MaxHoldingCreated { get; set; }
            public DateTime MaxOrderUpdated { get; set; }
            public long SnapshotCount { get; set; }
            public DateTime MaxSnapshotDate { get; set; }
        }

        private sealed class MarketCapHoldingRow
        {
            public string InvestorUserId { get; set; } = string.Empty;
            public string SchemeCode { get; set; } = string.Empty;
            public string SchemeName { get; set; } = string.Empty;
            public string FolioNumber { get; set; } = string.Empty;
            public decimal PurchaseNAV { get; set; }
            public decimal Units { get; set; }
            public decimal InvestedAmount { get; set; }
            public decimal CurrentNAV { get; set; }
            public decimal CurrentValue { get; set; }
        }
    }
}
