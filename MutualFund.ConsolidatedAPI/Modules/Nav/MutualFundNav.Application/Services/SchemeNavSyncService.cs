using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MutualFund.Scheme.Domain.Entities;
using MutualFund.Scheme.Domain.Helpers;
using MutualFund.Scheme.Domain.Interfaces;
using MutualFundNav.Application.UseCases.Commands;

namespace MutualFundNav.Application.Services
{
    public sealed class SchemeNavSyncService : ISchemeNavSyncService
    {
        private const string DailyComparisonCacheKey = "navcomparison_daily";
        private static string SchemeDetailCacheKey(string code) => $"scheme_detail_{code}";

        private readonly IServiceProvider _serviceProvider;
        private readonly BackfillHistoricalNavCommand _backfillCommand;
        private readonly IMemoryCache? _cache;
        private readonly IConfiguration? _configuration;
        private readonly ILogger<SchemeNavSyncService> _logger;

        public SchemeNavSyncService(
            IServiceProvider serviceProvider,
            BackfillHistoricalNavCommand backfillCommand,
            ILogger<SchemeNavSyncService> logger,
            IMemoryCache? cache = null,
            IConfiguration? configuration = null)
        {
            _serviceProvider = serviceProvider;
            _backfillCommand = backfillCommand;
            _logger = logger;
            _cache = cache;
            _configuration = configuration;
        }

        public void InvalidateSchemeCaches(string schemeCode)
        {
            _cache?.Remove(DailyComparisonCacheKey);
            if (!string.IsNullOrWhiteSpace(schemeCode))
            {
                _cache?.Remove(SchemeDetailCacheKey(schemeCode.Trim()));
            }
        }

        public async Task SyncApprovedSchemeAsync(string schemeCode, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(schemeCode))
                return;

            var trimmedCode = schemeCode.Trim();
            if (_configuration?.GetValue<bool>("Database:ReadOnlyMode") == true)
            {
                _logger.LogInformation("Skipping NAV sync for {SchemeCode} in ReadOnlyMode.", trimmedCode);
                return;
            }

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var navUow = scope.ServiceProvider.GetService<MutualFundNav.Domain.Interfaces.IUnitOfWork>();
                if (navUow != null)
                {
                    // Sync up to the latest 2 stored NAV files so daily comparison has an accurate prior trading day
                    // immediately even before external historical backfill finishes.
                    var recentDates = (await navUow.NavFiles.GetAllDatesAsync()).Take(2).ToList();
                    foreach (var navDate in recentDates)
                    {
                        var navFile = await navUow.NavFiles.GetByDateAsync(navDate);
                        if (navFile != null && !string.IsNullOrWhiteSpace(navFile.FileContent))
                        {
                            await SyncNavFileContentAsync(
                                navFile.NavDate,
                                navFile.FileContent,
                                trimmedCode,
                                ct);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Latest NAV file sync failed for newly approved scheme {SchemeCode}; continuing with historical backfill.",
                    trimmedCode);
            }

            try
            {
                var backfillResult = await _backfillCommand.ExecuteAsync(ct, trimmedCode);
                if (!backfillResult.IsSuccess)
                {
                    _logger.LogWarning(
                        "Historical backfill returned failure for scheme {SchemeCode}: {Error}",
                        trimmedCode,
                        backfillResult.ErrorMessage);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Historical backfill threw while syncing scheme {SchemeCode}.",
                    trimmedCode);
            }
            finally
            {
                InvalidateSchemeCaches(trimmedCode);
            }
        }

        public async Task SyncNavFileContentAsync(
            DateTime targetDate,
            string fileContent,
            string? onlySchemeCode = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(fileContent))
                return;

            using var scope = _serviceProvider.CreateScope();
            var schemeUow = scope.ServiceProvider.GetService<IUnitOfWork>();
            if (schemeUow == null)
            {
                _logger.LogWarning("Scheme IUnitOfWork is not available. Skipping NAV file sync.");
                return;
            }

