namespace MutualFund.Investment.Application.Portfolio.Dtos
{
    public class PortfolioHistoryResponseDto
    {
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        public decimal LatestInvested { get; set; }
        public decimal LatestCurrentValue { get; set; }
        public decimal LatestProfitLoss { get; set; }
        public decimal LatestReturnPercent { get; set; }
        public bool IsLatestProfit { get; set; }
        public bool HasCompleteNavHistory { get; set; }
        public int PointCount { get; set; }
        public List<PortfolioHistoryPointDto> Points { get; set; } = new();
    }

    public class PortfolioHistoryPointDto
    {
        public string Date { get; set; } = string.Empty;
        public decimal Invested { get; set; }
        public decimal CurrentValue { get; set; }
        public decimal ProfitLoss { get; set; }
        public decimal ReturnPercent { get; set; }
    }
}
