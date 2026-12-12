namespace MutualFund.Investment.Application.Analytics
{
    /// <summary>
    /// XIRR (Extended Internal Rate of Return) — money-weighted annualized
    /// return that accounts for the timing of each cash flow.
    ///
    /// Solves  NPV(r) = Σ amountᵢ / (1+r)^((dateᵢ − date₀)/365) = 0
    /// for r > −1 using bisection. For conventional flows (investments
    /// first, redemption/valuation last) NPV is monotonically decreasing
    /// in r, so a unique root exists whenever the terminal value differs
    /// from total invested.
    /// </summary>
    public static class XirrCalculator
    {
        /// <summary>
        /// Returns the annualized XIRR as a decimal fraction (0.142 = 14.2%),
        /// or null when the rate cannot be computed.
        /// </summary>
        /// <param name="flows">Dated cash flows — negative = money invested,
        /// positive = money returned/current value.</param>
        public static decimal? Calculate(IEnumerable<(DateTime Date, decimal Amount)> flows)
        {
            var list = flows
                .Where(f => f.Amount != 0m)
                .GroupBy(f => f.Date.Date)
                .Select(g => (Date: g.Key, Amount: g.Sum(x => x.Amount)))
                .OrderBy(f => f.Date)
                .ToList();

            if (list.Count < 2) return null;

            var d0 = list[0].Date;
            var times = list.Select(f => (double)(f.Date - d0).TotalDays / 365.0).ToArray();
            var amounts = list.Select(f => (double)f.Amount).ToArray();

            // NPV as a function of rate r
            double Npv(double r)
            {
                var base_ = 1.0 + r;
                if (base_ <= 0) return double.NaN;
                double sum = 0;
                for (int i = 0; i < amounts.Length; i++)
                    sum += amounts[i] / Math.Pow(base_, times[i]);
                return sum;
            }

            const double lo = -0.9999;   // r → −100% (just above total loss)
            const double hi = 10.0;      // r → +1000% p.a.

            var fLo = Npv(lo);
            var fHi = Npv(hi);

            if (double.IsNaN(fLo) || double.IsNaN(fHi)) return null;

            // Root exists only if the sign flips across the bracket
            if (fLo == 0) return (decimal)lo;
            if (fHi == 0) return (decimal)hi;
            if (Math.Sign(fLo) == Math.Sign(fHi)) return null;

            // Bisection — ~100 iterations gives ~1e-30 precision
            double a = lo, b = hi, fa = fLo;
            for (int i = 0; i < 200; i++)
            {
                var mid = (a + b) / 2.0;
                var fm = Npv(mid);
                if (fm == 0 || Math.Abs(b - a) < 1e-12) { a = mid; break; }
                if (Math.Sign(fm) == Math.Sign(fa)) { a = mid; fa = fm; }
                else b = mid;
            }

            return (decimal)((a + b) / 2.0);
        }
    }
}
