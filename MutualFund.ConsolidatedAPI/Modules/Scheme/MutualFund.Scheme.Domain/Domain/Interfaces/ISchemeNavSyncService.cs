namespace MutualFund.Scheme.Domain.Interfaces
{
    /// <summary>
    /// Synchronizes latest and historical NAV data for approved enrolled schemes
    /// and invalidates NAV comparison and scheme detail caches.
    /// </summary>
    public interface ISchemeNavSyncService
    {
        Task SyncApprovedSchemeAsync(string schemeCode, CancellationToken ct = default);
        void InvalidateSchemeCaches(string schemeCode);
    }
}
