namespace MutualFund.Investment.Application.Analytics.Dtos
{
    /// <summary>
    /// Response for GET /api/analytics/xirr — money-weighted (XIRR)
    /// returns for the portfolio, per scheme, and per investor.
    /// </summary>
    public class XirrResponseDto
    {
        public XirrSummaryDto Portfolio { get; set; } = new();
        public List<XirrSchemeRowDto> Schemes { get; set; } = new();
        public List<XirrInvestorRowDto> Investors { get; set; } = new();
    }

    public class XirrSummaryDto
    {
        public decimal TotalInvested { get; set; }
        public decimal CurrentValue { get; set; }
        public decimal? XirrPercent { get; set; }
        public decimal SimpleReturnPercent { get; set; }
        public int OrderCount { get; set; }
        public int CashFlowCount { get; set; }
        public DateTime ValuationDate { get; set; }
        public bool HasData { get; set; }
        /// <summary>Monthly cumulative-invested points for the cash-flow chart.</summary>
        public List<XirrTimelinePointDto> Timeline { get; set; } = new();
    }

    public class XirrTimelinePointDto
    {
        /// <summary>Month label, e.g. "Jan 2023".</summary>
        public string Label { get; set; } = string.Empty;
        public decimal CumulativeInvested { get; set; }
        public int OrderCount { get; set; }
    }

    public class XirrSchemeRowDto
    {
        public string SchemeCode { get; set; } = string.Empty;
        public string SchemeName { get; set; } = string.Empty;
        public decimal Invested { get; set; }
        public decimal CurrentValue { get; set; }
        public decimal? XirrPercent { get; set; }
        public decimal SimpleReturnPercent { get; set; }
        public int OrderCount { get; set; }
    }

    public class XirrInvestorRowDto
    {
        public string InvestorUserId { get; set; } = string.Empty;
        public string InvestorName { get; set; } = string.Empty;
        public decimal Invested { get; set; }
        public decimal CurrentValue { get; set; }
        public decimal? XirrPercent { get; set; }
        public decimal SimpleReturnPercent { get; set; }
    }
}
