namespace MutualFund.Investment.Application.Portfolio.Helpers
{
    /// <summary>
    /// Unified mutual-fund scheme classification used across Portfolio Analytics
    /// and Portfolio Asset Split views so categories never drift between pages.
    /// </summary>
    public static class SchemeAssetClassifier
    {
        public static (string DetailCategory, string GroupCategory) Classify(string? schemeName)
        {
            var s = (schemeName ?? string.Empty).ToLowerInvariant();

            if (s.Contains("elss") || s.Contains("tax saver"))
                return ("Tax Saver - ELSS (80C)", "Tax Saver - ELSS (80C)");

            if (s.Contains("gold") && s.Contains("silver"))
                return ("Commodities - Gold & Silver", "Commodities & Precious Metals");
            if (s.Contains("gold") && s.Contains("etf"))
                return ("Commodities - Gold ETF", "Commodities & Precious Metals");
            if (s.Contains("gold") || s.Contains("silver") || s.Contains("commodit"))
                return ("Commodities - Gold", "Commodities & Precious Metals");

            if (s.Contains("hybrid") || s.Contains("balance") || s.Contains("arbitrage")
                || s.Contains("equity savings") || s.Contains("multi asset"))
                return ("Hybrid", "Hybrid");

            if (s.Contains("debt") || s.Contains("bond") || s.Contains("liquid") || s.Contains("gilt")
                || s.Contains("money market") || s.Contains("treasury") || s.Contains("overnight")
                || s.Contains("floater") || s.Contains("duration") || s.Contains("credit risk")
                || s.Contains("income") || (s.Contains("psu") && !s.Contains("equity")))
            {
                return (s.Contains("psu") ? "Debt - Banking & PSU" : "Debt & Fixed Income", "Debt & Fixed Income");
            }

            if (s.Contains("midcap") || s.Contains("mid cap"))
                return ("Equity - Mid Cap", "Equity (Mid Cap & Multi Cap)");
            if (s.Contains("multi cap") || s.Contains("multicap") || s.Contains("flexi cap") || s.Contains("flexicap"))
                return ("Equity - Multi Cap", "Equity (Mid Cap & Multi Cap)");
            if (s.Contains("small cap") || s.Contains("smallcap"))
                return ("Equity - Small Cap", "Equity (Mid Cap & Multi Cap)");
            if (s.Contains("large cap") || s.Contains("largecap"))
                return ("Equity - Large Cap", "Equity (Mid Cap & Multi Cap)");

            return ("Equity", "Equity (Mid Cap & Multi Cap)");
        }

        public static string ResolveAssetClass(string? schemeName)
        {
            var (_, groupCategory) = Classify(schemeName);
            return groupCategory switch
            {
                "Commodities & Precious Metals" => "Commodities",
                "Debt & Fixed Income" => "Debt",
                "Hybrid" => "Hybrid",
                _ => "Equity"
            };
        }

        public static string ResolveShortSubCategory(string? schemeName)
        {
            var (detail, _) = Classify(schemeName);
            return detail switch
            {
                "Tax Saver - ELSS (80C)" => "ELSS (80C)",
                "Commodities - Gold & Silver" => "Gold & Silver",
                "Commodities - Gold ETF" => "Gold ETF",
                "Commodities - Gold" => "Gold",
                "Debt - Banking & PSU" => "Banking & PSU",
                "Debt & Fixed Income" => "Fixed Income",
                "Equity - Mid Cap" => "Mid Cap",
                "Equity - Multi Cap" => "Multi Cap",
                "Equity - Small Cap" => "Small Cap",
                "Equity - Large Cap" => "Large Cap",
                _ => detail
            };
        }

        public static string GetAssetClassColor(string assetClass) => assetClass switch
        {
            "Equity" => "#45A2E5",
            "Debt" => "#9BB55B",
            "Commodities" => "#F3C614",
            "Hybrid" => "#7C69EF",
            _ => "#5C6EA8"
        };

        public readonly record struct MarketCapWeights(decimal Large, decimal Mid, decimal Small);

