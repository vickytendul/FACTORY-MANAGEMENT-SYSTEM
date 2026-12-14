using FactoryManagementSystem.Services.Alerts;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    /// Proving the line-stopped alert works, without waiting for a line
    /// to stop.
    ///
    /// Everything about that alert is correct and invisible until the
    /// first real one arrives. The setup behind it is a Meta business
    /// account, an approved template, a system user's token and three
    /// environment variables, any one of which can be wrong in a way
    /// that shows up as nothing happening - and the next genuine chance
    /// to find out is the next time a line actually stops, which might
    /// be tomorrow and might be a fortnight.
    ///
    /// So: one endpoint that says what is configured, and one that
    /// sends a message now.
    [ApiController]
    [Route("api/[controller]")]
    [Authorize(Roles = "Admin")]
    public class AlertsController : ControllerBase
    {
        private readonly WhatsAppSender? _whatsApp;
        private readonly ILogger<AlertsController> _log;

        public AlertsController(
            ILogger<AlertsController> log,
            WhatsAppSender? whatsApp = null)
        {
            _log = log;
            _whatsApp = whatsApp;
        }

        /// What is set up. Never the token itself - see Describe().
        [HttpGet("whatsapp")]
        public IActionResult Status()
        {
            if (_whatsApp == null)
                return Ok(new { configured = false, reason = "Supabase is not configured" });

            return Ok(_whatsApp.Describe());
        }

        /// Sends one message now, through the approved template, to
        /// everybody on the list.
        ///
        /// To EVERYBODY rather than to one, because the thing most
        /// likely to be wrong is a number: a list of four where the
        /// third has a digit missing fails for that manager and no
        /// other, and a test that writes to the first name on the list
        /// is a test that cannot find it.
        ///
        /// The wording cannot be changed from here - it lives at Meta,
        /// approved - so the test says "Line TEST has stopped", which
        /// is the one value of {{1}} that nobody will mistake for a
        /// line being down. Pass your own if you want to see exactly
        /// what a real one looks like.
        [HttpPost("whatsapp/test")]
        public async Task<IActionResult> Test(
            [FromQuery] string? line,
            [FromQuery] string? hour,
            [FromQuery] string? total,
            CancellationToken stop)
        {
            // Not configured and refused by Meta both answer 200 with
            // sent = false, rather than 400.
            //
            // The request succeeded; the SENDING did not, and the two
            // are different things. The practical reason is that the
            // whole value of this endpoint is the note - "template name
            // does not exist", "recipient not in allowed list" - and a
            // 400 is an error the caller's HTTP layer is entitled to
            // turn into an exception with the body thrown away, which
            // is exactly the sentence somebody needed to read.
            if (_whatsApp == null)
                return Ok(new { sent = false, note = "Supabase is not configured" });

            if (!_whatsApp.Configured)
                return Ok(new
                {
                    sent = false,
                    note = "WhatsApp is not configured - set WhatsApp__Token, "
                         + "WhatsApp__PhoneNumberId and WhatsApp__To",
                    settings = _whatsApp.Describe(),
                });

            var parameters = new[]
            {
                Blank(line) ? "TEST" : line!.Trim(),
                Blank(hour) ? "10:00 - 11:00" : hour!.Trim(),
                Blank(total) ? "0" : total!.Trim(),
            };

            // Worth a log line of its own. A message that reaches a
            // manager's phone and is not about a line that stopped
            // should be traceable to somebody having pressed this.
            _log.LogInformation(
                "Test WhatsApp alert requested by {User}.",
                User.Identity?.Name ?? "an administrator");

            var result = await _whatsApp.SendAsync(parameters, stop);

            return Ok(new
            {
                sent = result.Delivered,
                note = result.Note,
                parameters,
                settings = _whatsApp.Describe(),
            });
        }

        private static bool Blank(string? value) =>
            string.IsNullOrWhiteSpace(value);
    }
}
