namespace MutualFund.Investment.Application.Portfolio.Dtos
{
    public class PortfolioSchemeBreakdownResponseDto
    {
        public decimal TotalInvested { get; set; }
        public decimal TotalCurrentValue { get; set; }
        public decimal TotalProfitLoss { get; set; }
        public decimal OverallReturnPercent { get; set; }
        public int TotalSchemes { get; set; }
        public List<SchemeBreakdownItemDto> Schemes { get; set; } = new();
    }

    public class SchemeBreakdownItemDto
    {
        public string SchemeCode { get; set; } = string.Empty;
        public string SchemeName { get; set; } = string.Empty;
        public string FundName { get; set; } = string.Empty;
        public string AssetClass { get; set; } = string.Empty;
        public string SubCategory { get; set; } = string.Empty;
        public string Color { get; set; } = string.Empty;
        public int LotCount { get; set; }
        public decimal Units { get; set; }
        public decimal InvestedAmount { get; set; }
        public decimal CurrentValue { get; set; }
        public decimal ProfitLoss { get; set; }
        public decimal ReturnPercent { get; set; }
        public decimal PortfolioWeightPercent { get; set; }
        public decimal LatestNav { get; set; }
        public DateTime FirstPurchaseDate { get; set; }
    }

    public class PortfolioSchemeComparisonResponseDto
    {
        public List<string> Dates { get; set; } = new();
        public List<SchemeComparisonSeriesDto> Series { get; set; } = new();
    }

    public class SchemeComparisonSeriesDto
    {
        public string SchemeCode { get; set; } = string.Empty;
        public string SchemeName { get; set; } = string.Empty;
        public string AssetClass { get; set; } = string.Empty;
        public string Color { get; set; } = string.Empty;
        public decimal LatestInvested { get; set; }
        public decimal LatestCurrentValue { get; set; }
        public decimal LatestProfitLoss { get; set; }
        public decimal LatestReturnPercent { get; set; }
        public List<decimal?> ReturnPercents { get; set; } = new();
        public List<decimal?> CurrentValues { get; set; } = new();
        public List<decimal?> InvestedAmounts { get; set; } = new();
    }
}
