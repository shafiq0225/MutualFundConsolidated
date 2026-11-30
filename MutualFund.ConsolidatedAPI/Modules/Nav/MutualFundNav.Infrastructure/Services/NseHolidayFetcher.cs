using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MutualFundNav.Domain.Entities;
using MutualFundNav.Domain.Interfaces;
using MySqlConnector;

namespace MutualFundNav.Infrastructure.Services
{
    public class NseHolidayFetcher : INseHolidayFetcher
    {
        private readonly HttpClient _httpClient;
        private readonly IMemoryCache _cache;
        private readonly IConfiguration _configuration;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<NseHolidayFetcher> _logger;
        private const string CacheKey = "NSE_HOLIDAYS_ALL";

        public NseHolidayFetcher(
            HttpClient httpClient,
            IMemoryCache cache,
            IConfiguration configuration,
            IServiceScopeFactory scopeFactory,
            ILogger<NseHolidayFetcher> logger)
        {
            _httpClient    = httpClient;
            _cache         = cache;
            _configuration = configuration;
            _scopeFactory  = scopeFactory;
            _logger        = logger;
        }

        public async Task<List<DateTime>> FetchHolidaysForYearAsync(int year)
        {
            var all = await FetchAllHolidaysAsync();
            return all.Where(h => h.Year == year).ToList();
        }

        public async Task<HashSet<DateTime>> FetchAllHolidaysAsync()
        {
            if (_cache.TryGetValue(CacheKey, out HashSet<DateTime>? cached) && cached is not null && cached.Count > 0)
            {
                _logger.LogDebug("Returning {Count} holidays from cache", cached.Count);
                return cached;
            }

            try
            {
                var apiUrl = _configuration["AppSettings:NseHolidayApiUrl"]
                             ?? "https://www.nseindia.com/api/holiday-master?type=trading";

                // Best-effort homepage warm-up so NSE Akamai session cookies are populated
                try
                {
                    using var warmUp = await _httpClient.GetAsync("https://www.nseindia.com/");
                }
                catch
                {
                    // Ignore warm-up errors and attempt the API endpoint directly
                }

                _logger.LogInformation("Fetching holidays from NSE API");
                var response = await _httpClient.GetAsync(apiUrl);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);

                var parsed = ParseHolidays(doc.RootElement);
                if (parsed.Count > 0)
                {
                    await PersistHolidaysToDatabaseAsync(parsed);
                    var dateSet = parsed.Select(x => x.Date).ToHashSet();
                    _cache.Set(CacheKey, dateSet, TimeSpan.FromHours(24));
                    _logger.LogInformation("Fetched and persisted {Count} market holidays from NSE", dateSet.Count);
                    return dateSet;
                }

                _logger.LogWarning("NSE returned 0 holidays — falling back to database");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch NSE holidays — falling back to database");
            }

            var dbHolidays = await LoadHolidaysFromDatabaseAsync();
            // Short 1-hour cache on fallback so we don't hammer NSE on every call
            _cache.Set(CacheKey, dbHolidays, TimeSpan.FromHours(1));
            return dbHolidays;
        }

        public async Task RefreshHolidaysAsync()
        {
            _cache.Remove(CacheKey);
            await FetchAllHolidaysAsync();
        }

        private static List<(DateTime Date, string Description)> ParseHolidays(JsonElement root)
        {
            var result = new Dictionary<DateTime, string>();

            // Prefer MF (Mutual Fund) segment; fall back to CM (Capital Market) if MF is missing/empty
            if (!TryExtractSegment(root, "MF", result) || result.Count == 0)
            {
                TryExtractSegment(root, "CM", result);
            }

            return result.Select(kv => (kv.Key, kv.Value)).ToList();
        }

        private static bool TryExtractSegment(
            JsonElement root,
            string segmentKey,
            Dictionary<DateTime, string> target)
        {
            if (!root.TryGetProperty(segmentKey, out var segElement) || segElement.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var item in segElement.EnumerateArray())
            {
                if (!item.TryGetProperty("tradingDate", out var dateProp)) continue;
                var dateStr = dateProp.GetString();
                if (string.IsNullOrWhiteSpace(dateStr) ||
                    !DateTime.TryParseExact(dateStr.Trim(), "dd-MMM-yyyy",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                {
                    continue;
                }

                var desc = item.TryGetProperty("description", out var descProp)
                    ? (descProp.GetString()?.Trim() ?? "Market Holiday")
                    : "Market Holiday";

                if (!target.ContainsKey(dt.Date))
                {
                    target[dt.Date] = string.IsNullOrEmpty(desc) ? "Market Holiday" : desc;
                }
            }

            return true;
        }

        private async Task PersistHolidaysToDatabaseAsync(List<(DateTime Date, string Description)> holidays)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

                var years = holidays.Select(h => h.Date.Year).Distinct().ToList();
                var existingDates = new HashSet<DateTime>();
                foreach (var yr in years)
                {
                    var existing = await uow.MarketHolidays.GetHolidaysForYearAsync(yr);
                    foreach (var e in existing)
                        existingDates.Add(e.HolidayDate.Date);
                }

                var added = 0;
                foreach (var (date, desc) in holidays)
                {
                    if (existingDates.Contains(date.Date)) continue;
                    await uow.MarketHolidays.AddAsync(new MarketHoliday
                    {
                        HolidayDate = date.Date,
                        Description = desc,
                        Source = "NSE"
                    });
                    added++;
                }

                if (added > 0)
                    await uow.CompleteAsync();

                // Also sync to Scheme module's schemeapimarketholidays table (used by /api/holiday-status
                // even when Kafka:Enabled is false).
                var connStr = _configuration.GetConnectionString("DefaultConnection");
                if (!string.IsNullOrWhiteSpace(connStr))
                {
                    using var conn = new MySqlConnection(connStr);
                    await conn.OpenAsync();

                    var existingSchemeDates = (await conn.QueryAsync<DateTime>(
                        "SELECT HolidayDate FROM schemeapimarketholidays")).Select(d => d.Date).ToHashSet();

                    foreach (var (date, _) in holidays)
                    {
                        if (existingSchemeDates.Contains(date.Date)) continue;
                        await conn.ExecuteAsync(
                            @"INSERT INTO schemeapimarketholidays (HolidayDate, Source, ReceivedAt)
                              VALUES (@HolidayDate, 'NSE', @ReceivedAt)",
                            new { HolidayDate = date.Date, ReceivedAt = DateTime.UtcNow });
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to persist NSE holidays to database");
            }
        }

        private async Task<HashSet<DateTime>> LoadHolidaysFromDatabaseAsync()
        {
            try
            {
                var connStr = _configuration.GetConnectionString("DefaultConnection");
                if (string.IsNullOrWhiteSpace(connStr))
                    return new HashSet<DateTime>();

                using var conn = new MySqlConnection(connStr);
                await conn.OpenAsync();
                var rows = await conn.QueryAsync<DateTime>("SELECT HolidayDate FROM marketholidays");
                var set = rows.Select(d => d.Date).ToHashSet();
                _logger.LogInformation("Loaded {Count} market holidays from database fallback", set.Count);
                return set;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load market holidays from database fallback");
                return new HashSet<DateTime>();
            }
        }
    }
}
