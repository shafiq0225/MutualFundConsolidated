using System.Globalization;
using MutualFund.Scheme.Application.DTOs;
using MutualFund.Scheme.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace MutualFund.Scheme.Application.UseCases.Queries
{
    public class GetHolidayStatusQuery
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly ILogger<GetHolidayStatusQuery> _logger;

        public GetHolidayStatusQuery(IUnitOfWork unitOfWork,
            ILogger<GetHolidayStatusQuery> logger)
        {
            _unitOfWork = unitOfWork;
            _logger = logger;
        }

        public async Task<HolidayStatusDto> ExecuteAsync()
        {
            var todayIst = GetIstToday();

            for (int daysBack = 0; daysBack <= 7; daysBack++)
            {
                var dateToCheck = todayIst.AddDays(-daysBack);

                if (dateToCheck.DayOfWeek == DayOfWeek.Saturday ||
                    dateToCheck.DayOfWeek == DayOfWeek.Sunday)
                    continue;

                var holiday = await _unitOfWork.MarketHolidays
                    .GetByDateAsync(dateToCheck);

                if (holiday is not null)
                {
                    var formattedDate = holiday.HolidayDate.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);
                    var message = daysBack == 0
                        ? $"Today ({formattedDate}) is a market holiday. You are viewing previous trading day records."
                        : daysBack == 1
                            ? $"Yesterday ({formattedDate}) was a market holiday. You are viewing previous trading day records."
                            : $"{holiday.HolidayDate.ToString("dddd", CultureInfo.InvariantCulture)}, {formattedDate} was a market holiday. You are viewing previous trading day records.";

                    _logger.LogInformation(
                        "Holiday detected for {Date} — daysBack={DaysBack}",
                        dateToCheck.ToString("yyyy-MM-dd"), daysBack);

                    return new HolidayStatusDto
                    {
                        IsHoliday = true,
                        HolidayDate = holiday.HolidayDate,
                        Message = message
                    };
                }

                // Stop once we hit the most recent prior trading day (don't skip past trading days)
                if (daysBack >= 1)
                    break;
            }

            return new HolidayStatusDto
            {
                IsHoliday = false,
                Message = "Today is a trading day. Showing latest NAV data."
            };
        }

        private static DateTime GetIstToday()
        {
            try
            {
                return TimeZoneInfo.ConvertTime(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("India Standard Time")).Date;
            }
            catch
            {
                return TimeZoneInfo.ConvertTime(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata")).Date;
            }
        }
    }
}