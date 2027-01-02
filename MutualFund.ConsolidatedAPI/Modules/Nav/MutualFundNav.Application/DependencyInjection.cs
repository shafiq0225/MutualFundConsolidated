using Microsoft.Extensions.DependencyInjection;
using MutualFund.Scheme.Domain.Interfaces;
using MutualFundNav.Application.Services;
using MutualFundNav.Application.UseCases.Commands;

namespace MutualFundNav.Application
{
    public static class DependencyInjection
    {
        public static IServiceCollection AddApplication(this IServiceCollection services)
        {
            services.AddScoped<DownloadAndStoreNavCommand>();
            services.AddScoped<UpsertNavCommand>();
            services.AddScoped<BackfillHistoricalNavCommand>();
            services.AddScoped<SchemeNavSyncService>();
            services.AddScoped<ISchemeNavSyncService>(sp => sp.GetRequiredService<SchemeNavSyncService>());
            return services;
        }
    }
}