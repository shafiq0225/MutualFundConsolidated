using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using MutualFund.Auth.Application.DTOs.Family;
using MutualFund.Auth.Application.UseCases.Commands;
using MutualFund.Auth.Application.UseCases.Queries;
using MutualFund.ConsolidatedAPI.Modules.Logs;

namespace MutualFund.Auth.API.Controllers
{
    [ApiController]
    [Route("api/family")]
    // Admin always passes; an Employee passes if granted family.manage
    // (see PermissionController — assignment itself stays Admin-only).
    [Authorize(Policy = "CanManageFamily")]
    public class FamilyController : ControllerBase
    {
        private readonly GetFamilyGroupsQuery _query;
        private readonly CreateFamilyGroupCommand _createCommand;
        private readonly AddFamilyMemberCommand _addMemberCommand;
        private readonly RemoveFamilyMemberCommand _removeMemberCommand;
        private readonly IAppLogQueue? _logQueue;

        public FamilyController(
            GetFamilyGroupsQuery query,
            CreateFamilyGroupCommand createCommand,
            AddFamilyMemberCommand addMemberCommand,
            RemoveFamilyMemberCommand removeMemberCommand,
            IAppLogQueue? logQueue = null)
        {
            _query = query;
            _createCommand = createCommand;
            _addMemberCommand = addMemberCommand;
            _removeMemberCommand = removeMemberCommand;
            _logQueue = logQueue;
        }

        /// <summary>
        /// Get all family groups. Admin only.
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            var groups = await _query.GetAllAsync();
            return Ok(groups);
        }

        /// <summary>
        /// Get a specific family group by ID.
        /// </summary>
        [HttpGet("{groupId:int}")]
        public async Task<IActionResult> GetById(int groupId)
        {
            var group = await _query.GetByIdAsync(groupId);
            return Ok(group);
        }

        /// <summary>
        /// Create a new family group with a Head of Family. Admin only.
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> Create(
            [FromBody] CreateFamilyGroupDto dto)
        {
            var adminId = GetCurrentUserId();
            var result = await _createCommand.ExecuteAsync(dto, adminId);
            _logQueue.RecordControllerActivity(HttpContext, "FAMILY_CREATED", "Admin", dto.HeadUserId, result.HeadUserName, $"Created family group '{result.GroupName}'");
            return CreatedAtAction(
                nameof(GetById),
                new { groupId = result.Id },
                result);
        }

        /// <summary>
        /// Add a member to a family group, with their relationship to
        /// the Head (e.g. Spouse, Son, Daughter). Admin only.
        /// </summary>
        [HttpPost("{groupId:int}/members")]
        public async Task<IActionResult> AddMember(
            int groupId, [FromBody] AddFamilyMemberDto dto)
        {
            var adminId = GetCurrentUserId();
            var result = await _addMemberCommand.ExecuteAsync(
                groupId, dto, adminId);
            var addedMemberName = result.AllMembers
                .FirstOrDefault(m => string.Equals(m.UserId, dto.UserId, StringComparison.OrdinalIgnoreCase))?.FullName;
            _logQueue.RecordControllerActivity(
                HttpContext,
                "FAMILY_MEMBER_ADDED",
                "Admin",
                dto.UserId,
                addedMemberName,
                $"Added {addedMemberName ?? dto.UserId} to family group #{groupId} ({result.GroupName}) as {dto.RelationshipType}");
            return Ok(result);
        }

        /// <summary>
        /// Remove a member from a family group. Admin only.
        /// </summary>
        [HttpDelete("{groupId:int}/members/{userId}")]
        public async Task<IActionResult> RemoveMember(
            int groupId, string userId)
        {
            var adminId = GetCurrentUserId();
            await _removeMemberCommand.ExecuteAsync(
                groupId, userId, adminId);

            _logQueue.RecordControllerActivity(HttpContext, "FAMILY_MEMBER_REMOVED", "Admin", userId, null, $"Removed member from family group #{groupId}");

            return Ok(new
            {
                message = $"User '{userId}' removed from " +
                          $"family group '{groupId}' successfully."
            });
        }

        private string GetCurrentUserId() =>
            User.FindFirstValue("sub") ?? string.Empty;
    }
}