            var approvedSchemes = (await schemeUow.SchemeEnrollments.GetApprovedSchemesAsync()).ToList();
            if (!string.IsNullOrWhiteSpace(onlySchemeCode))
            {
                approvedSchemes = approvedSchemes
                    .Where(s => string.Equals(s.SchemeCode, onlySchemeCode.Trim(), StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var approvedCodes = approvedSchemes
                .Select(s => s.SchemeCode)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (approvedCodes.Count == 0)
            {
                _logger.LogInformation("No approved schemes matched for NAV file sync.");
                return;
            }

            var parsedRows = AmfiNavFileParser.ParseForSchemes(fileContent, targetDate, approvedCodes);
            if (parsedRows.Count == 0)
            {
                _logger.LogInformation("No AMFI records matched approved schemes in NAV file.");
                return;
            }

            var approvalByCode = approvedSchemes
                .GroupBy(s => s.SchemeCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().IsApproved, StringComparer.OrdinalIgnoreCase);

            var toInsert = new List<DetailedScheme>();
            var fundNamesByScheme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var seenKeys = new HashSet<(string SchemeCode, DateTime NavDate)>();
            var receivedAt = DateTime.Now;

            foreach (var row in parsedRows)
            {
                ct.ThrowIfCancellationRequested();

                if (!string.IsNullOrWhiteSpace(row.FundName))
                    fundNamesByScheme[row.SchemeCode] = row.FundName;

                var dedupKey = (row.SchemeCode.ToUpperInvariant(), row.NavDate.Date);
                if (!seenKeys.Add(dedupKey))
                    continue;

                if (await schemeUow.DetailedSchemes.ExistsBySchemeCodeAndDateAsync(row.SchemeCode, row.NavDate))
                    continue;

                toInsert.Add(new DetailedScheme
                {
                    FundCode = row.FundCode,
                    FundName = row.FundName,
                    SchemeCode = row.SchemeCode,
                    SchemeName = row.SchemeName,
                    IsApproved = approvalByCode.TryGetValue(row.SchemeCode, out var approved) && approved,
                    Nav = row.Nav,
                    NavDate = row.NavDate,
                    ReceivedAt = receivedAt
                });
            }

            var enrollmentUpdates = await ApplyEnrollmentFundNamesAsync(schemeUow, approvedSchemes, fundNamesByScheme);

            if (toInsert.Count > 0 || enrollmentUpdates > 0)
            {
                if (toInsert.Count > 0)
                {
                    await schemeUow.DetailedSchemes.AddRangeAsync(toInsert);
                }

                await schemeUow.CompleteAsync();
                if (toInsert.Count > 0)
                    _logger.LogInformation("Directly inserted {Count} records into DetailedSchemes.", toInsert.Count);
                if (enrollmentUpdates > 0)
                    _logger.LogInformation("Backfilled FundName for {Count} scheme enrollment row(s).", enrollmentUpdates);
            }
            else
            {
                _logger.LogInformation("No new detailed schemes to insert.");
            }

            _cache?.Remove(DailyComparisonCacheKey);
            foreach (var code in approvedCodes)
            {
                _cache?.Remove(SchemeDetailCacheKey(code));
            }
            _logger.LogInformation("Invalidated 'navcomparison_daily' cache after NAV sync.");
        }

        private static async Task<int> ApplyEnrollmentFundNamesAsync(
            IUnitOfWork schemeUow,
            List<SchemeEnrollment> approvedSchemes,
            Dictionary<string, string> fundNamesByScheme)
        {
            if (fundNamesByScheme.Count == 0)
                return 0;

            var updatedCount = 0;
            foreach (var enrollment in approvedSchemes)
            {
                if (!fundNamesByScheme.TryGetValue(enrollment.SchemeCode, out var amfiFundName)
                    || string.IsNullOrWhiteSpace(amfiFundName)
                    || string.Equals(enrollment.FundName, amfiFundName, StringComparison.Ordinal))
                {
                    continue;
                }

                await schemeUow.SchemeEnrollments.UpdateAsync(enrollment.SchemeCode, new SchemeEnrollment
                {
                    SchemeCode = enrollment.SchemeCode,
                    SchemeName = enrollment.SchemeName,
                    FundName = amfiFundName,
                    IsApproved = enrollment.IsApproved,
                    UpdatedAt = DateTime.UtcNow
                });
                updatedCount++;
            }

            return updatedCount;
        }
    }
}
