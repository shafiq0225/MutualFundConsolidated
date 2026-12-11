using MutualFund.Investment.Application.Portfolio.Dtos;
using MutualFund.Investment.Domain.Common;
using MutualFund.Investment.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace MutualFund.Investment.Application.Portfolio.Queries
{
    public class GetPortfolioQuery
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly ILogger<GetPortfolioQuery> _logger;
        private readonly INavRateService? _navRateService;

        public GetPortfolioQuery(
            IUnitOfWork unitOfWork,
            ILogger<GetPortfolioQuery> logger,
            INavRateService? navRateService = null)
        {
            _unitOfWork = unitOfWork;
            _logger = logger;
            _navRateService = navRateService;
        }

        /// <summary>
        /// Returns the portfolio report for one investor.
        /// Equivalent to the Excel sheet the staff used to prepare.
        /// </summary>
        public async Task<Result<PortfolioReportDto>> ExecuteAsync(
            string investorUserId,
            string investorName,
            DateTime? asOfDate = null)
        {
            try
            {
                var reportDate = asOfDate?.Date ?? DateTime.Today;

                // ── Get active holdings ────────────────────────────
                var holdings = await _unitOfWork.Holdings
                    .GetByInvestorAsync(investorUserId);

                var holdingList = holdings.ToList();

                if (!holdingList.Any())
                {
                    // Return empty report — not an error
                    return Result<PortfolioReportDto>.Success(
                        new PortfolioReportDto
                        {
                            InvestorUserId = investorUserId,
                            InvestorName = investorName,
                            ReportDate = reportDate,
                            Holdings = new List<PortfolioRowDto>()
                        });
                }

                // ── Get latest snapshot per holding (batched) ──────
                var snapshotMap = await _unitOfWork.Portfolio
                    .GetLatestForHoldingsAsync(holdingList.Select(h => h.Id));
                var schemeCodes = holdingList.Select(h => h.SchemeCode).Distinct().ToList();
                var fundNameMap = _navRateService != null
                    ? await _navRateService.GetLatestFundNamesAsync(schemeCodes)
                    : new Dictionary<string, string>();

                var rows = holdingList
                    .Select(holding =>
                    {
                        snapshotMap.TryGetValue(holding.Id, out var snapshot);
                        var resolvedFundName = PortfolioMapper.ResolveFundName(
                            holding.FundName, fundNameMap, holding.SchemeCode);
                        return PortfolioMapper.ToRowDto(holding, snapshot, resolvedFundName);
                    })
                    .ToList();

                // ── Calculate summary ──────────────────────────────
                var totalInvested = rows.Sum(r => r.InvestedAmount);
                var totalCurrentValue = PortfolioMapper.CalculateAggregateCurrentValue(
                    holdingList.Select(h =>
                    {
                        snapshotMap.TryGetValue(h.Id, out var snapshot);
                        return new PortfolioMapper.ValuationItem(
                            h.InvestorUserId,
                            h.SchemeCode,
                            h.FolioNumber,
                            h.Units,
                            h.PurchaseNAV,
                            h.InvestedAmount,
                            snapshot?.CurrentNAV ?? 0m,
                            snapshot?.CurrentValue ?? h.InvestedAmount);
                    }));
                var totalPL = Math.Round(totalCurrentValue - totalInvested, 2, MidpointRounding.AwayFromZero);
                var overallPercent = totalInvested > 0
                    ? Math.Round((totalPL / totalInvested) * 100, 4)
                    : 0;

                var maxSnapshotDate = rows
                    .Where(r => r.SnapshotDate.HasValue)
                    .Select(r => r.SnapshotDate!.Value)
                    .DefaultIfEmpty()
                    .Max();

                var actualReportDate = asOfDate?.Date ?? (maxSnapshotDate != default ? maxSnapshotDate : DateTime.Today);

                var report = new PortfolioReportDto
                {
                    InvestorUserId = investorUserId,
                    InvestorName = investorName,
                    ReportDate = actualReportDate,
                    TotalInvested = totalInvested,
                    TotalCurrentValue = totalCurrentValue,
                    TotalProfitLoss = totalPL,
                    OverallReturnPercent = overallPercent,
                    IsOverallProfit = totalPL >= 0,
                    TotalHoldings = holdingList.Count,
                    Holdings = rows.OrderBy(r => r.SchemeName)
                };

                _logger.LogInformation(
                    "Portfolio for {Investor}: {Holdings} holdings, " +
                    "Invested={Invested}, Current={Current}, P&L={PL}",
                    investorName,
                    holdingList.Count,
                    totalInvested,
                    totalCurrentValue,
                    totalPL);

                return Result<PortfolioReportDto>.Success(report);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Error getting portfolio for investor {Id}",
                    investorUserId);
                return Result<PortfolioReportDto>
                    .Failure($"Failed to get portfolio: {ex.Message}");
            }
        }
    }
}