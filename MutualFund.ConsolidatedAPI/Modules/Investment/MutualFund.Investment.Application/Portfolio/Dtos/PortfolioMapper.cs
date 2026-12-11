using MutualFund.Investment.Domain.Entities;

namespace MutualFund.Investment.Application.Portfolio.Dtos
{
    public static class PortfolioMapper
    {
        public static HoldingDto ToHoldingDto(
            Holding holding,
            PortfolioSnapshot? snapshot = null,
            string? resolvedFundName = null)
        {
            return new HoldingDto
            {
                Id = holding.Id,
                OrderId = holding.OrderId,
                OrderNumber = holding.Order?.OrderNumber ?? string.Empty,

                InvestorUserId = holding.InvestorUserId,
                InvestorName = holding.InvestorName,

                SchemeCode = holding.SchemeCode,
                SchemeName = holding.SchemeName,
                FundName = !string.IsNullOrWhiteSpace(resolvedFundName)
                    ? resolvedFundName.Trim()
                    : holding.FundName,
                FolioNumber = holding.FolioNumber,

                PurchaseDate = holding.PurchaseDate,
                PurchaseYear = holding.PurchaseDate.Year,
                PurchaseNAV = holding.PurchaseNAV,
                InvestedAmount = holding.InvestedAmount,
                Units = holding.Units,

                CurrentNAV = snapshot?.CurrentNAV ?? 0,
                CurrentValue = snapshot?.CurrentValue ?? 0,
                ProfitLoss = snapshot?.ProfitLoss ?? 0,
                ProfitLossPercent = snapshot?.ProfitLossPercent ?? 0,
                IsProfit = snapshot?.ProfitLoss >= 0,
                LastUpdatedDate = snapshot?.SnapshotDate,
                IsActive = holding.IsActive
            };
        }

        public static PortfolioRowDto ToRowDto(
            Holding holding,
            PortfolioSnapshot? snapshot,
            string? resolvedFundName = null)
        {
            var currentNAV = snapshot?.CurrentNAV ?? 0;
            var totalAmount = snapshot?.CurrentValue ?? 0;
            var profitLoss = snapshot?.ProfitLoss ?? 0;
            var percentage = snapshot?.ProfitLossPercent ?? 0;

            return new PortfolioRowDto
            {
                SchemeCode = holding.SchemeCode,
                SchemeName = holding.SchemeName,
                FundName = !string.IsNullOrWhiteSpace(resolvedFundName)
                    ? resolvedFundName.Trim()
                    : holding.FundName,
                FolioNumber = holding.FolioNumber,

                PurchaseDate = holding.PurchaseDate,
                PurchaseDateText = holding.PurchaseDate
                    .ToString("dd MMM yyyy"),
                Year = holding.PurchaseDate.Year,

                InvestedAmount = holding.InvestedAmount,
                PurchaseNAV = holding.PurchaseNAV,
                Units = holding.Units,

                CurrentNAV = currentNAV,
                TotalAmount = totalAmount,
                ProfitLoss = profitLoss,
                Percentage = percentage,
                IsProfit = profitLoss >= 0,

                SnapshotDate = snapshot?.SnapshotDate
            };
        }

        /// <summary>
        /// Calculates CurrentValue, ProfitLoss, and ProfitLossPercent for a holding.
        /// Clamps P&amp;L to 0 (CurrentValue = InvestedAmount) when CurrentNAV matches PurchaseNAV,
        /// avoiding day-zero rounding drift from 3-decimal registrar/CAS unit rounding.
        /// </summary>
        public static (decimal CurrentValue, decimal ProfitLoss, decimal ProfitLossPercent) CalculateValuation(
            decimal units,
            decimal currentNav,
            decimal purchaseNav,
            decimal investedAmount)
        {
            if (purchaseNav > 0m && Math.Abs(currentNav - purchaseNav) < 0.0001m)
            {
                return (Math.Round(investedAmount, 2), 0m, 0m);
            }

            var currentValue = Math.Round(units * currentNav, 2, MidpointRounding.AwayFromZero);
            var profitLoss = Math.Round(currentValue - investedAmount, 2, MidpointRounding.AwayFromZero);
            var profitLossPercent = investedAmount > 0m
                ? Math.Round((profitLoss / investedAmount) * 100m, 4)
                : 0m;

            return (currentValue, profitLoss, profitLossPercent);
        }

