using MutualFund.Investment.Application.Portfolio.Dtos;
using MutualFund.Investment.Application.Portfolio.Services;
using MutualFund.Investment.Domain.Common;
using MutualFund.Investment.Domain.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace MutualFund.Investment.Application.Portfolio.Queries
{
    public class GetAllHoldingsQuery
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly ILogger<GetAllHoldingsQuery> _logger;
        private readonly INavRateService? _navRateService;
        private readonly IMemoryCache? _cache;
        private readonly PortfolioCacheState? _cacheState;

        public GetAllHoldingsQuery(
            IUnitOfWork unitOfWork,
            ILogger<GetAllHoldingsQuery> logger,
            INavRateService? navRateService = null,
            IMemoryCache? cache = null,
            PortfolioCacheState? cacheState = null)
        {
            _unitOfWork = unitOfWork;
            _logger = logger;
            _navRateService = navRateService;
            _cache = cache;
            _cacheState = cacheState;
        }

        /// <summary>
        /// Admin: get all active holdings with latest P&L.
        /// </summary>
        public async Task<Result<IEnumerable<HoldingDto>>> ExecuteAsync()
        {
            try
            {
                var cacheKey = $"HOLDINGS_ALL:v{_cacheState?.PortfolioVersion ?? 1}";
                if (_cache != null &&
                    _cache.TryGetValue(cacheKey, out List<HoldingDto>? cached) &&
                    cached != null)
                {
                    return Result<IEnumerable<HoldingDto>>.Success(cached);
                }

                var holdingsList = (await _unitOfWork.Holdings.GetAllActiveAsync()).ToList();
                var holdingIds = holdingsList.Select(h => h.Id).ToList();
                var schemeCodes = holdingsList.Select(h => h.SchemeCode).Distinct().ToList();

                // Run EF latest-snapshot query concurrently with Dapper/cached fund-name lookup
                // (NavRateService uses its own MySqlConnection/IMemoryCache, never sharing _unitOfWork DbContext).
                var snapshotsTask = _unitOfWork.Portfolio.GetLatestForHoldingsAsync(holdingIds);
                var fundNamesTask = _navRateService != null
                    ? _navRateService.GetLatestFundNamesAsync(schemeCodes)
                    : Task.FromResult(new Dictionary<string, string>());

                await Task.WhenAll(snapshotsTask, fundNamesTask);
                var snapshotsDict = snapshotsTask.Result;
                var fundNameMap = fundNamesTask.Result;

                var result = holdingsList.Select(holding =>
                    PortfolioMapper.ToHoldingDto(
                        holding,
                        snapshotsDict.TryGetValue(holding.Id, out var snapshot) ? snapshot : null,
                        PortfolioMapper.ResolveFundName(holding.FundName, fundNameMap, holding.SchemeCode)
                    )
                ).ToList();

                _cache?.Set(cacheKey, result, TimeSpan.FromMinutes(2));

                return Result<IEnumerable<HoldingDto>>
                    .Success(result);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching all holdings");
                return Result<IEnumerable<HoldingDto>>
                    .Failure($"Failed to fetch holdings: {ex.Message}");
            }
        }
    }
}