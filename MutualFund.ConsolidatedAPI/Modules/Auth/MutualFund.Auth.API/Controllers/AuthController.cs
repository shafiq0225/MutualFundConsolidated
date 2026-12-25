using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using MutualFund.Auth.Application.DTOs.Auth;
using MutualFund.Auth.Application.UseCases.Commands;
using MutualFund.ConsolidatedAPI.Modules.Logs;

namespace MutualFund.Auth.API.Controllers
{
    [ApiController]
    [Route("api/auth")]
    public class AuthController : ControllerBase
    {
        private readonly RegisterCommand _registerCommand;
        private readonly LoginCommand _loginCommand;
        private readonly RefreshTokenCommand _refreshCommand;
        private readonly LogoutCommand _logoutCommand;
        private readonly ChangePasswordCommand _changePasswordCommand;
        private readonly IAppLogQueue? _logQueue;

        public AuthController(
            RegisterCommand registerCommand,
            LoginCommand loginCommand,
            RefreshTokenCommand refreshCommand,
            LogoutCommand logoutCommand,
            ChangePasswordCommand changePasswordCommand,
            IAppLogQueue? logQueue = null)
        {
            _registerCommand = registerCommand;
            _loginCommand = loginCommand;
            _refreshCommand = refreshCommand;
            _logoutCommand = logoutCommand;
            _changePasswordCommand = changePasswordCommand;
            _logQueue = logQueue;
        }

        /// <summary>
        /// Register a new user. Account is pending until Admin approves.
        /// </summary>
        [HttpPost("register")]
        [AllowAnonymous]
        public async Task<IActionResult> Register([FromBody] RegisterDto dto)
        {
            var result = await _registerCommand.ExecuteAsync(dto);
            _logQueue?.EnqueueActivity(new ActivityAuditLogEntry
            {
                ActionType = "USER_REGISTERED",
                Category = "Auth",
                TargetUserName = $"{dto.FirstName} {dto.LastName}".Trim(),
                Summary = $"New account registered: {dto.FirstName} {dto.LastName} ({dto.Email})",
                IpAddress = GetIpAddress(),
                IsSuccess = true
            });
            HttpContext.Items["LogActivityRecorded"] = true;
            return Ok(result);
        }

        /// <summary>
        /// Login with email and password.
        /// Returns JWT access token + refresh token.
        /// </summary>
        [HttpPost("login")]
        [AllowAnonymous]
        public async Task<IActionResult> Login([FromBody] LoginDto dto)
        {
            var ipAddress = GetIpAddress();
            var result = await _loginCommand.ExecuteAsync(dto, ipAddress);
            RecordTokenLoginAudit(result.AccessToken, dto.Email, "LOGIN", ipAddress);
            return Ok(result);
        }

        /// <summary>
        /// 1-Click Demo Login endpoint for recruiters and public visitors.
        /// Returns JWT access token marked with isDemo claim in Read-Only mode.
        /// </summary>
        [HttpPost("demo-login")]
        [AllowAnonymous]
        public async Task<IActionResult> DemoLogin()
        {
            var ipAddress = GetIpAddress();
            var dto = new LoginDto
            {
                Email = "demo@amfinav.com",
                Password = "DemoUser@2026!"
            };
            var result = await _loginCommand.ExecuteAsync(dto, ipAddress);
            RecordTokenLoginAudit(result.AccessToken, dto.Email, "DEMO_LOGIN", ipAddress);
            return Ok(result);
        }

        /// <summary>
        /// Refresh an expired access token using a valid refresh token.
        /// </summary>
        [HttpPost("refresh")]
        [AllowAnonymous]
        public async Task<IActionResult> Refresh([FromBody] RefreshTokenDto dto)
        {
            var ipAddress = GetIpAddress();
            var result = await _refreshCommand.ExecuteAsync(
                dto.RefreshToken, ipAddress);
            return Ok(result);
        }

        /// <summary>
        /// Logout — revokes the refresh token.
        /// </summary>
        [HttpPost("logout")]
        [Authorize]
        public async Task<IActionResult> Logout([FromBody] RefreshTokenDto dto)
        {
            var userId = User.FindFirstValue("sub") ?? string.Empty;

            await _logoutCommand.ExecuteAsync(userId, dto.RefreshToken);
            _logQueue.RecordControllerActivity(HttpContext, "LOGOUT", "Auth", userId, null, "Signed out");
            return Ok(new { message = "Logged out successfully." });
        }

        /// <summary>
        /// Change password for the currently authenticated user.
        /// </summary>
        [HttpPost("change-password")]
        [Authorize]
        public async Task<IActionResult> ChangePassword(
            [FromBody] ChangePasswordDto dto)
        {
            var userId = User.FindFirstValue("sub") ?? string.Empty;

            await _changePasswordCommand.ExecuteAsync(userId, dto);
            _logQueue.RecordControllerActivity(HttpContext, "PASSWORD_CHANGED", "Auth", userId, null, "Updated account password");
            return Ok(new { message = "Password changed successfully." });
        }

        private void RecordTokenLoginAudit(string accessToken, string email, string actionType, string ipAddress)
        {
            try
            {
                var jwt = new JwtSecurityTokenHandler().ReadJwtToken(accessToken);
                var uid = jwt.Claims.FirstOrDefault(c => c.Type == "sub")?.Value;
                var first = jwt.Claims.FirstOrDefault(c => c.Type == "firstName")?.Value;
                var last = jwt.Claims.FirstOrDefault(c => c.Type == "lastName")?.Value;
                var name = $"{first} {last}".Trim();
                if (string.IsNullOrEmpty(name)) name = email;

                HttpContext.Items["LogActorUserId"] = uid;
                HttpContext.Items["LogActorName"] = name;
                HttpContext.Items["LogTargetUserId"] = uid;
                HttpContext.Items["LogActivityRecorded"] = true;

                _logQueue?.EnqueueActivity(new ActivityAuditLogEntry
                {
                    ActionType = actionType,
                    Category = "Auth",
                    ActorUserId = uid,
                    ActorName = name,
                    TargetUserId = uid,
                    TargetUserName = name,
                    Summary = $"{name} signed in ({email})",
                    IpAddress = ipAddress,
                    IsSuccess = true
                });
            }
            catch
            {
                // Never block login if audit parsing fails
            }
        }

        private string GetIpAddress() =>
            Request.Headers.TryGetValue("X-Forwarded-For", out var ip)
                ? ip.ToString()
                : HttpContext.Connection.RemoteIpAddress?.ToString()
                    ?? "unknown";
    }
}