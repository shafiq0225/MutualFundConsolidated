using MutualFund.Investment.Application.Orders.Dtos;
using MutualFund.Investment.Application.Portfolio.Dtos;
using MutualFund.Investment.Domain.Common;
using MutualFund.Investment.Domain.Enums;
using MutualFund.Investment.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace MutualFund.Investment.Application.Orders.Queries
{
    public class GetAllOrdersQuery
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly ILogger<GetAllOrdersQuery> _logger;
        private readonly INavRateService? _navRateService;

        public GetAllOrdersQuery(
            IUnitOfWork unitOfWork,
            ILogger<GetAllOrdersQuery> logger,
            INavRateService? navRateService = null)
        {
            _unitOfWork = unitOfWork;
            _logger = logger;
            _navRateService = navRateService;
        }

        // ← Single optional filter parameter
        public async Task<Result<IEnumerable<InvestmentOrderDto>>> ExecuteAsync(
            string? investorIdFilter = null,
            string? statusFilter = null)
        {
            try
            {
                IEnumerable<Domain.Entities.InvestmentOrder> orders;

                if (!string.IsNullOrWhiteSpace(investorIdFilter))
                {
                    orders = await _unitOfWork.Orders
                        .GetByInvestorAsync(investorIdFilter);
                }
                else if (!string.IsNullOrWhiteSpace(statusFilter) &&
                         Enum.TryParse<OrderStatus>(
                             statusFilter, true, out var status))
                {
                    orders = await _unitOfWork.Orders
                        .GetByStatusAsync(status);
                }
                else
                {
                    orders = await _unitOfWork.Orders.GetAllAsync();
                }

                var dtos = OrderMapper.ToDtoList(orders).ToList();
                if (_navRateService != null && dtos.Count > 0)
                {
                    var schemeCodes = dtos.Select(o => o.SchemeCode).Distinct().ToList();
                    var fundNameMap = await _navRateService.GetLatestFundNamesAsync(schemeCodes);
                    foreach (var dto in dtos)
                    {
                        dto.FundName = PortfolioMapper.ResolveFundName(dto.FundName, fundNameMap, dto.SchemeCode);
                    }
                }

                return Result<IEnumerable<InvestmentOrderDto>>
                    .Success(dtos);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching orders");
                return Result<IEnumerable<InvestmentOrderDto>>
                    .Failure($"Failed to fetch orders: {ex.Message}");
            }
        }
    }
}