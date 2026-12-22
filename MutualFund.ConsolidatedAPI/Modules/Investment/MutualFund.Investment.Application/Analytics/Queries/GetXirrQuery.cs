using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MutualFund.Investment.Application.Analytics.Dtos;
using MutualFund.Investment.Application.Portfolio.Dtos;
using MutualFund.Investment.Domain.Common;
using MutualFund.Investment.Domain.Interfaces;
using MySqlConnector;

namespace MutualFund.Investment.Application.Analytics.Queries
{
    /// <summary>
    /// Computes money-weighted (XIRR) returns from Active investment orders.
    ///
    /// Cash-flow model per order:
    ///   outflow  = −InvestedAmount        @ OrderDate
    ///   inflow   = +UnitsAllotted × latest NAV  @ valuation date (IST today)
    /// Orders missing NAV fall back to InvestedAmount as terminal value
    /// (conservative — contributes 0% return for that portion).
    ///
    /// Returns portfolio total plus per-scheme and per-investor breakdowns.
    /// </summary>
    public class GetXirrQuery
    {
        private readonly string _connString;
        private readonly INavRateService _navRateService;
        private readonly ILogger<GetXirrQuery> _logger;

        public GetXirrQuery(
            IConfiguration configuration,
            INavRateService navRateService,
            ILogger<GetXirrQuery> logger)
        {
            _connString = configuration.GetConnectionString("DefaultConnection")!;
            _navRateService = navRateService;
            _logger = logger;
        }

