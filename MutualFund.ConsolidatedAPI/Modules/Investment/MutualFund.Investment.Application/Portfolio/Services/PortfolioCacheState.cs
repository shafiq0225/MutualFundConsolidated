namespace MutualFund.Investment.Application.Portfolio.Services
{
    /// <summary>
    /// Thread-safe cache generation tokens for portfolio read queries and NAV history caches.
    /// Any write affecting holdings, snapshots, or active orders increments PortfolioVersion
    /// so cached responses are bypassed immediately without scanning/evicting individual keys.
    /// </summary>
    public sealed class PortfolioCacheState
    {
        private long _portfolioVersion = 1;
        private long _navVersion = 1;

        public long PortfolioVersion => Interlocked.Read(ref _portfolioVersion);
        public long NavVersion => Interlocked.Read(ref _navVersion);

        public void InvalidatePortfolio() => Interlocked.Increment(ref _portfolioVersion);

        public void InvalidateAll()
        {
            Interlocked.Increment(ref _portfolioVersion);
            Interlocked.Increment(ref _navVersion);
        }
    }
}
