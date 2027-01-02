using MutualFund.Scheme.Application.DTOs;
using MutualFund.Scheme.Domain.Entities;
using MutualFund.Scheme.Domain.Exceptions;
using MutualFund.Scheme.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace MutualFund.Scheme.Application.UseCases.Commands
{
    public class UpdateSchemeEnrollmentCommand
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly ILogger<UpdateSchemeEnrollmentCommand> _logger;
        private readonly ISchemeNavSyncService? _navSyncService;

        public UpdateSchemeEnrollmentCommand(
            IUnitOfWork unitOfWork,
            ILogger<UpdateSchemeEnrollmentCommand> logger,
            ISchemeNavSyncService? navSyncService = null)
        {
            _unitOfWork = unitOfWork;
            _logger = logger;
            _navSyncService = navSyncService;
        }

        public async Task<SchemeEnrollmentDto> ExecuteAsync(
            string schemeCode, UpdateSchemeEnrollmentDto dto, CancellationToken ct = default)
        {
            var existing = await _unitOfWork.SchemeEnrollments
                .GetBySchemeCodeAsync(schemeCode);

            if (existing is null)
                throw new NotFoundException("SchemeEnrollment", schemeCode);

            existing.SchemeName = dto.SchemeName.Trim();
            if (!string.IsNullOrWhiteSpace(dto.FundName))
                existing.FundName = dto.FundName.Trim();
            existing.IsApproved = dto.IsApproved;
            existing.UpdatedAt = DateTime.UtcNow;

            await _unitOfWork.SchemeEnrollments.UpdateAsync(schemeCode, existing);
            await _unitOfWork.DetailedSchemes.UpdateApprovalBySchemeCodeAsync(schemeCode, dto.IsApproved);
            await _unitOfWork.CompleteAsync();

            _logger.LogInformation(
                "SchemeEnrollment updated — SchemeCode={Code} IsApproved={Approved}",
                schemeCode, dto.IsApproved);

            _navSyncService?.InvalidateSchemeCaches(schemeCode);
            if (existing.IsApproved && _navSyncService != null)
            {
                await _navSyncService.SyncApprovedSchemeAsync(schemeCode, ct);
                var refreshed = await _unitOfWork.SchemeEnrollments.GetBySchemeCodeAsync(schemeCode);
                if (refreshed != null)
                    existing = refreshed;
            }

            return MapToDto(existing);
        }

        private static SchemeEnrollmentDto MapToDto(SchemeEnrollment e) => new()
        {
            Id = e.Id,
            SchemeCode = e.SchemeCode,
            SchemeName = e.SchemeName,
            FundName = e.FundName,
            IsApproved = e.IsApproved,
            CreatedAt = e.CreatedAt,
            UpdatedAt = e.UpdatedAt
        };
    }
}