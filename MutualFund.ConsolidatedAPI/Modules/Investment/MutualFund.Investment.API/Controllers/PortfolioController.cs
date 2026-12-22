using MutualFund.Investment.Application.Portfolio.Queries;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MutualFundNav.API.Services;
using MutualFundNav.Domain.Interfaces;
using InvestmentUnitOfWork = MutualFund.Investment.Domain.Interfaces.IUnitOfWork;

namespace MutualFund.Investment.API.Controllers
{
    [Authorize]
    [Route("api/[controller]")]
    public class PortfolioController : BaseController
    {
        private readonly GetPortfolioQuery _getPortfolio;
        private readonly GetFamilyPortfolioQuery _getFamilyPortfolio;
        private readonly GetAllHoldingsQuery _getAllHoldings;
        private readonly ILogger<PortfolioController> _logger;
        private readonly NavSyncCoordinator? _navSyncCoordinator;
        private readonly IDateHelper? _dateHelper;
        private readonly InvestmentUnitOfWork? _uow;
        private readonly GetPortfolioHistoryQuery? _getPortfolioHistory;
        private readonly GetPortfolioAssetSplitQuery? _getPortfolioAssetSplit;
        private readonly GetPortfolioMarketCapSplitQuery? _getPortfolioMarketCapSplit;
        private readonly GetPortfolioSchemeBreakdownQuery? _getPortfolioSchemeBreakdown;
        private readonly GetPortfolioSchemeComparisonQuery? _getPortfolioSchemeComparison;

        public PortfolioController(
            GetPortfolioQuery getPortfolio,
            GetFamilyPortfolioQuery getFamilyPortfolio,
            GetAllHoldingsQuery getAllHoldings,
            ILogger<PortfolioController> logger,
            NavSyncCoordinator? navSyncCoordinator = null,
            IDateHelper? dateHelper = null,
            InvestmentUnitOfWork? uow = null,
            GetPortfolioHistoryQuery? getPortfolioHistory = null,
            GetPortfolioAssetSplitQuery? getPortfolioAssetSplit = null,
            GetPortfolioMarketCapSplitQuery? getPortfolioMarketCapSplit = null,
            GetPortfolioSchemeBreakdownQuery? getPortfolioSchemeBreakdown = null,
            GetPortfolioSchemeComparisonQuery? getPortfolioSchemeComparison = null)
        {
            _getPortfolio = getPortfolio;
            _getFamilyPortfolio = getFamilyPortfolio;
            _getAllHoldings = getAllHoldings;
            _logger = logger;
            _navSyncCoordinator = navSyncCoordinator;
            _dateHelper = dateHelper;
            _uow = uow;
            _getPortfolioHistory = getPortfolioHistory;
            _getPortfolioAssetSplit = getPortfolioAssetSplit;
            _getPortfolioMarketCapSplit = getPortfolioMarketCapSplit;
            _getPortfolioSchemeBreakdown = getPortfolioSchemeBreakdown;
            _getPortfolioSchemeComparison = getPortfolioSchemeComparison;
        }

        // ── GET /api/portfolio/me ──────────────────────────────────
        /// <summary>
        /// Get my own portfolio report.
        /// Available to all roles.
        /// </summary>
        [HttpGet("me")]
        [Authorize(Policy = "AnyRole")]
        public async Task<IActionResult> GetMyPortfolio(
            [FromQuery] DateTime? asOfDate = null)
        {
            if (_navSyncCoordinator != null)
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(30), HttpContext.RequestAborted);

            var result = await _getPortfolio.ExecuteAsync(
                CurrentUserId,
                CurrentUserName,
                asOfDate);

            if (!result.IsSuccess)
                return BadRequest(new { error = result.ErrorMessage });

            return Ok(result.Data);
        }

        // ── GET /api/portfolio/investor/{userId} ───────────────────
        /// <summary>
        /// Get portfolio report for a specific investor.
        /// Admin/Employee only.
        /// </summary>
        [HttpGet("investor/{userId}")]
        [Authorize(Policy = "CanViewAllPortfolio")]
        public async Task<IActionResult> GetByInvestor(
            string userId,
            [FromQuery] string? investorName = null,
            [FromQuery] DateTime? asOfDate = null)
        {
            if (_navSyncCoordinator != null)
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(30), HttpContext.RequestAborted);

            var result = await _getPortfolio.ExecuteAsync(
                userId,
                investorName ?? userId,
                asOfDate);

            if (!result.IsSuccess)
                return BadRequest(new { error = result.ErrorMessage });

