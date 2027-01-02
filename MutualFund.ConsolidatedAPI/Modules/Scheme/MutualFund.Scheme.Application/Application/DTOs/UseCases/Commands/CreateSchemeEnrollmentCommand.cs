using Microsoft.Extensions.Logging;
using MutualFund.Scheme.Application.DTOs;
using MutualFund.Scheme.Domain.Entities;
using MutualFund.Scheme.Domain.Exceptions;
using MutualFund.Scheme.Domain.Interfaces;

namespace MutualFund.Scheme.Application.UseCases.Commands
{
    public class CreateSchemeEnrollmentCommand
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly ILogger<CreateSchemeEnrollmentCommand> _logger;
        private readonly ISchemeNavSyncService? _navSyncService;

        public CreateSchemeEnrollmentCommand(
            IUnitOfWork unitOfWork,
            ILogger<CreateSchemeEnrollmentCommand> logger,
            ISchemeNavSyncService? navSyncService = null)
        {
            _unitOfWork = unitOfWork;
            _logger = logger;
            _navSyncService = navSyncService;
        }

        public async Task<SchemeEnrollmentDto> ExecuteAsync(CreateSchemeEnrollmentDto dto, CancellationToken ct = default)
        {
            if (await _unitOfWork.SchemeEnrollments.ExistsBySchemeCodeAsync(dto.SchemeCode))
                throw new DuplicateException("SchemeEnrollment", dto.SchemeCode);

            var entity = new SchemeEnrollment
            {
                SchemeCode = dto.SchemeCode.Trim(),
                SchemeName = dto.SchemeName.Trim(),
                FundName = dto.FundName?.Trim() ?? string.Empty,
                IsApproved = dto.IsApproved,
                CreatedAt = DateTime.UtcNow
            };

            await _unitOfWork.SchemeEnrollments.AddAsync(entity);
            await _unitOfWork.CompleteAsync();

            _logger.LogInformation(
                "SchemeEnrollment created — SchemeCode={Code} IsApproved={Approved}",
                entity.SchemeCode, entity.IsApproved);

            _navSyncService?.InvalidateSchemeCaches(entity.SchemeCode);
            if (entity.IsApproved && _navSyncService != null)
            {
                await _navSyncService.SyncApprovedSchemeAsync(entity.SchemeCode, ct);
                var refreshed = await _unitOfWork.SchemeEnrollments.GetBySchemeCodeAsync(entity.SchemeCode);
                if (refreshed != null)
                    entity = refreshed;
            }

            return MapToDto(entity);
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