        // Normalized equity-sleeve market-cap exposures from published fund portfolio disclosures,
        // with SEBI mandate category fallbacks for any newly added schemes.
        private static readonly Dictionary<string, MarketCapWeights> KnownSchemeMarketCapWeights =
            new(StringComparer.OrdinalIgnoreCase)
            {
                // Invesco India Mid Cap Fund (~15.05% Large / ~66.57% Mid / ~18.38% Small of equity sleeve)
                ["105503"] = new MarketCapWeights(0.1505m, 0.6657m, 0.1838m),
                // Motilal Oswal Midcap Fund (~24.50% Large / ~72.40% Mid / ~3.10% Small of equity sleeve)
                ["127039"] = new MarketCapWeights(0.2450m, 0.7240m, 0.0310m),
                // Nippon India Multi Cap Fund (~45.45% Large / ~29.30% Mid / ~25.25% Small of equity sleeve)
                ["101161"] = new MarketCapWeights(0.4545m, 0.2930m, 0.2525m),
                // Canara Robeco ELSS Tax Saver (~76.46% Large / ~16.10% Mid / ~7.44% Small of equity sleeve)
                ["111722"] = new MarketCapWeights(0.7646m, 0.1610m, 0.0744m),
                // Motilal Oswal ELSS Tax Saver (~10.10% Large / ~34.34% Mid / ~55.56% Small of equity sleeve)
                ["133385"] = new MarketCapWeights(0.1010m, 0.3434m, 0.5556m)
            };

        public static MarketCapWeights ResolveMarketCapWeights(string? schemeCode, string? schemeName)
        {
            if (!string.IsNullOrWhiteSpace(schemeCode)
                && KnownSchemeMarketCapWeights.TryGetValue(schemeCode.Trim(), out var exact))
            {
                return exact;
            }

            var s = (schemeName ?? string.Empty).ToLowerInvariant();

            if (s.Contains("large & mid") || s.Contains("large and mid") || s.Contains("largemidcap"))
                return new MarketCapWeights(0.45m, 0.42m, 0.13m);
            if (s.Contains("large cap") || s.Contains("largecap") || s.Contains("nifty 50") || s.Contains("nifty 100") || s.Contains("sensex"))
                return new MarketCapWeights(0.85m, 0.12m, 0.03m);
            if (s.Contains("midcap") || s.Contains("mid cap"))
                return new MarketCapWeights(0.18m, 0.69m, 0.13m);
            if (s.Contains("smallcap") || s.Contains("small cap"))
                return new MarketCapWeights(0.06m, 0.20m, 0.74m);
            if (s.Contains("multi cap") || s.Contains("multicap"))
                return new MarketCapWeights(0.42m, 0.30m, 0.28m);

            // Flexi Cap, ELSS, Focused, Value, Contra, Sectoral/Thematic default profile
            return new MarketCapWeights(0.62m, 0.24m, 0.14m);
        }

        public static string GetMarketCapColor(string marketCap) => marketCap switch
        {
            "Large Cap" => "#9BB55B",
            "Mid Cap" => "#F3C614",
            "Small Cap" => "#EF921A",
            _ => "#5C6EA8"
        };

        /// <summary>
        /// Largest-remainder rounding to 0.01% so displayed allocation percentages sum cleanly to 100.00%.
        /// </summary>
        public static void AllocateRoundedPercentages<T>(
            List<T> items,
            Func<T, decimal> selector,
            Action<T, decimal> assign)
        {
            if (items.Count == 0) return;
            var total = items.Sum(selector);
            if (total <= 0m)
            {
                foreach (var item in items) assign(item, 0m);
                return;
            }

            const int targetBp = 10000;
            var floors = new int[items.Count];
            var remainders = new decimal[items.Count];
            int used = 0;

            for (int i = 0; i < items.Count; i++)
            {
                decimal exact = (selector(items[i]) / total) * targetBp;
                int floorBp = (int)Math.Floor(exact);
                floors[i] = floorBp;
                remainders[i] = exact - floorBp;
                used += floorBp;
            }

            int remaining = targetBp - used;
            if (remaining > 0)
            {
                foreach (var idx in Enumerable.Range(0, items.Count)
                    .OrderByDescending(i => remainders[i])
                    .ThenByDescending(i => selector(items[i]))
                    .Take(remaining))
                {
                    floors[idx]++;
                }
            }

            for (int i = 0; i < items.Count; i++)
            {
                assign(items[i], floors[i] / 100m);
            }
        }
    }
}