        public async Task<Result<XirrResponseDto>> ExecuteAsync(
            string? investorUserId = null,
            string? alternatePan = null,
            string? schemeCode = null,
            int? yearsBack = null,
            DateTime? fromDate = null,
            DateTime? toDate = null)
        {
            try
            {
                var hasInvestor = !string.IsNullOrWhiteSpace(investorUserId)
                    && !string.Equals(investorUserId, "all", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(investorUserId, "family", StringComparison.OrdinalIgnoreCase);
                var hasScheme = !string.IsNullOrWhiteSpace(schemeCode);
                var hasPeriod = yearsBack is > 0;

                var istToday = DateTime.UtcNow.AddHours(5.5).Date;
                DateTime? effectiveFromDate = fromDate?.Date ?? (hasPeriod ? istToday.AddYears(-yearsBack!.Value) : null);
                DateTime? effectiveToExclusive = toDate?.Date.AddDays(1);

                var investorClause = hasInvestor
                    ? "AND (InvestorUserId = @InvestorId OR (@AltPan <> '' AND InvestorUserId = @AltPan))"
                    : string.Empty;
                var schemeClause = hasScheme ? "AND SchemeCode = @SchemeCode" : string.Empty;
                var fromClause = effectiveFromDate.HasValue ? "AND OrderDate >= @FromDate" : string.Empty;
                var toClause = effectiveToExclusive.HasValue ? "AND OrderDate < @ToDateExclusive" : string.Empty;

                using var conn = new MySqlConnection(_connString);
                await conn.OpenAsync();

                var orders = (await conn.QueryAsync<OrderRow>($@"
                    SELECT InvestorUserId,
                           COALESCE(InvestorName, '') AS InvestorName,
                           SchemeCode,
                           COALESCE(SchemeName, SchemeCode) AS SchemeName,
                           COALESCE(FolioNumber, '') AS FolioNumber,
                           OrderDate,
                           InvestedAmount,
                           COALESCE(PurchaseNAV, 0) AS PurchaseNAV,
                           COALESCE(UnitsAllotted, 0) AS UnitsAllotted
                    FROM investmentorders
                    WHERE Status = 'Active'
                      {investorClause}
                      {schemeClause}
                      {fromClause}
                      {toClause}
                    ORDER BY OrderDate ASC",
                    new
                    {
                        InvestorId = investorUserId ?? string.Empty,
                        AltPan = alternatePan ?? string.Empty,
                        SchemeCode = schemeCode ?? string.Empty,
                        FromDate = effectiveFromDate,
                        ToDateExclusive = effectiveToExclusive
                    })).ToList();

                var dto = new XirrResponseDto();
                if (orders.Count == 0)
                    return Result<XirrResponseDto>.Success(dto);

                // Latest NAV per scheme (shared NAV table — same source as NavRateService)
                var schemeCodes = orders.Select(o => o.SchemeCode)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var navMap = await _navRateService.GetLatestNavAsync(schemeCodes);

                // Resolve latest NAV per scheme so folio-level valuation matches Portfolio & Head-to-Head.
                foreach (var o in orders)
                {
                    o.CurrentNav = navMap.TryGetValue(o.SchemeCode, out var n) ? n : 0m;
                }

                var valuationDate = istToday;

                // ── Portfolio summary ────────────────────────────────
                dto.Portfolio = BuildSummary(orders, valuationDate);
                dto.Portfolio.Timeline = BuildTimeline(orders);

                // ── Per-scheme breakdown ─────────────────────────────
                dto.Schemes = orders
                    .GroupBy(o => o.SchemeCode, StringComparer.OrdinalIgnoreCase)
                    .Select(g =>
                    {
                        var rows = g.ToList();
                        var s = BuildSummary(rows, valuationDate);
                        return new XirrSchemeRowDto
                        {
                            SchemeCode = g.Key,
                            SchemeName = rows.First().SchemeName,
                            Invested = s.TotalInvested,
                            CurrentValue = s.CurrentValue,
                            XirrPercent = s.XirrPercent,
                            SimpleReturnPercent = s.SimpleReturnPercent,
                            OrderCount = s.OrderCount
                        };
                    })
                    .OrderByDescending(r => r.Invested)
                    .ToList();

                // ── Per-investor breakdown ───────────────────────────
                dto.Investors = orders
                    .GroupBy(o => o.InvestorUserId, StringComparer.OrdinalIgnoreCase)
                    .Select(g =>
                    {
                        var rows = g.ToList();
                        var s = BuildSummary(rows, valuationDate);
                        return new XirrInvestorRowDto
                        {
                            InvestorUserId = g.Key,
                            InvestorName = rows.First().InvestorName,
                            Invested = s.TotalInvested,
                            CurrentValue = s.CurrentValue,
                            XirrPercent = s.XirrPercent,
                            SimpleReturnPercent = s.SimpleReturnPercent
                        };
                    })
                    .OrderByDescending(r => r.Invested)
                    .ToList();

                return Result<XirrResponseDto>.Success(dto);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error computing XIRR analytics");
                return Result<XirrResponseDto>.Failure("Failed to compute XIRR analytics.");
            }
        }

        private static XirrSummaryDto BuildSummary(
            List<OrderRow> orders,
            DateTime valuationDate)
        {
            var invested = orders.Sum(o => o.InvestedAmount);
            var currentValue = PortfolioMapper.CalculateAggregateCurrentValue(
                orders.Select(o => new PortfolioMapper.ValuationItem(
                    o.InvestorUserId,
                    o.SchemeCode,
                    o.FolioNumber,
                    o.UnitsAllotted,
                    o.PurchaseNAV,
                    o.InvestedAmount,
                    o.CurrentNav,
                    o.InvestedAmount)));

            var flows = orders
                .Select(o => (o.OrderDate.Date, Amount: -o.InvestedAmount))
                .Append((valuationDate, currentValue))
                .ToList();

            var xirr = XirrCalculator.Calculate(flows);

            return new XirrSummaryDto
            {
                TotalInvested = Math.Round(invested, 2),
                CurrentValue = Math.Round(currentValue, 2),
                XirrPercent = xirr.HasValue
                    ? Math.Round(xirr.Value * 100m, 4)
                    : null,
                SimpleReturnPercent = invested > 0
                    ? Math.Round(((currentValue - invested) / invested) * 100m, 4)
                    : 0m,
                OrderCount = orders.Count,
                CashFlowCount = orders.Count + 1,
                ValuationDate = valuationDate,
                HasData = orders.Count > 0 && currentValue > 0
            };
        }

        private static List<XirrTimelinePointDto> BuildTimeline(List<OrderRow> orders)
        {
            decimal cum = 0;
            return orders
                .GroupBy(o => new { o.OrderDate.Year, o.OrderDate.Month })
                .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Month)
                .Select(g =>
                {
                    cum += g.Sum(o => o.InvestedAmount);
                    return new XirrTimelinePointDto
                    {
                        Label = new DateTime(g.Key.Year, g.Key.Month, 1)
                            .ToString("MMM yyyy", System.Globalization.CultureInfo.InvariantCulture),
                        CumulativeInvested = Math.Round(cum, 2),
                        OrderCount = g.Count()
                    };
                })
                .ToList();
        }

        private class OrderRow
        {
            public string InvestorUserId { get; set; } = string.Empty;
            public string InvestorName { get; set; } = string.Empty;
            public string SchemeCode { get; set; } = string.Empty;
            public string SchemeName { get; set; } = string.Empty;
            public string FolioNumber { get; set; } = string.Empty;
            public DateTime OrderDate { get; set; }
            public decimal InvestedAmount { get; set; }
            public decimal PurchaseNAV { get; set; }
            public decimal UnitsAllotted { get; set; }
            public decimal CurrentNav { get; set; }
        }
    }
}
