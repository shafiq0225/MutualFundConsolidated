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
    /// Computes scheme-by-scheme portfolio weight, invested, current market value,
    /// P&amp;L, and return % for all active holdings matching the Member and Order Date Range filters.
    /// </summary>
    public class GetPortfolioSchemeBreakdownQuery
    {
        private readonly string _connString;
        private readonly ILogger<GetPortfolioSchemeBreakdownQuery> _logger;
        private readonly IMemoryCache? _cache;

        public GetPortfolioSchemeBreakdownQuery(
            IConfiguration configuration,
            ILogger<GetPortfolioSchemeBreakdownQuery> logger,
            IMemoryCache? cache = null)
        {
            _connString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured.");
            _logger = logger;
            _cache = cache;
        }

        public async Task<Result<PortfolioSchemeBreakdownResponseDto>> ExecuteAsync(
            string? investorUserId = null,
            string? alternatePan = null,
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

                var stamp = await conn.QuerySingleAsync<BreakdownCacheStamp>(
                    new CommandDefinition(@"
                        SELECT
                            (SELECT COUNT(*) FROM holdings WHERE IsActive = 1) AS HoldingCount,
                            (SELECT COALESCE(MAX(CreatedAt), '1970-01-01') FROM holdings WHERE IsActive = 1) AS MaxHoldingCreated,
                            (SELECT COALESCE(MAX(UpdatedAt), '1970-01-01') FROM investmentorders) AS MaxOrderUpdated,
                            (SELECT COUNT(*) FROM portfoliosnapshots) AS SnapshotCount,
                            (SELECT COALESCE(MAX(SnapshotDate), '1970-01-01') FROM portfoliosnapshots) AS MaxSnapshotDate",
                        cancellationToken: ct));

                var cacheKey =
                    $"PORTFOLIO_SCHEME_BREAKDOWN:{(hasInvestor ? investorUserId : "ALL")}:{alternatePan ?? ""}:{fromDate?.ToString("yyyyMMdd") ?? ""}:{toDate?.ToString("yyyyMMdd") ?? ""}:{stamp.HoldingCount}:{stamp.MaxHoldingCreated.Ticks}:{stamp.MaxOrderUpdated.Ticks}:{stamp.SnapshotCount}:{stamp.MaxSnapshotDate.Ticks}";

                if (_cache != null
                    && _cache.TryGetValue(cacheKey, out PortfolioSchemeBreakdownResponseDto? cached)
                    && cached != null)
                {
                    return Result<PortfolioSchemeBreakdownResponseDto>.Success(cached);
                }

                var sql = $@"
                    SELECT h.InvestorUserId,
                           h.SchemeCode,
                           h.SchemeName,
                           COALESCE(NULLIF(TRIM(h.FundName), ''), se.FundName, '') AS FundName,
                           COALESCE(h.FolioNumber, '') AS FolioNumber,
                           h.PurchaseDate,
                           h.PurchaseNAV,
                           h.Units,
                           h.InvestedAmount,
                           COALESCE(ps.CurrentNAV, 0) AS CurrentNAV,
                           COALESCE(ps.CurrentValue, h.InvestedAmount) AS CurrentValue
                    FROM holdings h
                    LEFT JOIN schemeenrollments se ON se.SchemeCode = h.SchemeCode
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
                      {(fromDate.HasValue ? "AND h.PurchaseDate >= @FromDate" : string.Empty)}
                      {(toDate.HasValue ? "AND h.PurchaseDate < @ToDateExclusive" : string.Empty)}";

                var rows = (await conn.QueryAsync<SchemeHoldingRow>(
                    new CommandDefinition(sql, new
                    {
                        InvestorId = investorUserId ?? string.Empty,
                        AltPan = alternatePan ?? string.Empty,
                        FromDate = fromDate?.Date,
                        ToDateExclusive = toDate?.Date.AddDays(1)
                    }, cancellationToken: ct))).ToList();

                if (!rows.Any())
                {
                    var empty = new PortfolioSchemeBreakdownResponseDto();
                    _cache?.Set(cacheKey, empty, TimeSpan.FromMinutes(30));
                    return Result<PortfolioSchemeBreakdownResponseDto>.Success(empty);
                }

                var schemes = rows
                    .GroupBy(r => r.SchemeCode)
                    .Select(g =>
                    {
                        var canonicalName = g.Select(x => x.SchemeName)
                            .Where(n => !string.IsNullOrWhiteSpace(n))
                            .OrderByDescending(n => n.Length)
                            .FirstOrDefault() ?? g.Key;
                        var fundName = g.Select(x => x.FundName)
                            .FirstOrDefault(f => !string.IsNullOrWhiteSpace(f)) ?? string.Empty;
                        var assetClass = SchemeAssetClassifier.ResolveAssetClass(canonicalName);
                        var subCategory = SchemeAssetClassifier.ResolveShortSubCategory(canonicalName);

                        var invested = Math.Round(g.Sum(x => x.InvestedAmount), 2, MidpointRounding.AwayFromZero);
                        var units = Math.Round(g.Sum(x => x.Units), 4, MidpointRounding.AwayFromZero);
                        var current = PortfolioMapper.CalculateAggregateCurrentValue(
                            g.Select(x => new PortfolioMapper.ValuationItem(
                                x.InvestorUserId,
                                x.SchemeCode,
                                x.FolioNumber,
                                x.Units,
                                x.PurchaseNAV,
                                x.InvestedAmount,
                                x.CurrentNAV,
                                x.CurrentValue)));
                        var pl = Math.Round(current - invested, 2, MidpointRounding.AwayFromZero);
                        var pct = invested > 0m
                            ? Math.Round((pl / invested) * 100m, 2, MidpointRounding.AwayFromZero)
                            : 0m;
                        var latestNav = g.Select(x => x.CurrentNAV).Where(n => n > 0m).DefaultIfEmpty(0m).Max();

                        return new SchemeBreakdownItemDto
                        {
                            SchemeCode = g.Key,
                            SchemeName = canonicalName,
                            FundName = fundName,
                            AssetClass = assetClass,
                            SubCategory = subCategory,
                            Color = SchemeAssetClassifier.GetAssetClassColor(assetClass),
                            LotCount = g.Count(),
                            Units = units,
                            InvestedAmount = invested,
                            CurrentValue = current,
                            ProfitLoss = pl,
                            ReturnPercent = pct,
                            LatestNav = latestNav,
                            FirstPurchaseDate = g.Min(x => x.PurchaseDate.Date)
                        };
                    })
                    .OrderByDescending(s => s.CurrentValue)
                    .ThenBy(s => s.SchemeName)
                    .ToList();

                SchemeAssetClassifier.AllocateRoundedPercentages(
                    schemes,
                    s => s.CurrentValue,
                    (s, pct) => s.PortfolioWeightPercent = pct);

                var totalInvested = Math.Round(rows.Sum(r => r.InvestedAmount), 2, MidpointRounding.AwayFromZero);
                var totalCurrent = PortfolioMapper.CalculateAggregateCurrentValue(
                    rows.Select(x => new PortfolioMapper.ValuationItem(
                        x.InvestorUserId,
                        x.SchemeCode,
                        x.FolioNumber,
                        x.Units,
                        x.PurchaseNAV,
                        x.InvestedAmount,
                        x.CurrentNAV,
                        x.CurrentValue)));
                var totalPl = Math.Round(totalCurrent - totalInvested, 2, MidpointRounding.AwayFromZero);
                var overallPct = totalInvested > 0m
                    ? Math.Round((totalPl / totalInvested) * 100m, 2, MidpointRounding.AwayFromZero)
                    : 0m;

                var dto = new PortfolioSchemeBreakdownResponseDto
                {
                    TotalInvested = totalInvested,
                    TotalCurrentValue = totalCurrent,
                    TotalProfitLoss = totalPl,
                    OverallReturnPercent = overallPct,
                    TotalSchemes = schemes.Count,
                    Schemes = schemes
                };

                _cache?.Set(cacheKey, dto, TimeSpan.FromMinutes(30));
                return Result<PortfolioSchemeBreakdownResponseDto>.Success(dto);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error computing scheme breakdown for investor {InvestorUserId}", investorUserId);
                return Result<PortfolioSchemeBreakdownResponseDto>.Failure("Failed to compute scheme breakdown.");
            }
        }

        private sealed class BreakdownCacheStamp
        {
            public long HoldingCount { get; set; }
            public DateTime MaxHoldingCreated { get; set; }
            public DateTime MaxOrderUpdated { get; set; }
            public long SnapshotCount { get; set; }
            public DateTime MaxSnapshotDate { get; set; }
        }

        private sealed class SchemeHoldingRow
        {
            public string InvestorUserId { get; set; } = string.Empty;
            public string SchemeCode { get; set; } = string.Empty;
            public string SchemeName { get; set; } = string.Empty;
            public string FundName { get; set; } = string.Empty;
            public string FolioNumber { get; set; } = string.Empty;
            public DateTime PurchaseDate { get; set; }
            public decimal PurchaseNAV { get; set; }
            public decimal Units { get; set; }
            public decimal InvestedAmount { get; set; }
            public decimal CurrentNAV { get; set; }
            public decimal CurrentValue { get; set; }
        }
    }
}
