using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MutualFund.Investment.Application.Analytics.Queries;
using MutualFundNav.API.Services;
using System.Security.Claims;

namespace MutualFund.Investment.API.Controllers
{
    [Route("api/[controller]")]
    [Authorize(Policy = "CanViewInvestorPage")]
    public class AnalyticsController : BaseController
    {
        private readonly PortfolioAnalyticsQuery _analyticsQuery;
        private readonly GetXirrQuery _xirrQuery;
        private readonly NavSyncCoordinator? _navSyncCoordinator;

        public AnalyticsController(
            PortfolioAnalyticsQuery analyticsQuery,
            GetXirrQuery xirrQuery,
            NavSyncCoordinator? navSyncCoordinator = null)
        {
            _analyticsQuery = analyticsQuery;
            _xirrQuery = xirrQuery;
            _navSyncCoordinator = navSyncCoordinator;
        }

        [HttpGet]
        public async Task<IActionResult> GetAnalytics([FromQuery] string? investorUserId = null)
        {
            if (_navSyncCoordinator != null)
            {
                await _navSyncCoordinator.WaitForSyncAsync(
                    TimeSpan.FromSeconds(30), HttpContext.RequestAborted);
            }

            if (!TryResolveInvestorScope(investorUserId, out var resolvedId, out var altPan))
                return Forbid();

            var result = await _analyticsQuery.ExecuteAsync(resolvedId, altPan);
            if (!result.IsSuccess)
                return BadRequest(new { error = result.ErrorMessage });

            return Ok(result.Data);
        }

        [HttpGet("month-orders")]
        public async Task<IActionResult> GetMonthOrders(
            [FromQuery] int year,
            [FromQuery] int month,
            [FromQuery] string? schemeCode = null,
            [FromQuery] string? investorUserId = null)
        {
            if (year < 2000 || month < 1 || month > 12)
                return BadRequest(new { error = "Valid year and month (1-12) are required." });

            if (!TryResolveInvestorScope(investorUserId, out var resolvedId, out var altPan))
                return Forbid();

            var result = await _analyticsQuery.GetMonthOrdersAsync(year, month, schemeCode, resolvedId, altPan);
            if (!result.IsSuccess)
                return BadRequest(new { error = result.ErrorMessage });

            return Ok(result.Data);
        }

        /// <summary>
        /// Money-weighted (XIRR) returns — portfolio total plus per-scheme
        /// and per-investor breakdowns. Computed from Active orders valued
        /// at latest NAV.
        /// </summary>
        [HttpGet("xirr")]
        public async Task<IActionResult> GetXirr(
            [FromQuery] string? investorUserId = null,
            [FromQuery] string? schemeCode = null,
            [FromQuery] int? yearsBack = null,
            [FromQuery] DateTime? fromDate = null,
            [FromQuery] DateTime? toDate = null)
        {
            if (_navSyncCoordinator != null)
            {
                await _navSyncCoordinator.WaitForSyncAsync(
                    TimeSpan.FromSeconds(30), HttpContext.RequestAborted);
            }

            if (!TryResolveInvestorScope(investorUserId, out var resolvedId, out var altPan))
                return Forbid();

            var result = await _xirrQuery.ExecuteAsync(
                resolvedId, altPan, schemeCode,
                yearsBack is > 0 and <= 50 ? yearsBack : null,
                fromDate, toDate);
            if (!result.IsSuccess)
                return BadRequest(new { error = result.ErrorMessage });

            return Ok(result.Data);
        }
    }
}
