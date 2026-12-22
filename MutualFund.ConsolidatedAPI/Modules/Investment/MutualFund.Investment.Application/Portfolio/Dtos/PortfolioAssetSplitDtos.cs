namespace MutualFund.Investment.Application.Portfolio.Dtos
{
    public class PortfolioAssetSplitResponseDto
    {
        public decimal TotalInvested { get; set; }
        public decimal TotalCurrentValue { get; set; }
        public decimal TotalProfitLoss { get; set; }
        public decimal OverallReturnPercent { get; set; }
        public int TotalSchemes { get; set; }
        public List<AssetSplitItemDto> Items { get; set; } = new();
    }

    public class AssetSplitItemDto
    {
        public string AssetClass { get; set; } = string.Empty;
        public decimal InvestedAmount { get; set; }
        public decimal CurrentValue { get; set; }
        public decimal ProfitLoss { get; set; }
        public decimal ReturnPercent { get; set; }
        public decimal AllocationPercent { get; set; }
        public int SchemeCount { get; set; }
        public string Color { get; set; } = string.Empty;
    }
}