            return Ok(result.Data);
        }

        // ── GET /api/portfolio/family ──────────────────────────────
        /// <summary>
        /// Get combined portfolio for all family members.
        /// Phase 1: All roles can see all investments.
        /// </summary>
        [HttpGet("family")]
        [Authorize(Policy = "CanViewInvestorPage")]
        public async Task<IActionResult> GetFamilyPortfolio(
            [FromQuery] DateTime? asOfDate = null)
        {
            if (_navSyncCoordinator != null)
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(30), HttpContext.RequestAborted);

            var result = await _getFamilyPortfolio.ExecuteAsync(asOfDate);

            if (!result.IsSuccess)
                return BadRequest(new { error = result.ErrorMessage });

            return Ok(result.Data);
        }

        // ── GET /api/portfolio/holdings ────────────────────────────
        /// <summary>
        /// Get all active holdings with latest P&L values.
        /// Admin/Employee only — full list view.
        /// </summary>
        [HttpGet("holdings")]
        [Authorize(Policy = "CanViewAllPortfolio")]
        public async Task<IActionResult> GetAllHoldings()
        {
            if (_navSyncCoordinator != null)
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(30), HttpContext.RequestAborted);

            var result = await _getAllHoldings.ExecuteAsync();

            if (!result.IsSuccess)
                return BadRequest(new { error = result.ErrorMessage });

            return Ok(result.Data);
        }

        // ── GET /api/portfolio/daily-update-status ─────────────────
        /// <summary>
        /// Returns whether the pre-calculation informational banner should be shown.
        /// Shown only between 12:00 AM and 5:30 AM IST (until daily snapshot completes)
        /// when the previous calendar day was a market trading day.
        /// </summary>
        [HttpGet("daily-update-status")]
        [Authorize(Policy = "AnyRole")]
        public async Task<IActionResult> GetDailyUpdateStatus()
        {
            if (_navSyncCoordinator != null)
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(30), HttpContext.RequestAborted);

            var istTz = GetIstTimeZone();
            var nowIst = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, istTz);
            var todayIst = nowIst.Date;
            var yesterdayIst = todayIst.AddDays(-1);

            var isWithinPreUpdateWindow = nowIst.TimeOfDay < new TimeSpan(5, 30, 0);
            if (!isWithinPreUpdateWindow || _dateHelper is null || _uow is null)
            {
                return Ok(BuildDailyUpdateStatus(false, true, false, yesterdayIst, nowIst));
            }

            var yesterdayWasTradingDay = await _dateHelper.IsTradingDayAsync(yesterdayIst);
            if (!yesterdayWasTradingDay)
            {
                return Ok(BuildDailyUpdateStatus(false, true, false, yesterdayIst, nowIst));
            }

            var activeHoldings = await _uow.Holdings.GetAllActiveAsync();
            var isCalculationCompleted = !activeHoldings.Any();
            if (!isCalculationCompleted)
            {
                var latestSnapshots = await _uow.Portfolio.GetAllLatestAsync();
                isCalculationCompleted = latestSnapshots.Any(s => s.SnapshotDate.Date >= yesterdayIst);
            }

            return Ok(BuildDailyUpdateStatus(!isCalculationCompleted, isCalculationCompleted, true, yesterdayIst, nowIst));
        }

        private static object BuildDailyUpdateStatus(
            bool shouldShowBanner,
            bool isCalculationCompleted,
            bool yesterdayWasTradingDay,
            DateTime targetDate,
            DateTime nowIst) => new
        {
            shouldShowBanner,
            isCalculationCompleted,
            yesterdayWasTradingDay,
            targetDate = targetDate.ToString("yyyy-MM-dd"),
            currentIstTime = nowIst.ToString("yyyy-MM-dd HH:mm:ss"),
            scheduleWindowIst = "5:00 AM - 5:15 AM IST"
        };

        private static TimeZoneInfo GetIstTimeZone()
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");
            }
            catch
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
            }
        }
        /// <summary>
        /// Daily time-series comparing cumulative Invested vs Current Market Value
        /// for the Portfolio Analyse view (MF Portfolio analysis chart).
        /// </summary>
        [HttpGet("history")]
        [Authorize(Policy = "CanViewInvestorPage")]
        [ProducesResponseType(typeof(MutualFund.Investment.Application.Portfolio.Dtos.PortfolioHistoryResponseDto), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<IActionResult> GetPortfolioHistory(
            [FromQuery] string? investorUserId = null,
            [FromQuery] string? schemeCode = null,
            [FromQuery] DateTime? fromDate = null,
            [FromQuery] DateTime? toDate = null,
            CancellationToken ct = default)
        {
            if (_navSyncCoordinator != null)
            {
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(15), ct);
            }

            if (!TryResolveInvestorScope(investorUserId, out var resolvedId, out var altPan))
            {
                return Forbid();
            }

            if (_getPortfolioHistory == null)
            {
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Portfolio history query unavailable." });
            }

            var result = await _getPortfolioHistory.ExecuteAsync(
                resolvedId, altPan, schemeCode, fromDate, toDate, ct);

            return result.IsSuccess
                ? Ok(result.Data)
                : BadRequest(new { message = result.ErrorMessage });
        }

        /// <summary>
        /// Asset-class allocation breakdown (Equity / Debt / Commodities / Hybrid)
        /// weighted by folio-aggregated current market value for the Analyse view.
        /// </summary>
        [HttpGet("asset-split")]
        [Authorize(Policy = "CanViewInvestorPage")]
        [ProducesResponseType(typeof(MutualFund.Investment.Application.Portfolio.Dtos.PortfolioAssetSplitResponseDto), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<IActionResult> GetPortfolioAssetSplit(
            [FromQuery] string? investorUserId = null,
            [FromQuery] string? schemeCode = null,
            [FromQuery] DateTime? fromDate = null,
            [FromQuery] DateTime? toDate = null,
            CancellationToken ct = default)
        {
            if (_navSyncCoordinator != null)
            {
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(15), ct);
            }

            if (!TryResolveInvestorScope(investorUserId, out var resolvedId, out var altPan))
            {
                return Forbid();
            }

            if (_getPortfolioAssetSplit == null)
            {
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Portfolio asset split query unavailable." });
            }

            var result = await _getPortfolioAssetSplit.ExecuteAsync(
                resolvedId, altPan, schemeCode, fromDate, toDate, ct);

            return result.IsSuccess
                ? Ok(result.Data)
                : BadRequest(new { message = result.ErrorMessage });
        }

        /// <summary>
        /// Market capitalization allocation (Large Cap / Mid Cap / Small Cap)
        /// across the Equity sleeve for the Portfolio Analyse view.
        /// </summary>
        [HttpGet("market-cap-split")]
        [Authorize(Policy = "CanViewInvestorPage")]
        [ProducesResponseType(typeof(MutualFund.Investment.Application.Portfolio.Dtos.PortfolioMarketCapSplitResponseDto), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<IActionResult> GetPortfolioMarketCapSplit(
            [FromQuery] string? investorUserId = null,
            [FromQuery] string? schemeCode = null,
            [FromQuery] DateTime? fromDate = null,
            [FromQuery] DateTime? toDate = null,
            CancellationToken ct = default)
        {
            if (_navSyncCoordinator != null)
            {
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(15), ct);
            }

            if (!TryResolveInvestorScope(investorUserId, out var resolvedId, out var altPan))
            {
                return Forbid();
            }

            if (_getPortfolioMarketCapSplit == null)
            {
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Portfolio market cap split query unavailable." });
            }

            var result = await _getPortfolioMarketCapSplit.ExecuteAsync(
                resolvedId, altPan, schemeCode, fromDate, toDate, ct);

            return result.IsSuccess
                ? Ok(result.Data)
                : BadRequest(new { message = result.ErrorMessage });
        }

        /// <summary>
        /// Scheme-by-scheme portfolio weight, invested, current market value, and return %
        /// breakdown for the Scheme-wise analysis table.
        /// </summary>
        [HttpGet("scheme-breakdown")]
        [Authorize(Policy = "CanViewInvestorPage")]
        [ProducesResponseType(typeof(MutualFund.Investment.Application.Portfolio.Dtos.PortfolioSchemeBreakdownResponseDto), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<IActionResult> GetPortfolioSchemeBreakdown(
            [FromQuery] string? investorUserId = null,
            [FromQuery] DateTime? fromDate = null,
            [FromQuery] DateTime? toDate = null,
            CancellationToken ct = default)
        {
            if (_navSyncCoordinator != null)
            {
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(15), ct);
            }

            if (!TryResolveInvestorScope(investorUserId, out var resolvedId, out var altPan))
            {
                return Forbid();
            }

            if (_getPortfolioSchemeBreakdown == null)
            {
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Portfolio scheme breakdown query unavailable." });
            }

            var result = await _getPortfolioSchemeBreakdown.ExecuteAsync(
                resolvedId, altPan, fromDate, toDate, ct);

            return result.IsSuccess
                ? Ok(result.Data)
                : BadRequest(new { message = result.ErrorMessage });
        }

        /// <summary>
        /// Aligned daily time-series across selected schemes for the Compare Schemes (%) overlay chart.
        /// </summary>
        [HttpGet("scheme-comparison")]
        [Authorize(Policy = "CanViewInvestorPage")]
        [ProducesResponseType(typeof(MutualFund.Investment.Application.Portfolio.Dtos.PortfolioSchemeComparisonResponseDto), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<IActionResult> GetPortfolioSchemeComparison(
            [FromQuery] string? investorUserId = null,
            [FromQuery] string? schemeCodes = null,
            [FromQuery] DateTime? fromDate = null,
            [FromQuery] DateTime? toDate = null,
            CancellationToken ct = default)
        {
            if (_navSyncCoordinator != null)
            {
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(15), ct);
            }

            if (!TryResolveInvestorScope(investorUserId, out var resolvedId, out var altPan))
            {
                return Forbid();
            }

            if (_getPortfolioSchemeComparison == null)
            {
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Portfolio scheme comparison query unavailable." });
            }

            var result = await _getPortfolioSchemeComparison.ExecuteAsync(
                resolvedId, altPan, schemeCodes, fromDate, toDate, ct);

            return result.IsSuccess
                ? Ok(result.Data)
                : BadRequest(new { message = result.ErrorMessage });
        }
    }
}