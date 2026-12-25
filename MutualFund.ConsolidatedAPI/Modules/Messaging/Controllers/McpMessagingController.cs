using Microsoft.AspNetCore.Mvc;
using MutualFund.ConsolidatedAPI.Modules.Logs;
using MutualFund.ConsolidatedAPI.Modules.Messaging.Tools;

namespace MutualFund.ConsolidatedAPI.Modules.Messaging.Controllers
{
    [ApiController]
    [Route("api/mcp/digest")]
    public class McpMessagingController : ControllerBase
    {
        private readonly MessagingMcpTools _mcpTools;
        private readonly IAppLogQueue? _logQueue;

        public McpMessagingController(
            MessagingMcpTools mcpTools,
            IAppLogQueue? logQueue = null)
        {
            _mcpTools = mcpTools;
            _logQueue = logQueue;
        }

        [HttpGet("preview")]
        public async Task<IActionResult> PreviewDailyDigest()
        {
            var messageText = await _mcpTools.GenerateSchemeWiseDailyDigestAsync();
            return Ok(new
            {
                service = "messaging-mcp",
                timestamp = DateTime.UtcNow,
                formattedMessage = messageText
            });
        }

        [HttpPost("send")]
        public async Task<IActionResult> SendDailyDigest([FromQuery] string channel = "telegram")
        {
            if (channel.ToLower() == "telegram")
            {
                var success = await _mcpTools.SendDailyDigestToTelegramAsync();
                _logQueue.RecordControllerActivity(
                    HttpContext,
                    "DIGEST_SENT",
                    "System",
                    null,
                    null,
                    $"Daily portfolio digest send via Telegram: {(success ? "Succeeded" : "Failed")}",
                    success);
                return Ok(new
                {
                    status = success ? "SUCCESS" : "FAILED",
                    channel = "telegram",
                    deliveredAt = DateTime.UtcNow
                });
            }
            else if (channel.ToLower() == "whatsapp")
            {
                var success = await _mcpTools.SendDailyDigestToWhatsAppAsync();
                _logQueue.RecordControllerActivity(
                    HttpContext,
                    "DIGEST_SENT",
                    "System",
                    null,
                    null,
                    $"Daily portfolio digest send via WhatsApp: {(success ? "Succeeded" : "Failed")}",
                    success);
                return Ok(new
                {
                    status = success ? "SUCCESS" : "FAILED",
                    channel = "whatsapp",
                    deliveredAt = DateTime.UtcNow
                });
            }

            return BadRequest(new { status = "FAILED", message = $"Channel '{channel}' is not supported. Use 'telegram' or 'whatsapp'." });
        }
    }
}