        /// <summary>
        /// Represents a single holding input for folio-grouped valuation.
        /// </summary>
        public readonly record struct ValuationItem(
            string? InvestorUserId,
            string? SchemeCode,
            string? FolioNumber,
            decimal Units,
            decimal PurchaseNav,
            decimal InvestedAmount,
            decimal CurrentNav,
            decimal FallbackCurrentValue);

        /// <summary>
        /// Normalizes folio numbers across CAMS ("19962481115 / 0") and DB ("19962481115").
        /// </summary>
        public static string NormalizeFolio(string? folio)
        {
            if (string.IsNullOrWhiteSpace(folio)) return string.Empty;
            var compact = System.Text.RegularExpressions.Regex.Replace(folio.Trim(), @"\s+", string.Empty);
            if (compact.EndsWith("/0", StringComparison.Ordinal))
                compact = compact[..^2];
            return compact;
        }

        /// <summary>
        /// Computes aggregate Current Value by summing units at the folio level (per investor,
        /// scheme, folio, and snapshot NAV) and multiplying by CurrentNAV once per folio before
        /// rounding to 2 decimal places — matching CAMS/registrar Market Value statements without
        /// per-transaction rounding drift. Unchanged day-0 or missing-NAV holdings keep InvestedAmount.
        /// </summary>
        public static decimal CalculateAggregateCurrentValue(IEnumerable<ValuationItem> items)
        {
            decimal total = 0m;
            var movedBuckets = new Dictionary<(string Investor, string Scheme, string Folio, decimal Nav), decimal>();

            foreach (var item in items)
            {
                if (item.CurrentNav <= 0m)
                {
                    var fallback = item.FallbackCurrentValue > 0m ? item.FallbackCurrentValue : item.InvestedAmount;
                    total += Math.Round(fallback, 2, MidpointRounding.AwayFromZero);
                    continue;
                }

                // Preserve day-zero P&L = 0 when NAV has not moved since purchase.
                if (item.PurchaseNav > 0m && Math.Abs(item.CurrentNav - item.PurchaseNav) < 0.0001m)
                {
                    total += Math.Round(item.InvestedAmount, 2, MidpointRounding.AwayFromZero);
                    continue;
                }

                var key = (
                    (item.InvestorUserId ?? string.Empty).Trim().ToUpperInvariant(),
                    (item.SchemeCode ?? string.Empty).Trim().ToUpperInvariant(),
                    NormalizeFolio(item.FolioNumber).ToUpperInvariant(),
                    item.CurrentNav);

                movedBuckets[key] = movedBuckets.GetValueOrDefault(key) + item.Units;
            }

            foreach (var kv in movedBuckets)
            {
                total += Math.Round(kv.Value * kv.Key.Nav, 2, MidpointRounding.AwayFromZero);
            }

            return Math.Round(total, 2, MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// Resolves the canonical AMC/fund house name for a scheme, preferring the latest
        /// non-empty official AMFI name from DetailedSchemes and falling back to the stored name.
        /// </summary>
        public static string ResolveFundName(
            string? fallbackFundName,
            IReadOnlyDictionary<string, string>? officialFundNames,
            string? schemeCode)
        {
            if (!string.IsNullOrWhiteSpace(schemeCode) &&
                officialFundNames != null &&
                officialFundNames.TryGetValue(schemeCode.Trim(), out var official) &&
                !string.IsNullOrWhiteSpace(official))
            {
                return official.Trim();
            }

            return fallbackFundName?.Trim() ?? string.Empty;
        }
    }
}