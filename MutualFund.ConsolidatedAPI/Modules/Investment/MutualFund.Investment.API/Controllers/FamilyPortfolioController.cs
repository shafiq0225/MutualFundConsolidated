using MutualFund.Investment.Application.Family.Queries;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MutualFundNav.API.Services;

namespace MutualFund.Investment.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize(Policy = "CanViewInvestorPage")]
    public class FamilyPortfolioController : BaseController
    {
        private readonly FamilyPortfolioQuery _query;
        private readonly ILogger<FamilyPortfolioController> _logger;
        private readonly NavSyncCoordinator? _navSyncCoordinator;

        public FamilyPortfolioController(
            FamilyPortfolioQuery query,
            ILogger<FamilyPortfolioController> logger,
            NavSyncCoordinator? navSyncCoordinator = null)
        {
            _query = query;
            _logger = logger;
            _navSyncCoordinator = navSyncCoordinator;
        }

        /// <summary>
        /// Screen 1 — Family Overview
        /// GET /api/family/portfolio
        /// Total family value + all members summary
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> GetFamilyOverview(
            [FromQuery] bool includeHoldings = false)
        {
            if (_navSyncCoordinator != null)
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(30), HttpContext.RequestAborted);

            var result = await _query.GetFamilyOverviewAsync(includeHoldings);

            if (!result.IsSuccess)
                return BadRequest(new { error = result.ErrorMessage });

            return Ok(result.Data);
        }

        /// <summary>
        /// Screen 2 — Member Holdings
        /// GET /api/family/portfolio/{userId}
        /// One member's holdings with quick period returns
        /// </summary>
        [HttpGet("{userId}")]
        public async Task<IActionResult> GetMemberHoldings(string userId)
        {
            // Non-admin can only see own holdings
            if (!CanViewAllPortfolioData && userId != CurrentUserId)
                return Forbid();

            if (_navSyncCoordinator != null)
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(30), HttpContext.RequestAborted);

            var result = await _query.GetMemberHoldingsAsync(userId);

            if (!result.IsSuccess)
                return NotFound(new { error = result.ErrorMessage });

            return Ok(result.Data);
        }

        /// <summary>
        /// Screen 3 — Scheme Detail
        /// GET /api/family/portfolio/{userId}/scheme/{schemeCode}
        /// Full scheme detail: units, avg NAV, daily/weekly/period returns
        /// </summary>
        [HttpGet("{userId}/scheme/{schemeCode}")]
        public async Task<IActionResult> GetSchemeDetail(
            string userId,
            string schemeCode)
        {
            if (!CanViewAllPortfolioData && userId != CurrentUserId)
                return Forbid();

            if (_navSyncCoordinator != null)
                await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(30), HttpContext.RequestAborted);

            var result = await _query
                .GetSchemeDetailAsync(userId, schemeCode);

            if (!result.IsSuccess)
                return NotFound(new { error = result.ErrorMessage });

            return Ok(result.Data);
        }
    }
}