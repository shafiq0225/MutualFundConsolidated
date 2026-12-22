namespace MutualFund.Investment.Application.Portfolio.Dtos
{
    public class PortfolioMarketCapSplitResponseDto
    {
        public decimal EquityTotalInvested { get; set; }
        public decimal EquityTotalCurrentValue { get; set; }
        public decimal TotalPortfolioCurrentValue { get; set; }
        public decimal EquitySharePercent { get; set; }
        public int EquitySchemeCount { get; set; }
        public List<MarketCapSplitItemDto> Items { get; set; } = new();
    }

    public class MarketCapSplitItemDto
    {
        public string MarketCap { get; set; } = string.Empty;
        public decimal EstimatedValue { get; set; }
        public decimal AllocationPercent { get; set; }
        public int ContributingSchemes { get; set; }
        public string Color { get; set; } = string.Empty;
    }
}
