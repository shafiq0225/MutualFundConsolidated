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
    /// Computes portfolio asset-class allocation (Equity / Debt / Commodities / Hybrid)
    /// weighted by folio-aggregated current market value, respecting Member, Scheme,
    /// and Order Date Range filters.
    /// </summary>
    public class GetPortfolioAssetSplitQuery
    {
        private static readonly string[] CanonicalOrder = { "Equity", "Debt", "Commodities", "Hybrid" };

        private readonly string _connString;
        private readonly ILogger<GetPortfolioAssetSplitQuery> _logger;
        private readonly IMemoryCache? _cache;

        public GetPortfolioAssetSplitQuery(
            IConfiguration configuration,
            ILogger<GetPortfolioAssetSplitQuery> logger,
            IMemoryCache? cache = null)
        {
            _connString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured.");
            _logger = logger;
            _cache = cache;
        }

        public async Task<Result<PortfolioAssetSplitResponseDto>> ExecuteAsync(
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

                var stamp = await conn.QuerySingleAsync<AssetSplitCacheStamp>(
                    new CommandDefinition(@"
                        SELECT
                            (SELECT COUNT(*) FROM holdings WHERE IsActive = 1) AS HoldingCount,
                            (SELECT COALESCE(MAX(CreatedAt), '1970-01-01') FROM holdings WHERE IsActive = 1) AS MaxHoldingCreated,
                            (SELECT COALESCE(MAX(UpdatedAt), '1970-01-01') FROM investmentorders) AS MaxOrderUpdated,
                            (SELECT COUNT(*) FROM portfoliosnapshots) AS SnapshotCount,
                            (SELECT COALESCE(MAX(SnapshotDate), '1970-01-01') FROM portfoliosnapshots) AS MaxSnapshotDate",
                        cancellationToken: ct));

                var cacheKey =
                    $"PORTFOLIO_ASSET_SPLIT:{(hasInvestor ? investorUserId : "ALL")}:{alternatePan ?? ""}:{normalizedScheme ?? "ALL"}:{fromDate?.ToString("yyyyMMdd") ?? ""}:{toDate?.ToString("yyyyMMdd") ?? ""}:{stamp.HoldingCount}:{stamp.MaxHoldingCreated.Ticks}:{stamp.MaxOrderUpdated.Ticks}:{stamp.SnapshotCount}:{stamp.MaxSnapshotDate.Ticks}";

                if (_cache != null
                    && _cache.TryGetValue(cacheKey, out PortfolioAssetSplitResponseDto? cached)
                    && cached != null)
                {
                    return Result<PortfolioAssetSplitResponseDto>.Success(cached);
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

                var rows = (await conn.QueryAsync<AssetHoldingRow>(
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
                    var empty = new PortfolioAssetSplitResponseDto();
                    _cache?.Set(cacheKey, empty, TimeSpan.FromMinutes(30));
                    return Result<PortfolioAssetSplitResponseDto>.Success(empty);
                }

                // Group per holding's SchemeCode classification first so multi-word name variants
                // sharing one SchemeCode always classify consistently.
                var schemeClassByCode = rows
                    .GroupBy(r => r.SchemeCode)
                    .ToDictionary(
                        g => g.Key,
                        g =>
                        {
                            var canonicalName = g.Select(x => x.SchemeName)
                                .OrderByDescending(n => n?.Length ?? 0)
                                .FirstOrDefault();
                            return SchemeAssetClassifier.ResolveAssetClass(canonicalName);
                        });

                var grouped = rows
                    .GroupBy(r => schemeClassByCode[r.SchemeCode])
                    .Select(g =>
                    {
                        var invested = Math.Round(g.Sum(x => x.InvestedAmount), 2, MidpointRounding.AwayFromZero);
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
                        var retPct = invested > 0m
                            ? Math.Round((pl / invested) * 100m, 2, MidpointRounding.AwayFromZero)
                            : 0m;

                        return new AssetSplitItemDto
                        {
                            AssetClass = g.Key,
                            InvestedAmount = invested,
                            CurrentValue = current,
                            ProfitLoss = pl,
                            ReturnPercent = retPct,
                            SchemeCount = g.Select(x => x.SchemeCode).Distinct().Count(),
                            Color = SchemeAssetClassifier.GetAssetClassColor(g.Key)
                        };
                    })
                    .OrderByDescending(x => x.CurrentValue)
                    .ThenBy(x =>
                    {
                        var idx = Array.IndexOf(CanonicalOrder, x.AssetClass);
                        return idx >= 0 ? idx : 99;
                    })
                    .ToList();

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

                SchemeAssetClassifier.AllocateRoundedPercentages(grouped, item => item.CurrentValue, (item, pct) => item.AllocationPercent = pct);

                var dto = new PortfolioAssetSplitResponseDto
                {
                    TotalInvested = totalInvested,
                    TotalCurrentValue = totalCurrent,
                    TotalProfitLoss = totalPl,
                    OverallReturnPercent = overallPct,
                    TotalSchemes = rows.Select(r => r.SchemeCode).Distinct().Count(),
                    Items = grouped
                };

                _cache?.Set(cacheKey, dto, TimeSpan.FromMinutes(30));
                return Result<PortfolioAssetSplitResponseDto>.Success(dto);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error computing portfolio asset split for investor {InvestorUserId}", investorUserId);
                return Result<PortfolioAssetSplitResponseDto>.Failure("Failed to compute portfolio asset split.");
            }
        }

        private sealed class AssetSplitCacheStamp
        {
            public long HoldingCount { get; set; }
            public DateTime MaxHoldingCreated { get; set; }
            public DateTime MaxOrderUpdated { get; set; }
            public long SnapshotCount { get; set; }
            public DateTime MaxSnapshotDate { get; set; }
        }

        private sealed class AssetHoldingRow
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
