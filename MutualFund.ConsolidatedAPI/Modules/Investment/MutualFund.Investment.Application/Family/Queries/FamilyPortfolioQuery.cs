using System.Globalization;
using MutualFund.Investment.Application.Family.Dtos;
using MutualFund.Investment.Application.Portfolio.Dtos;
using MutualFund.Investment.Application.Portfolio.Services;
using MutualFund.Investment.Domain.Common;
using MutualFund.Investment.Domain.Interfaces;
using Dapper;
using MySqlConnector;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MutualFund.Investment.Application.Family.Queries
{
    public class FamilyPortfolioQuery
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly string _connString;
        private readonly ILogger<FamilyPortfolioQuery> _logger;
        private readonly IMemoryCache? _cache;
        private readonly INavRateService? _navRateService;
        private readonly PortfolioCacheState? _cacheState;

        // 10 years + 35-day buffer so 2Y, 3Y, 5Y, and 10Y windows all resolve when stored history exists
        private const int NavHistoryDays = 3685;

        public FamilyPortfolioQuery(
            IUnitOfWork unitOfWork,
            IConfiguration configuration,
            ILogger<FamilyPortfolioQuery> logger,
            IMemoryCache? cache = null,
            INavRateService? navRateService = null,
            PortfolioCacheState? cacheState = null)
        {
            _unitOfWork = unitOfWork;
            _connString = configuration.GetConnectionString("DefaultConnection")!;
            _logger = logger;
            _cache = cache;
            _navRateService = navRateService;
            _cacheState = cacheState;
        }

        // ── Screen 1: Family Overview ──────────────────────────────
        public async Task<Result<FamilyOverviewDto>> GetFamilyOverviewAsync(bool includeHoldings = false)
        {
            try
            {
                var pVer = _cacheState?.PortfolioVersion ?? 1;
                var nVer = _cacheState?.NavVersion ?? 1;
                var fullKey = $"FAMILY_OVERVIEW:full:v{pVer}:{nVer}";
                var summaryKey = $"FAMILY_OVERVIEW:summary:v{pVer}:{nVer}";

                if (_cache != null)
                {
                    if (includeHoldings)
                    {
                        if (_cache.TryGetValue(fullKey, out FamilyOverviewDto? fullCached) && fullCached != null)
                            return Result<FamilyOverviewDto>.Success(fullCached);
                    }
                    else
                    {
                        if (_cache.TryGetValue(summaryKey, out FamilyOverviewDto? sumCached) && sumCached != null)
                            return Result<FamilyOverviewDto>.Success(sumCached);
                        if (_cache.TryGetValue(fullKey, out FamilyOverviewDto? fullCached) && fullCached != null)
                        {
                            var summaryCopy = ProjectSummaryOnly(fullCached);
                            _cache.Set(summaryKey, summaryCopy, TimeSpan.FromMinutes(2));
                            return Result<FamilyOverviewDto>.Success(summaryCopy);
                        }
                    }
                }

                var holdings = await _unitOfWork.Holdings.GetAllActiveGroupedAsync();
                var holdingList = holdings.ToList();

                if (!holdingList.Any())
                    return Result<FamilyOverviewDto>.Success(
                        new FamilyOverviewDto { ReportDate = DateTime.Today });

                var holdingIds = holdingList.Select(h => h.Id).ToList();
                var schemeCodes = holdingList.Select(h => h.SchemeCode).Distinct().ToList();

                // Independent Dapper/cache reads execute concurrently on dedicated connections.
                var snapshotTask = GetLatestSnapshotsAsync(holdingIds);
                var navHistoryTask = GetNavHistoryAsync(schemeCodes);
                var fundNameTask = includeHoldings && _navRateService != null
                    ? _navRateService.GetLatestFundNamesAsync(schemeCodes)
                    : Task.FromResult(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
                var holidayTask = GetRecentHolidayMapAsync();

                await Task.WhenAll(snapshotTask, navHistoryTask, fundNameTask, holidayTask);
                var snapshotMap = snapshotTask.Result;
                var navHistoryMap = navHistoryTask.Result;
                var fundNameMap = fundNameTask.Result;
                var holidayMap = holidayTask.Result;

                var memberGroups = holdingList
                    .GroupBy(h => new { h.InvestorUserId, h.InvestorName })
                    .ToList();

                var members = new List<MemberSummaryDto>();

                foreach (var group in memberGroups)
                {
                    var mh = group.ToList();
                    decimal invested = mh.Sum(h => h.InvestedAmount);
                    var schemes = mh.Select(h => h.SchemeCode).ToHashSet();
                    decimal currentValue = PortfolioMapper.CalculateAggregateCurrentValue(
                        mh.Select(h =>
                        {
                            var hasSnap = snapshotMap.TryGetValue(h.Id, out var snap);
                            return new PortfolioMapper.ValuationItem(
                                h.InvestorUserId,
                                h.SchemeCode,
                                h.FolioNumber,
                                h.Units,
                                h.PurchaseNAV,
                                h.InvestedAmount,
                                hasSnap ? snap.currentNAV : 0m,
                                hasSnap ? snap.currentValue : h.InvestedAmount);
                        }));

                    var gain = currentValue - invested;
                    var gainPct = invested > 0
                        ? Math.Round((gain / invested) * 100, 4) : 0;

                    List<HoldingCardDto>? memberCards = null;
                    if (includeHoldings)
                    {
                        var schemeEarliestMap = BuildSchemeEarliestPurchaseMap(mh);
                        memberCards = mh
                            .Select(h => BuildHoldingCardDto(h, snapshotMap, navHistoryMap, fundNameMap, holidayMap, schemeEarliestMap))
                            .OrderBy(c => c.SchemeName)
                            .ToList();
                    }

                    members.Add(new MemberSummaryDto
                    {
                        InvestorUserId = group.Key.InvestorUserId,
                        InvestorName = group.Key.InvestorName,
                        Initials = GetInitials(group.Key.InvestorName),
                        TotalInvested = invested,
                        TotalCurrentValue = currentValue,
                        TotalGain = Math.Round(gain, 2),
                        TotalGainPercent = gainPct,
                        IsGain = gain >= 0,
                        SchemeCount = schemes.Count,
                        HoldingCount = group.Count(),
                        CategorySummary = GetCategorySummary(mh),

                        DayBefore = CalcMemberPreviousTwoNavsReturn("D-2", mh, navHistoryMap),
                        Yesterday = CalcMemberLastTwoNavsReturn("Yest", mh, snapshotMap, navHistoryMap),
                        ThisWeek = CalcMemberPeriodReturn("1W", 7, 0m, mh, snapshotMap, navHistoryMap),
                        OneMonth = CalcMemberPeriodReturn("1M", 30, 0m, mh, snapshotMap, navHistoryMap),
                        OneYear = CalcMemberPeriodReturn("1Y", 365, 1m, mh, snapshotMap, navHistoryMap),
                        TwoYear = CalcMemberPeriodReturn("2Y", 730, 2m, mh, snapshotMap, navHistoryMap),
                        ThreeYear = CalcMemberPeriodReturn("3Y", 1095, 3m, mh, snapshotMap, navHistoryMap),
                        FiveYear = CalcMemberPeriodReturn("5Y", 1825, 5m, mh, snapshotMap, navHistoryMap),
                        TenYear = CalcMemberPeriodReturn("10Y", 3650, 10m, mh, snapshotMap, navHistoryMap),
                        ProgressiveDailyReturns = CalcProgressiveDailyReturnsForHoldings(mh, navHistoryMap, holidayMap),
                        Holdings = memberCards
                    });
                }

                var totalInvested = members.Sum(m => m.TotalInvested);
                var totalValue = members.Sum(m => m.TotalCurrentValue);
                var totalGain = totalValue - totalInvested;
                var totalGainPct = totalInvested > 0
                    ? Math.Round((totalGain / totalInvested) * 100, 4) : 0;

                var familyYesterday = CalcMemberLastTwoNavsReturn(
                    "Yest", holdingList, snapshotMap, navHistoryMap);
                var (eq, dbt, hyb) = GetSchemeCategoryCounts(holdingList);

                var dto = new FamilyOverviewDto
                {
                    TotalFamilyInvested = totalInvested,
                    TotalFamilyCurrentValue = totalValue,
                    TotalFamilyGain = Math.Round(totalGain, 2),
                    TotalFamilyGainPercent = totalGainPct,
                    IsFamilyGain = totalGain >= 0,
                    TotalMembers = members.Count,
                    TotalSchemes = holdingList
                        .Select(h => h.SchemeCode).Distinct().Count(),
                    EquitySchemeCount = eq,
                    DebtSchemeCount = dbt,
                    HybridSchemeCount = hyb,
                    FamilyYesterdayReturn = familyYesterday,
                    ProgressiveDailyReturns = CalcProgressiveDailyReturnsForHoldings(holdingList, navHistoryMap, holidayMap),
                    ReportDate = DateTime.Today,
                    Members = members.OrderBy(m => m.InvestorName).ToList()
                };

                _cache?.Set(includeHoldings ? fullKey : summaryKey, dto, TimeSpan.FromMinutes(2));

                return Result<FamilyOverviewDto>.Success(dto);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting family overview");
                return Result<FamilyOverviewDto>.Failure($"Failed: {ex.Message}");
            }
        }

        // ── Screen 2: Member Holdings ──────────────────────────────
        public async Task<Result<MemberHoldingsDto>> GetMemberHoldingsAsync(
            string investorUserId)
        {
            try
            {
                var holdings = await _unitOfWork.Holdings
                    .GetAllByInvestorActiveAsync(investorUserId);
                var holdingList = holdings.ToList();

                if (!holdingList.Any())
                    return Result<MemberHoldingsDto>.Failure(
                        "No active holdings found for this investor.");

                var holdingIds = holdingList.Select(h => h.Id).ToList();
                var schemeCodes = holdingList.Select(h => h.SchemeCode).Distinct().ToList();

                var snapshotTask = GetLatestSnapshotsAsync(holdingIds);
                var navHistoryTask = GetNavHistoryAsync(schemeCodes);
                var fundNameTask = _navRateService != null
                    ? _navRateService.GetLatestFundNamesAsync(schemeCodes)
                    : Task.FromResult(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
                var holidayTask = GetRecentHolidayMapAsync();

                await Task.WhenAll(snapshotTask, navHistoryTask, fundNameTask, holidayTask);
                var snapshotMap = snapshotTask.Result;
                var navHistoryMap = navHistoryTask.Result;
                var fundNameMap = fundNameTask.Result;
                var holidayMap = holidayTask.Result;

                var schemeEarliestMap = BuildSchemeEarliestPurchaseMap(holdingList);
                var cards = holdingList
                    .Select(h => BuildHoldingCardDto(h, snapshotMap, navHistoryMap, fundNameMap, holidayMap, schemeEarliestMap))
                    .ToList();

                var totalInvested = cards.Sum(c => c.InvestedAmount);
                var totalValue = PortfolioMapper.CalculateAggregateCurrentValue(
                    holdingList.Select(h =>
                    {
                        var hasSnap = snapshotMap.TryGetValue(h.Id, out var snap);
                        return new PortfolioMapper.ValuationItem(
                            h.InvestorUserId,
                            h.SchemeCode,
                            h.FolioNumber,
                            h.Units,
                            h.PurchaseNAV,
                            h.InvestedAmount,
                            hasSnap ? snap.currentNAV : 0m,
                            hasSnap ? snap.currentValue : h.InvestedAmount);
                    }));
                var totalGain = totalValue - totalInvested;
                var totalGainPct = totalInvested > 0
                    ? Math.Round((totalGain / totalInvested) * 100, 4) : 0;

                var first = holdingList.First();

                return Result<MemberHoldingsDto>.Success(new MemberHoldingsDto
                {
                    InvestorUserId = first.InvestorUserId,
                    InvestorName = first.InvestorName,
                    Initials = GetInitials(first.InvestorName),
                    TotalInvested = totalInvested,
                    TotalCurrentValue = totalValue,
                    TotalGain = Math.Round(totalGain, 2),
                    TotalGainPercent = totalGainPct,
                    IsGain = totalGain >= 0,
                    Holdings = cards.OrderBy(c => c.SchemeName).ToList()
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting holdings for {UserId}", investorUserId);
                return Result<MemberHoldingsDto>.Failure($"Failed: {ex.Message}");
            }
        }

        private static Dictionary<string, DateTime> BuildSchemeEarliestPurchaseMap(
            IEnumerable<Domain.Entities.Holding> holdings) =>
            holdings
                .GroupBy(h => h.SchemeCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.Min(x => x.PurchaseDate.Date),
                    StringComparer.OrdinalIgnoreCase);

        private HoldingCardDto BuildHoldingCardDto(
            Domain.Entities.Holding h,
            Dictionary<int, (decimal currentNAV, decimal currentValue)> snapshotMap,
            Dictionary<string, List<NavRecord>> navHistoryMap,
            Dictionary<string, string> fundNameMap,
            Dictionary<DateTime, string> holidayMap,
            Dictionary<string, DateTime>? schemeEarliestMap = null)
        {
            var hasSnap = snapshotMap.TryGetValue(h.Id, out var snap);
            var currentNAV = hasSnap ? snap.currentNAV : 0;
            var currentValue = hasSnap ? snap.currentValue : h.InvestedAmount;
            var gain = currentValue - h.InvestedAmount;
            var gainPct = h.InvestedAmount > 0
                ? Math.Round((gain / h.InvestedAmount) * 100, 4) : 0;

            navHistoryMap.TryGetValue(h.SchemeCode, out var navHistory);
            var schemeEarliestPurchase = schemeEarliestMap != null &&
                schemeEarliestMap.TryGetValue(h.SchemeCode, out var earliestDt)
                ? earliestDt
                : h.PurchaseDate.Date;

            return new HoldingCardDto
            {
                HoldingId = h.Id,
                SchemeCode = h.SchemeCode,
                SchemeName = h.SchemeName,
                FundName = PortfolioMapper.ResolveFundName(h.FundName, fundNameMap, h.SchemeCode),
                FolioNumber = h.FolioNumber,
                OrderNumber = h.Order?.OrderNumber ?? string.Empty,
                InvestedAmount = h.InvestedAmount,
                Units = h.Units,
                PurchaseNAV = h.PurchaseNAV,
                CurrentNAV = currentNAV,
                CurrentValue = Math.Round(currentValue, 2),
                Gain = Math.Round(gain, 2),
                GainPercent = gainPct,
                IsGain = gain >= 0,

                DayBefore = CalcQuickReturnPreviousTwoNavs("D-2", navHistory, h),
                Yesterday = CalcQuickReturnLastTwoNavs("Yest", navHistory, h, currentValue),
                ThisWeek = CalcQuickReturn("1W", 7, 0m, navHistory, h, currentNAV, currentValue, schemeEarliestPurchase),
                OneMonth = CalcQuickReturn("1M", 30, 0m, navHistory, h, currentNAV, currentValue, schemeEarliestPurchase),
                SixMonth = CalcQuickReturn("6M", 180, 0m, navHistory, h, currentNAV, currentValue, schemeEarliestPurchase),
                OneYear = CalcQuickReturn("1Y", 365, 1m, navHistory, h, currentNAV, currentValue, schemeEarliestPurchase),
                TwoYear = CalcQuickReturn("2Y", 730, 2m, navHistory, h, currentNAV, currentValue, schemeEarliestPurchase),
                ThreeYear = CalcQuickReturn("3Y", 1095, 3m, navHistory, h, currentNAV, currentValue, schemeEarliestPurchase),
                FiveYear = CalcQuickReturn("5Y", 1825, 5m, navHistory, h, currentNAV, currentValue, schemeEarliestPurchase),
                TenYear = CalcQuickReturn("10Y", 3650, 10m, navHistory, h, currentNAV, currentValue, schemeEarliestPurchase),
                ProgressiveDailyReturns = CalcProgressiveDailyReturnsForScheme(navHistory, h, holidayMap)
            };
        }

        // ── Screen 3: Scheme Detail ────────────────────────────────
        public async Task<Result<HoldingSchemeDetailDto>> GetSchemeDetailAsync(
            string investorUserId, string schemeCode)
        {
            try
            {
                var holdings = await _unitOfWork.Holdings
                    .GetAllByInvestorActiveAsync(investorUserId);
                var holding = holdings.FirstOrDefault(h => h.SchemeCode == schemeCode);

                if (holding == null)
                    return Result<HoldingSchemeDetailDto>.Failure(
                        $"No holding found for scheme {schemeCode}.");

                var snapshot = await _unitOfWork.Portfolio.GetLatestByHoldingAsync(holding.Id);
                var currentNAV = snapshot?.CurrentNAV ?? 0;
                var currentValue = snapshot?.CurrentValue ?? holding.InvestedAmount;

                var navHistoryTask = GetNavHistoryAsync(new List<string> { schemeCode });
                var fundNamesTask = _navRateService != null
                    ? _navRateService.GetLatestFundNamesAsync(new List<string> { schemeCode })
                    : Task.FromResult(new Dictionary<string, string>());
                var holidayTask = GetRecentHolidayMapAsync();
                await Task.WhenAll(navHistoryTask, fundNamesTask, holidayTask);

                var navHistoryMap = navHistoryTask.Result;
                navHistoryMap.TryGetValue(schemeCode, out var navHistory);
                var navList = navHistory ?? new List<NavRecord>();
                var fundNameMap = fundNamesTask.Result;
                var holidayMap = holidayTask.Result;

                // Daily change
                var previousNav = navList.Count >= 2 ? navList[1].NAV : 0;
                var previousNavDate = navList.Count >= 2 ? navList[1].NavDate : DateTime.MinValue;
                var dailyChange = currentNAV > 0 && previousNav > 0
                    ? currentNAV - previousNav : 0;
                var dailyChangePct = previousNav > 0
                    ? Math.Round((dailyChange / previousNav) * 100, 4) : 0;

                // This week
                var latestNavDate = navList.Count > 0 ? navList[0].NavDate : DateTime.Today;
                var monday = GetThisMonday(latestNavDate);
                var weekRecord = navList
                    .Where(n => n.NavDate.Date <= monday.Date)
                    .OrderByDescending(n => n.NavDate)
                    .FirstOrDefault();

                decimal? weekReturn = null, weekGainAmount = null;
                if (weekRecord != null && weekRecord.NAV > 0 && currentNAV > 0)
                {
                    weekReturn = Math.Round(
                        ((currentNAV - weekRecord.NAV) / weekRecord.NAV) * 100, 4);
                    weekGainAmount = Math.Round(
                        holding.Units * (currentNAV - weekRecord.NAV), 2);
                }

                var totalGain = currentValue - holding.InvestedAmount;
                var totalGainPct = holding.InvestedAmount > 0
                    ? Math.Round((totalGain / holding.InvestedAmount) * 100, 4) : 0;
                var avgBuyNAV = holding.Units > 0
                    ? Math.Round(holding.InvestedAmount / holding.Units, 4) : 0;

                return Result<HoldingSchemeDetailDto>.Success(new HoldingSchemeDetailDto
                {
                    SchemeCode = holding.SchemeCode,
                    SchemeName = holding.SchemeName,
                    FundName = PortfolioMapper.ResolveFundName(holding.FundName, fundNameMap, holding.SchemeCode),
                    FolioNumber = holding.FolioNumber,
                    OrderNumber = holding.Order?.OrderNumber ?? string.Empty,
                    IsApproved = true,
                    InvestedAmount = holding.InvestedAmount,
                    Units = holding.Units,
                    AvgBuyNAV = avgBuyNAV,
                    CurrentNAV = currentNAV,
                    CurrentNavDateText = navList.Count > 0
                        ? navList[0].NavDate.ToString("dd MMM yyyy") : string.Empty,
                    CurrentValue = Math.Round(currentValue, 2),
                    TotalGain = Math.Round(totalGain, 2),
                    TotalGainPercent = totalGainPct,
                    IsTotalGain = totalGain >= 0,
                    PreviousNAV = previousNav,
                    PreviousNavDateText = previousNavDate != DateTime.MinValue
                        ? previousNavDate.ToString("dd MMM yyyy") : string.Empty,
                    DailyChange = Math.Round(dailyChange, 4),
                    DailyChangePercent = dailyChangePct,
                    IsDailyUp = dailyChange >= 0,
                    WeekStartNAV = weekRecord?.NAV,
                    WeekStartDateText = weekRecord?.NavDate.ToString("dd MMM yyyy") ?? string.Empty,
                    WeekReturn = weekReturn,
                    WeekGainAmount = weekGainAmount,
                    IsWeekUp = weekReturn.GetValueOrDefault() >= 0,

                    OneMonth = CalcPeriodDetail("1 Month", 30, 0m, navList, holding, currentNAV, currentValue),
                    ThreeMonth = CalcPeriodDetail("3 Month", 90, 0m, navList, holding, currentNAV, currentValue),
                    SixMonth = CalcPeriodDetail("6 Month", 180, 0m, navList, holding, currentNAV, currentValue),
                    OneYear = CalcPeriodDetail("1 Year", 365, 1m, navList, holding, currentNAV, currentValue),
                    TwoYear = CalcPeriodDetail("2 Year", 730, 2m, navList, holding, currentNAV, currentValue),
                    ThreeYear = CalcPeriodDetail("3 Year", 1095, 3m, navList, holding, currentNAV, currentValue),
                    FiveYear = CalcPeriodDetail("5 Year", 1825, 5m, navList, holding, currentNAV, currentValue),
                    TenYear = CalcPeriodDetail("10 Year", 3650, 10m, navList, holding, currentNAV, currentValue),
                    ProgressiveDailyReturns = CalcProgressiveDailyReturnsForScheme(navList, holding, holidayMap)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Error getting scheme detail for {UserId}/{Code}",
                    investorUserId, schemeCode);
                return Result<HoldingSchemeDetailDto>.Failure($"Failed: {ex.Message}");
            }
        }

        // ══════════════════════════════════════════════════════════
        // PRIVATE HELPERS
        // ══════════════════════════════════════════════════════════

        /// <summary>
        /// Calculates actual lot-aware return % and P&amp;L between the last two available NAV dates.
        /// Lots purchased after the prior trading day enter at InvestedAmount (0 phantom prior move).
        /// </summary>
        private QuickReturnDto CalcMemberLastTwoNavsReturn(
            string label,
            List<Domain.Entities.Holding> holdings,
            Dictionary<int, (decimal currentNAV, decimal currentValue)> snapshotMap,
            Dictionary<string, List<NavRecord>> navHistoryMap)
        {
            if (holdings == null || holdings.Count == 0)
                return new QuickReturnDto { Label = label, HasData = false };

            var preStartItems = new List<PortfolioMapper.ValuationItem>();
            var endItems = new List<PortfolioMapper.ValuationItem>();
            decimal newCash = 0;
            DateTime previousNavDate = DateTime.MinValue;

            foreach (var h in holdings)
            {
                if (!navHistoryMap.TryGetValue(h.SchemeCode, out var navList)
                    || navList == null || !navList.Any())
                    continue;

                var nav1 = navList[0].NAV;
                var prevRec = navList.Count >= 2 ? navList[1] : navList[0];
                var hasSnap = snapshotMap.TryGetValue(h.Id, out var snap);
                var endNav = hasSnap && snap.currentNAV > 0 ? snap.currentNAV : nav1;
                var endFallback = hasSnap ? snap.currentValue : h.Units * endNav;

                if (navList.Count >= 2 && prevRec.NavDate > previousNavDate)
                    previousNavDate = prevRec.NavDate;
                else if (previousNavDate == DateTime.MinValue && navList[0].NavDate != DateTime.MinValue)
                    previousNavDate = navList[0].NavDate;

                endItems.Add(new PortfolioMapper.ValuationItem(
                    h.InvestorUserId, h.SchemeCode, h.FolioNumber,
                    h.Units, h.PurchaseNAV, h.InvestedAmount,
                    endNav, endFallback));

                if (h.PurchaseDate.Date <= prevRec.NavDate.Date)
                {
                    preStartItems.Add(new PortfolioMapper.ValuationItem(
                        h.InvestorUserId, h.SchemeCode, h.FolioNumber,
                        h.Units, h.PurchaseNAV, h.InvestedAmount,
                        prevRec.NAV, h.Units * prevRec.NAV));
                }
                else
                {
                    newCash += h.InvestedAmount;
                }
            }

            if (preStartItems.Count == 0)
                return new QuickReturnDto { Label = label, HasData = false };

            return BuildFolioValuationPeriodReturn(
                label, 0m, preStartItems, endItems, newCash,
                isPartialPeriod: false,
                actualFromDate: previousNavDate != DateTime.MinValue ? previousNavDate.ToString("dd MMM yyyy") : string.Empty);
        }

        /// <summary>
        /// Calculates return % and P&L between the 2nd and 3rd available NAV dates (Day Before Yesterday).
        /// </summary>
        private QuickReturnDto CalcMemberPreviousTwoNavsReturn(
            string label,
            List<Domain.Entities.Holding> holdings,
            Dictionary<string, List<NavRecord>> navHistoryMap)
        {
            decimal totalVal2 = 0;
            decimal totalVal3 = 0;
            int covered = 0;
            DateTime date3 = DateTime.MinValue;

            foreach (var h in holdings)
            {
                if (!navHistoryMap.TryGetValue(h.SchemeCode, out var navList)
                    || navList == null || !navList.Any())
                    continue;

                var nav2 = navList.Count >= 2 ? navList[1].NAV : navList[0].NAV;
                var nav3 = navList.Count >= 3 ? navList[2].NAV : (navList.Count >= 2 ? navList[1].NAV : navList[0].NAV);

                if (navList.Count >= 3 && navList[2].NavDate > date3)
                {
                    date3 = navList[2].NavDate;
                }

                totalVal2 += h.Units * nav2;
                totalVal3 += h.Units * nav3;
                covered++;
            }

            if (covered == 0 || totalVal3 <= 0)
                return new QuickReturnDto { Label = label, HasData = false };

            var gain = totalVal2 - totalVal3;
            var pct = Math.Round((gain / totalVal3) * 100, 4);

            return new QuickReturnDto
            {
                Label = label,
                ReturnPercent = pct,
                PeriodGainAmount = Math.Round(gain, 2),
                CagrPercent = 0,
                IsPositive = gain >= 0,
                HasData = true,
                IsPartialPeriod = false,
                ActualFromDate = date3 != DateTime.MinValue ? date3.ToString("dd MMM yyyy") : string.Empty
            };
        }

        /// <summary>
        /// Calculates lot-aware return % and P&amp;L between the last two available NAV dates for a single holding.
        /// Lots bought after the previous NAV date return HasData = false with InvestedAmount as BaseCapital.
        /// </summary>
        private QuickReturnDto CalcQuickReturnLastTwoNavs(
            string label,
            List<NavRecord>? navList,
            Domain.Entities.Holding h,
            decimal currentValue)
        {
            if (navList == null || !navList.Any() || h.Units <= 0)
                return new QuickReturnDto { Label = label, HasData = false };

            var nav1 = navList[0].NAV;
            var prevRec = navList.Count >= 2 ? navList[1] : navList[0];

            if (h.PurchaseDate.Date > prevRec.NavDate.Date)
            {
                return new QuickReturnDto
                {
                    Label = label,
                    HasData = false,
                    BaseCapital = h.InvestedAmount,
                    PeriodGainAmount = Math.Round(currentValue - h.InvestedAmount, 4),
                    IsPositive = currentValue >= h.InvestedAmount,
                    ActualFromDate = h.PurchaseDate.ToString("dd MMM yyyy")
                };
            }

            var endVal = h.Units * nav1;
            var startVal = h.Units * prevRec.NAV;
            var gain = endVal - startVal;
            var pct = startVal > 0
                ? Math.Round((gain / startVal) * 100, 4) : 0;

            return new QuickReturnDto
            {
                Label = label,
                ReturnPercent = pct,
                PeriodGainAmount = Math.Round(gain, 4),
                BaseCapital = Math.Round(startVal, 4),
                CagrPercent = 0,
                IsPositive = gain >= 0,
                HasData = true,
                IsPartialPeriod = false,
                ActualFromDate = navList.Count >= 2 ? prevRec.NavDate.ToString("dd MMM yyyy") : navList[0].NavDate.ToString("dd MMM yyyy")
            };
        }

        /// <summary>
        /// Calculates return % and P&amp;L between the 2nd and 3rd available NAV dates for a single scheme holding.
        /// </summary>
        private QuickReturnDto CalcQuickReturnPreviousTwoNavs(
            string label,
            List<NavRecord>? navList,
            Domain.Entities.Holding h)
        {
            if (navList == null || !navList.Any() || h.Units <= 0)
                return new QuickReturnDto { Label = label, HasData = false };

            var nav2 = navList.Count >= 2 ? navList[1].NAV : navList[0].NAV;
            var nav3 = navList.Count >= 3 ? navList[2].NAV : (navList.Count >= 2 ? navList[1].NAV : navList[0].NAV);
            var date3 = navList.Count >= 3 ? navList[2].NavDate : (navList.Count >= 2 ? navList[1].NavDate : navList[0].NavDate);

            if (h.PurchaseDate.Date > date3.Date)
                return new QuickReturnDto { Label = label, HasData = false };

            var val2 = h.Units * nav2;
            var val3 = h.Units * nav3;
            var gain = val2 - val3;
            var pct = val3 > 0
                ? Math.Round((gain / val3) * 100, 4) : 0;

            return new QuickReturnDto
            {
                Label = label,
                ReturnPercent = pct,
                PeriodGainAmount = Math.Round(gain, 4),
                BaseCapital = Math.Round(val3, 4),
                CagrPercent = 0,
                IsPositive = gain >= 0,
                HasData = true,
                IsPartialPeriod = false,
                ActualFromDate = navList.Count >= 3 ? navList[2].NavDate.ToString("dd MMM yyyy") : string.Empty
            };
        }

        /// <summary>
        /// Builds the Weekly Progressive Daily Ledger for a list of holdings using a
        /// Monday-through-current-weekday calendar walk (Option A), emitting Market Holiday
        /// cards inline for non-trading holidays instead of skipping dates or pulling in prior-week rows.
        /// </summary>
        private List<QuickReturnDto> CalcProgressiveDailyReturnsForHoldings(
            List<Domain.Entities.Holding> holdings,
            Dictionary<string, List<NavRecord>> navHistoryMap,
            Dictionary<DateTime, string> holidayMap)
        {
            var list = new List<QuickReturnDto>();
            if (holdings == null || !holdings.Any()) return list;

            DateTime latestNavDate = DateTime.MinValue;
            foreach (var h in holdings)
            {
                if (navHistoryMap.TryGetValue(h.SchemeCode, out var navs) && navs != null && navs.Any())
                {
                    if (navs[0].NavDate > latestNavDate) latestNavDate = navs[0].NavDate;
                }
            }

            if (latestNavDate == DateTime.MinValue) return list;

            var weekDatesDesc = ResolveProgressiveWeekDates(latestNavDate, holidayMap);
            foreach (var d in weekDatesDesc)
            {
                if (holidayMap.TryGetValue(d, out var holidayDesc))
                {
                    list.Add(CreateHolidayQuickReturn(d, holidayDesc));
                    continue;
                }

                var newItems = new List<PortfolioMapper.ValuationItem>();
                var oldItems = new List<PortfolioMapper.ValuationItem>();
                decimal newCashOnDay = 0;
                int covered = 0;
                DateTime oldDate = DateTime.MinValue;

                foreach (var h in holdings)
                {
                    if (!navHistoryMap.TryGetValue(h.SchemeCode, out var navs) || navs == null || navs.Count == 0)
                        continue;

                    int idx = FindExactDateIndexDesc(navs, d);
                    if (idx < 0 || h.PurchaseDate.Date > d.Date)
                        continue;

                    var navNew = navs[idx].NAV;
                    var hasPrev = idx + 1 < navs.Count;
                    var navOld = hasPrev ? navs[idx + 1].NAV : navs[idx].NAV;
                    var prevDate = hasPrev ? navs[idx + 1].NavDate : navs[idx].NavDate;

                    if (prevDate > oldDate) oldDate = prevDate;

                    newItems.Add(new PortfolioMapper.ValuationItem(
                        h.InvestorUserId, h.SchemeCode, h.FolioNumber,
                        h.Units, h.PurchaseNAV, h.InvestedAmount,
                        navNew, h.InvestedAmount));

                    if (h.PurchaseDate.Date <= prevDate.Date)
                    {
                        oldItems.Add(new PortfolioMapper.ValuationItem(
                            h.InvestorUserId, h.SchemeCode, h.FolioNumber,
                            h.Units, h.PurchaseNAV, h.InvestedAmount,
                            navOld, h.Units * navOld));
                    }
                    else
                    {
                        newCashOnDay += h.InvestedAmount;
                    }
                    covered++;
                }

                if (covered == 0)
                {
                    if (d < latestNavDate.Date)
                        list.Add(CreateHolidayQuickReturn(d, "Market Holiday"));
                    continue;
                }

                var valNew = PortfolioMapper.CalculateAggregateCurrentValue(newItems);
                var valOld = PortfolioMapper.CalculateAggregateCurrentValue(oldItems) + newCashOnDay;
                if (valOld <= 0) continue;

                var gain = valNew - valOld;
                var pct = Math.Round((gain / valOld) * 100, 4);

                list.Add(new QuickReturnDto
                {
                    Label = d.ToString("ddd, dd MMM", CultureInfo.InvariantCulture),
                    ReturnPercent = pct,
                    PeriodGainAmount = Math.Round(gain, 2),
                    BaseCapital = Math.Round(valOld, 2),
                    CagrPercent = 0,
                    IsPositive = gain >= 0,
                    HasData = true,
                    IsPartialPeriod = false,
                    ActualFromDate = oldDate != DateTime.MinValue
                        ? oldDate.ToString("dd MMM", CultureInfo.InvariantCulture)
                        : string.Empty
                });
            }

            return list;
        }

        private List<QuickReturnDto> CalcProgressiveDailyReturnsForScheme(
            List<NavRecord>? navs,
            Domain.Entities.Holding h,
            Dictionary<DateTime, string> holidayMap)
        {
            var list = new List<QuickReturnDto>();
            if (navs == null || !navs.Any() || h.Units <= 0) return list;

            var latestNavDate = navs[0].NavDate;
            var weekDatesDesc = ResolveProgressiveWeekDates(latestNavDate, holidayMap);

            foreach (var d in weekDatesDesc)
            {
                if (holidayMap.TryGetValue(d, out var holidayDesc))
                {
                    list.Add(CreateHolidayQuickReturn(d, holidayDesc));
                    continue;
                }

                int idx = FindExactDateIndexDesc(navs, d);
                if (idx < 0)
                {
                    if (d < latestNavDate.Date)
                        list.Add(CreateHolidayQuickReturn(d, "Market Holiday"));
                    continue;
                }

                var navNew = navs[idx].NAV;
                var hasPrev = idx + 1 < navs.Count;
                var navOld = hasPrev ? navs[idx + 1].NAV : navs[idx].NAV;
                var prevDate = hasPrev ? navs[idx + 1].NavDate : navs[idx].NavDate;

                if (h.PurchaseDate.Date > d.Date)
                {
                    list.Add(new QuickReturnDto
                    {
                        Label = d.ToString("ddd, dd MMM", CultureInfo.InvariantCulture),
                        ReturnPercent = 0,
                        PeriodGainAmount = 0,
                        BaseCapital = 0,
                        CagrPercent = 0,
                        IsPositive = true,
                        HasData = true,
                        IsPartialPeriod = false,
                        ActualFromDate = prevDate.ToString("dd MMM", CultureInfo.InvariantCulture)
                    });
                    continue;
                }

                var (valNew, _, _) = PortfolioMapper.CalculateValuation(
                    h.Units, navNew, h.PurchaseNAV, h.InvestedAmount);
                var valOld = h.PurchaseDate.Date <= prevDate.Date
                    ? h.Units * navOld
                    : h.InvestedAmount;
                if (valOld <= 0) continue;

                var gain = valNew - valOld;
                var pct = Math.Round((gain / valOld) * 100, 4);

                list.Add(new QuickReturnDto
                {
                    Label = d.ToString("ddd, dd MMM", CultureInfo.InvariantCulture),
                    ReturnPercent = pct,
                    PeriodGainAmount = Math.Round(gain, 4),
                    BaseCapital = Math.Round(valOld, 4),
                    CagrPercent = 0,
                    IsPositive = gain >= 0,
                    HasData = true,
                    IsPartialPeriod = false,
                    ActualFromDate = prevDate.ToString("dd MMM", CultureInfo.InvariantCulture)
                });
            }

            return list;
        }

        private static List<DateTime> ResolveProgressiveWeekDates(
            DateTime latestNavDate,
            Dictionary<DateTime, string> holidayMap)
        {
            var todayIst = GetIstToday();
            var currentMonday = GetThisMonday(todayIst);
            var latestDate = latestNavDate.Date;

            DateTime targetMonday;
            DateTime capDate;

            if (latestDate >= currentMonday)
            {
                targetMonday = currentMonday;
                var friday = targetMonday.AddDays(4);
                capDate = todayIst > friday ? friday : todayIst;
            }
            else
            {
                targetMonday = GetThisMonday(latestDate);
                capDate = targetMonday.AddDays(4);
            }

            var dates = new List<DateTime>(5);
            for (var d = capDate; d >= targetMonday; d = d.AddDays(-1))
            {
                if (d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday)
                    continue;

                if (d <= latestDate || holidayMap.ContainsKey(d))
                    dates.Add(d);
            }

            return dates;
        }

        private static int FindExactDateIndexDesc(List<NavRecord> navListDesc, DateTime targetDate)
        {
            for (int i = 0; i < navListDesc.Count; i++)
            {
                var d = navListDesc[i].NavDate.Date;
                if (d == targetDate) return i;
                if (d < targetDate) break;
            }
            return -1;
        }

        private static QuickReturnDto CreateHolidayQuickReturn(DateTime date, string? reason) => new()
        {
            Label = date.ToString("ddd, dd MMM", CultureInfo.InvariantCulture),
            ReturnPercent = 0,
            PeriodGainAmount = 0,
            CagrPercent = 0,
            IsPositive = false,
            HasData = false,
            IsPartialPeriod = false,
            ActualFromDate = string.Empty,
            IsHoliday = true,
            HolidayReason = string.IsNullOrWhiteSpace(reason) ? "Market Holiday" : reason.Trim()
        };

        private static DateTime GetIstToday()
        {
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");
                return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).Date;
            }
            catch
            {
                try
                {
                    var tz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
                    return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).Date;
                }
                catch
                {
                    return DateTime.UtcNow.AddHours(5.5).Date;
                }
            }
        }

        /// <summary>
        /// Calculates lot-aware portfolio period return and P&amp;L over [targetDate .. Today]
        /// with exact PortfolioMapper folio parity to Portfolio Summary and GetPortfolioHistoryQuery.
        /// </summary>
        private QuickReturnDto CalcMemberPeriodReturn(
            string label,
            int daysBack,
            decimal years,                         // 0 = skip CAGR
            List<Domain.Entities.Holding> holdings,
            Dictionary<int, (decimal currentNAV, decimal currentValue)> snapshotMap,
            Dictionary<string, List<NavRecord>> navHistoryMap)
        {
            if (holdings == null || holdings.Count == 0)
                return new QuickReturnDto { Label = label, HasData = false };

            var targetDate = DateTime.Today.AddDays(-daysBack).Date;
            var earliestPortfolioPurchase = holdings.Min(h => h.PurchaseDate.Date);

            var preStartItems = new List<PortfolioMapper.ValuationItem>();
            var endItems = new List<PortfolioMapper.ValuationItem>();
            decimal newCash = 0;

            foreach (var h in holdings)
            {
                var hasSnap = snapshotMap.TryGetValue(h.Id, out var snap);
                var currentNav = hasSnap ? snap.currentNAV : 0m;
                var fallbackEnd = hasSnap ? snap.currentValue : h.InvestedAmount;

                if (h.PurchaseDate.Date > targetDate)
                {
                    newCash += h.InvestedAmount;
                    endItems.Add(new PortfolioMapper.ValuationItem(
                        h.InvestorUserId, h.SchemeCode, h.FolioNumber,
                        h.Units, h.PurchaseNAV, h.InvestedAmount,
                        currentNav, fallbackEnd));
                    continue;
                }

                if (!navHistoryMap.TryGetValue(h.SchemeCode, out var navList)
                    || navList == null || !navList.Any())
                    continue;

                var record = FindStrictPeriodNavRecord(navList, targetDate);
                if (record == null)
                    continue;

                preStartItems.Add(new PortfolioMapper.ValuationItem(
                    h.InvestorUserId, h.SchemeCode, h.FolioNumber,
                    h.Units, h.PurchaseNAV, h.InvestedAmount,
                    record.NAV, h.Units * record.NAV));

                endItems.Add(new PortfolioMapper.ValuationItem(
                    h.InvestorUserId, h.SchemeCode, h.FolioNumber,
                    h.Units, h.PurchaseNAV, h.InvestedAmount,
                    currentNav, fallbackEnd));
            }

            if (preStartItems.Count == 0)
            {
                if (CanUseSinceInceptionFallback(earliestPortfolioPurchase, DateTime.Today, years))
                {
                    return BuildFolioValuationPeriodReturn(
                        label, years,
                        preStartItems: new List<PortfolioMapper.ValuationItem>(),
                        endItems: endItems,
                        newCash: newCash,
                        isPartialPeriod: true,
                        actualFromDate: FormatSinceInceptionLabel(earliestPortfolioPurchase));
                }

                return new QuickReturnDto
                {
                    Label = label,
                    HasData = false,
                    IsPartialPeriod = false,
                    ActualFromDate = earliestPortfolioPurchase.ToString("dd MMM yyyy")
                };
            }

            var hasMidPeriodCashflows = newCash > 0;
            return BuildFolioValuationPeriodReturn(
                label, years, preStartItems, endItems, newCash,
                isPartialPeriod: hasMidPeriodCashflows,
                actualFromDate: hasMidPeriodCashflows
                    ? $"Includes ₹{Math.Round(newCash, 0).ToString("N0", CultureInfo.InvariantCulture)} invested in period"
                    : string.Empty);
        }

        private static QuickReturnDto BuildFolioValuationPeriodReturn(
            string label,
            decimal years,
            List<PortfolioMapper.ValuationItem> preStartItems,
            List<PortfolioMapper.ValuationItem> endItems,
            decimal newCash,
            bool isPartialPeriod,
            string actualFromDate)
        {
            var vStart = PortfolioMapper.CalculateAggregateCurrentValue(preStartItems);
            var vEnd = PortfolioMapper.CalculateAggregateCurrentValue(endItems);
            var baseCapital = vStart + newCash;
            if (baseCapital <= 0)
                return new QuickReturnDto { Label = label, HasData = false };

            var gain = Math.Round(vEnd - baseCapital, 2);
            var pct = Math.Round((gain / baseCapital) * 100, 4);
            decimal cagr = 0;
            if (years > 0 && !isPartialPeriod)
            {
                (_, _, cagr) = ComputePointToPointMetrics(baseCapital, vEnd, years);
            }

            return new QuickReturnDto
            {
                Label = label,
                ReturnPercent = pct,
                PeriodGainAmount = gain,
                BaseCapital = Math.Round(baseCapital, 2),
                CagrPercent = cagr,
                IsPositive = gain >= 0,
                HasData = true,
                IsPartialPeriod = isPartialPeriod,
                ActualFromDate = actualFromDate
            };
        }

        private static decimal? GetSinceInceptionFallbackMinYears(decimal periodYears) => periodYears switch
        {
            1m => 0.6m,
            2m => 1.1m,
            >= 3m => periodYears - 0.4m,
            _ => null
        };

        private static bool CanUseSinceInceptionFallback(DateTime earliestPurchaseDate, DateTime asOfDate, decimal periodYears)
        {
            var minYears = GetSinceInceptionFallbackMinYears(periodYears);
            if (!minYears.HasValue) return false;
            var elapsedYears = (decimal)(asOfDate.Date - earliestPurchaseDate.Date).TotalDays / 365m;
            return Math.Round(elapsedYears, 1, MidpointRounding.AwayFromZero) >= minYears.Value;
        }

        private static string FormatSinceInceptionLabel(DateTime earliestPurchaseDate) =>
            $"Since Inception ({earliestPurchaseDate.ToString("MMM", CultureInfo.InvariantCulture)} '{earliestPurchaseDate.ToString("yy", CultureInfo.InvariantCulture)})";

        /// <summary>
        /// Calculates lot-aware period return for a single holding lot.
        /// Uses scheme-level proximity fallback (1Y >= 0.6Y, 2Y >= 1.1Y, >=3Y: years - 0.4) to
        /// Since Inception only when the scheme itself has no strict target-date lot history.
        /// </summary>
        private QuickReturnDto CalcQuickReturn(
            string label,
            int daysBack,
            decimal years,
            List<NavRecord>? navList,
            Domain.Entities.Holding h,
            decimal currentNAV,
            decimal currentValue,
            DateTime schemeEarliestPurchase)
        {
            if (navList == null || !navList.Any() || currentNAV <= 0)
                return new QuickReturnDto { Label = label, HasData = false };

            var targetDate = DateTime.Today.AddDays(-daysBack).Date;

            if (h.PurchaseDate.Date > targetDate)
            {
                var unroundedCurrent = (h.PurchaseNAV > 0 && Math.Abs(currentNAV - h.PurchaseNAV) < 0.0001m)
                    ? h.InvestedAmount
                    : h.Units * currentNAV;
                var gainSincePurchase = Math.Round(currentValue - h.InvestedAmount, 4);

                var schemeHasStrictPreTargetHistory =
                    schemeEarliestPurchase.Date <= targetDate &&
                    FindStrictPeriodNavRecord(navList, targetDate) != null;

                if (!schemeHasStrictPreTargetHistory &&
                    CanUseSinceInceptionFallback(schemeEarliestPurchase, DateTime.Today, years))
                {
                    var exactFallbackGain = Math.Round(unroundedCurrent - h.InvestedAmount, 4);
                    var exactFallbackPct = h.InvestedAmount > 0
                        ? Math.Round((exactFallbackGain / h.InvestedAmount) * 100, 4) : 0;

                    return new QuickReturnDto
                    {
                        Label = label,
                        ReturnPercent = exactFallbackPct,
                        PeriodGainAmount = exactFallbackGain,
                        BaseCapital = h.InvestedAmount,
                        CagrPercent = 0,
                        IsPositive = exactFallbackGain >= 0,
                        HasData = true,
                        IsPartialPeriod = true,
                        ActualFromDate = FormatSinceInceptionLabel(schemeEarliestPurchase)
                    };
                }

                return new QuickReturnDto
                {
                    Label = label,
                    HasData = false,
                    BaseCapital = h.InvestedAmount,
                    PeriodGainAmount = gainSincePurchase,
                    IsPositive = gainSincePurchase >= 0,
                    ActualFromDate = schemeEarliestPurchase.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)
                };
            }

            var record = FindStrictPeriodNavRecord(navList, targetDate);
            if (record == null)
            {
                var earliest = GetEarliestPositiveNavDate(navList);
                return new QuickReturnDto
                {
                    Label = label,
                    HasData = false,
                    IsPartialPeriod = false,
                    ActualFromDate = earliest.HasValue ? earliest.Value.ToString("dd MMM yyyy") : string.Empty
                };
            }

            var startVal = h.Units * record.NAV;
            var (pct, gain, cagr) = ComputePointToPointMetrics(
                startVal, currentValue, years, precision: 4);

            return new QuickReturnDto
            {
                Label = label,
                ReturnPercent = pct,
                PeriodGainAmount = gain,
                BaseCapital = Math.Round(startVal, 4),
                CagrPercent = cagr,
                IsPositive = gain >= 0,
                HasData = true,
                IsPartialPeriod = false,
                ActualFromDate = string.Empty
            };
        }

        /// <summary>
        /// Calculates actual historical period return for the scheme detail screen.
        /// </summary>
        private PeriodDetailDto CalcPeriodDetail(
            string label,
            int daysBack,
            decimal years,
            List<NavRecord> navList,
            Domain.Entities.Holding holding,
            decimal currentNAV,
            decimal currentValue)
        {
            if (!navList.Any() || currentNAV <= 0)
                return new PeriodDetailDto { Label = label, HasData = false };

            var latestDate = navList[0].NavDate;
            var targetDate = latestDate.AddDays(-daysBack).Date;

            if (holding.PurchaseDate.Date > targetDate)
            {
                if (CanUseSinceInceptionFallback(holding.PurchaseDate, latestDate, years))
                {
                    var (fbPct, fbGain, _) = ComputePointToPointMetrics(
                        holding.InvestedAmount, currentValue, 0m);
                    return new PeriodDetailDto
                    {
                        Label = label,
                        ReturnPercent = fbPct,
                        PeriodGainAmount = fbGain,
                        CagrPercent = 0,
                        IsPositive = fbGain >= 0,
                        HasData = true,
                        IsPartialPeriod = true,
                        ActualFromDate = FormatSinceInceptionLabel(holding.PurchaseDate)
                    };
                }

                return new PeriodDetailDto
                {
                    Label = label,
                    HasData = false,
                    IsPartialPeriod = false,
                    ActualFromDate = holding.PurchaseDate.ToString("dd MMM yyyy")
                };
            }

            var record = FindStrictPeriodNavRecord(navList, targetDate);
            if (record == null)
            {
                var earliest = GetEarliestPositiveNavDate(navList);
                return new PeriodDetailDto
                {
                    Label = label,
                    HasData = false,
                    IsPartialPeriod = false,
                    ActualFromDate = earliest.HasValue ? earliest.Value.ToString("dd MMM yyyy") : string.Empty
                };
            }

            var (pct, gain, cagr) = ComputePointToPointMetrics(
                holding.Units * record.NAV, currentValue, years);

            return new PeriodDetailDto
            {
                Label = label,
                ReturnPercent = pct,
                PeriodGainAmount = gain,
                CagrPercent = cagr,
                IsPositive = gain >= 0,
                HasData = true,
                IsPartialPeriod = false,
                ActualFromDate = string.Empty
            };
        }

        // ── DB helpers ─────────────────────────────────────────────

        private async Task<Dictionary<int, (decimal currentNAV, decimal currentValue)>>
            GetLatestSnapshotsAsync(List<int> holdingIds)
        {
            var result = new Dictionary<int, (decimal, decimal)>();
            using var conn = new MySqlConnection(_connString);

            var sql = @"
                SELECT ps.HoldingId, ps.CurrentNAV, ps.CurrentValue
                FROM portfoliosnapshots ps
                INNER JOIN (
                    SELECT HoldingId, MAX(SnapshotDate) AS LatestDate
                    FROM portfoliosnapshots
                    WHERE HoldingId IN @HoldingIds
                    GROUP BY HoldingId
                ) latest
                    ON ps.HoldingId     = latest.HoldingId
                    AND ps.SnapshotDate = latest.LatestDate";

            var rows = await conn.QueryAsync<dynamic>(sql, new { HoldingIds = holdingIds });
            foreach (var r in rows)
                result[(int)r.HoldingId] = ((decimal)r.CurrentNAV, (decimal)r.CurrentValue);

            return result;
        }

        private async Task<Dictionary<string, List<NavRecord>>>
            GetNavHistoryAsync(List<string> schemeCodes)
        {
            var result = new Dictionary<string, List<NavRecord>>();
            if (!schemeCodes.Any()) return result;

            var cacheKey = $"FAMILY_NAV_HIST:v{_cacheState?.NavVersion ?? 1}:" + string.Join(",", schemeCodes.OrderBy(s => s));
            if (_cache != null && _cache.TryGetValue(cacheKey, out Dictionary<string, List<NavRecord>>? cached) && cached != null)
            {
                return cached;
            }

            using var conn = new MySqlConnection(_connString);

            // ── Extended to 10Y + buffer ───────────────────────────
            var fromDate = DateTime.Today.AddDays(-NavHistoryDays);

            var sql = @"
                SELECT SchemeCode, NAV, NavDate
                FROM detailedschemes
                WHERE SchemeCode IN @SchemeCodes
                  AND NavDate   >= @FromDate
                ORDER BY SchemeCode, NavDate DESC";

            var rows = await conn.QueryAsync<NavRecord>(
                sql, new { SchemeCodes = schemeCodes, FromDate = fromDate });

            foreach (var r in rows)
            {
                if (!result.ContainsKey(r.SchemeCode))
                    result[r.SchemeCode] = new List<NavRecord>();
                result[r.SchemeCode].Add(r);
            }

            _cache?.Set(cacheKey, result, TimeSpan.FromMinutes(30));
            return result;
        }

        private async Task<Dictionary<DateTime, string>> GetRecentHolidayMapAsync()
        {
            var todayIst = GetIstToday();
            var cacheKey = $"WEEK_HOLIDAYS:v{_cacheState?.NavVersion ?? 1}:{todayIst:yyyyMMdd}";
            if (_cache != null &&
                _cache.TryGetValue(cacheKey, out Dictionary<DateTime, string>? cached) &&
                cached != null)
            {
                return cached;
            }

            var result = new Dictionary<DateTime, string>();
            var fromDate = todayIst.AddDays(-21);
            var toDate = todayIst.AddDays(7);

            try
            {
                using var conn = new MySqlConnection(_connString);
                await conn.OpenAsync();

                try
                {
                    var rows = await conn.QueryAsync<HolidayRow>(
                        @"SELECT HolidayDate, COALESCE(NULLIF(TRIM(Description), ''), 'Market Holiday') AS Description
                          FROM marketholidays
                          WHERE HolidayDate >= @FromDate AND HolidayDate <= @ToDate",
                        new { FromDate = fromDate, ToDate = toDate });
                    foreach (var r in rows)
                        result[r.HolidayDate.Date] = r.Description;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "marketholidays query skipped or unavailable; checking schemeapimarketholidays.");
                }

                try
                {
                    var schemeRows = await conn.QueryAsync<DateTime>(
                        @"SELECT HolidayDate
                          FROM schemeapimarketholidays
                          WHERE HolidayDate >= @FromDate AND HolidayDate <= @ToDate",
                        new { FromDate = fromDate, ToDate = toDate });
                    foreach (var dt in schemeRows)
                    {
                        if (!result.ContainsKey(dt.Date))
                            result[dt.Date] = "Market Holiday";
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "schemeapimarketholidays query skipped or unavailable.");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed loading holiday calendar for progressive daily ledger.");
            }

            _cache?.Set(cacheKey, result, TimeSpan.FromMinutes(15));
            return result;
        }

        private class HolidayRow
        {
            public DateTime HolidayDate { get; set; }
            public string Description { get; set; } = string.Empty;
        }

        // ── Category / initials helpers ────────────────────────────

        private static (int equity, int debt, int hybrid) GetSchemeCategoryCounts(
            List<Domain.Entities.Holding> holdings)
        {
            var distinct = holdings
                .GroupBy(h => h.SchemeCode)
                .Select(g => g.First().SchemeName.ToLower());

            int equity = 0, debt = 0, hybrid = 0;
            foreach (var name in distinct)
            {
                if (name.Contains("hybrid") || name.Contains("balance")) hybrid++;
                else if (name.Contains("debt") || name.Contains("bond") ||
                         name.Contains("liquid") || name.Contains("gilt") ||
                         name.Contains("psu") || name.Contains("income")) debt++;
                else equity++;
            }
            return (equity, debt, hybrid);
        }

        private static string GetInitials(string name)
        {
            var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2
                ? $"{parts[0][0]}{parts[^1][0]}".ToUpper()
                : name.Length >= 2 ? name[..2].ToUpper() : name.ToUpper();
        }

        private static string GetCategorySummary(List<Domain.Entities.Holding> holdings)
        {
            var cats = new HashSet<string>();
            foreach (var h in holdings)
            {
                var n = h.SchemeName.ToLower();
                if (n.Contains("equity") || n.Contains("large") ||
                         n.Contains("mid") || n.Contains("small")) cats.Add("Equity");
                else if (n.Contains("debt") || n.Contains("bond") ||
                         n.Contains("liquid") || n.Contains("psu")) cats.Add("Debt");
                else if (n.Contains("hybrid") || n.Contains("balance")) cats.Add("Hybrid");
                else cats.Add("Equity");
            }
            return string.Join(" + ", cats.OrderBy(c => c));
        }

        private static DateTime GetThisMonday(DateTime date)
        {
            int diff = (7 + (date.DayOfWeek - DayOfWeek.Monday)) % 7;
            return date.Date.AddDays(-diff);
        }

        private static FamilyOverviewDto ProjectSummaryOnly(FamilyOverviewDto full) => new()
        {
            TotalFamilyInvested = full.TotalFamilyInvested,
            TotalFamilyCurrentValue = full.TotalFamilyCurrentValue,
            TotalFamilyGain = full.TotalFamilyGain,
            TotalFamilyGainPercent = full.TotalFamilyGainPercent,
            IsFamilyGain = full.IsFamilyGain,
            TotalMembers = full.TotalMembers,
            TotalSchemes = full.TotalSchemes,
            EquitySchemeCount = full.EquitySchemeCount,
            DebtSchemeCount = full.DebtSchemeCount,
            HybridSchemeCount = full.HybridSchemeCount,
            FamilyYesterdayReturn = full.FamilyYesterdayReturn,
            ProgressiveDailyReturns = full.ProgressiveDailyReturns,
            ReportDate = full.ReportDate,
            Members = full.Members.Select(m => new MemberSummaryDto
            {
                InvestorUserId = m.InvestorUserId,
                InvestorName = m.InvestorName,
                Initials = m.Initials,
                TotalInvested = m.TotalInvested,
                TotalCurrentValue = m.TotalCurrentValue,
                TotalGain = m.TotalGain,
                TotalGainPercent = m.TotalGainPercent,
                IsGain = m.IsGain,
                SchemeCount = m.SchemeCount,
                HoldingCount = m.HoldingCount,
                CategorySummary = m.CategorySummary,
                DayBefore = m.DayBefore,
                Yesterday = m.Yesterday,
                ThisWeek = m.ThisWeek,
                OneMonth = m.OneMonth,
                OneYear = m.OneYear,
                TwoYear = m.TwoYear,
                ThreeYear = m.ThreeYear,
                FiveYear = m.FiveYear,
                TenYear = m.TenYear,
                ProgressiveDailyReturns = m.ProgressiveDailyReturns,
                Holdings = null
            }).ToList()
        };

        private static (decimal Pct, decimal Gain, decimal Cagr) ComputePointToPointMetrics(
            decimal periodAgoValue,
            decimal currentValue,
            decimal years,
            int precision = 2)
        {
            var gain = currentValue - periodAgoValue;
            var pct = periodAgoValue > 0
                ? Math.Round((gain / periodAgoValue) * 100, 4) : 0;

            decimal cagr = 0;
            if (years > 0 && periodAgoValue > 0)
            {
                cagr = Math.Round(
                    (decimal)(Math.Pow(
                        (double)(currentValue / periodAgoValue),
                        (double)(1m / years)) - 1) * 100, 4);
            }

            return (pct, Math.Round(gain, precision), cagr);
        }

        /// <summary>
        /// Binary-searches descending-sorted NAV records for the latest positive entry on or
        /// before targetDate within a weekend/holiday window, returning null if insufficient history.
        /// </summary>
        private static NavRecord? FindStrictPeriodNavRecord(
            List<NavRecord> navListDesc,
            DateTime targetDate,
            int maxHolidayGapDays = 14)
        {
            if (navListDesc == null || navListDesc.Count == 0)
                return null;

            int lo = 0, hi = navListDesc.Count - 1, firstAtOrBefore = -1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (navListDesc[mid].NavDate.Date <= targetDate.Date)
                {
                    firstAtOrBefore = mid;
                    hi = mid - 1;
                }
                else
                {
                    lo = mid + 1;
                }
            }

            if (firstAtOrBefore < 0)
                return null;

            var minAcceptableDate = targetDate.Date.AddDays(-maxHolidayGapDays);
            for (int i = firstAtOrBefore; i < navListDesc.Count; i++)
            {
                if (navListDesc[i].NavDate.Date < minAcceptableDate)
                    return null;
                if (navListDesc[i].NAV > 0)
                    return navListDesc[i];
            }

            return null;
        }

        private static DateTime? GetEarliestPositiveNavDate(List<NavRecord>? navListDesc)
        {
            if (navListDesc == null || navListDesc.Count == 0)
                return null;

            for (int i = navListDesc.Count - 1; i >= 0; i--)
            {
                if (navListDesc[i].NAV > 0)
                    return navListDesc[i].NavDate.Date;
            }
            return null;
        }

        private class NavRecord
        {
            public string SchemeCode { get; set; } = string.Empty;
            public decimal NAV { get; set; }
            public DateTime NavDate { get; set; }
        }
    }
}