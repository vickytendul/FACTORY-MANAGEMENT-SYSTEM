using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace FactoryManagementSystem.Services.Alerts
{
    /// Sends one WhatsApp template message, through Meta's Cloud API.
    ///
    /// WHY A TEMPLATE AND NOT A MESSAGE
    ///
    /// WhatsApp does not let a business write to somebody who has not
    /// written to it first. The one exception is a template: wording
    /// submitted to Meta in advance, approved by them, and sent with
    /// the changing parts filled in. Every alert this service sends is
    /// business-initiated at two minutes past the hour, so a template
    /// is not one option among several - it is the only way the message
    /// arrives at all.
    ///
    /// That has a consequence worth knowing before changing anything
    /// here: the WORDING lives at Meta, not in this file. Changing what
    /// the alert says means editing the template in the WhatsApp
    /// Manager and waiting for it to be approved again. What this code
    /// controls is which template and what goes in its blanks.
    ///
    /// There is no group here, because there is no group to have. The
    /// Cloud API writes to one number at a time; posting to a WhatsApp
    /// group is not something the official API does at all, by anyone,
    /// and the libraries that claim to are driving a logged-in session
    /// against Meta's terms. So a list of numbers it is, and a line
    /// that stops sends one message per number on it.
    ///
    /// OFF UNLESS CONFIGURED
    ///
    /// Nothing is sent unless a token, a sender id and at least one
    /// recipient are all set. That is what lets this ship before the
    /// Meta account exists: the watcher still runs, still works out
    /// which lines stopped, and still writes them down - it simply has
    /// nowhere to send them yet, and says so once in the log.
    public sealed class WhatsAppSender
    {
        private readonly IConfiguration _configuration;
        private readonly ILogger<WhatsAppSender> _log;

        private static readonly HttpClient Http = new()
        {
            Timeout = TimeSpan.FromSeconds(20),
        };

        public WhatsAppSender(
            IConfiguration configuration, ILogger<WhatsAppSender> log)
        {
            _configuration = configuration;
            _log = log;
        }

        /// What happened to one alert's worth of sending.
        ///
        /// [Delivered] is true when at least one recipient's message was
        /// accepted. Not all of them: a wrong number in a list of four
        /// should not make an alert that three managers received look
        /// like one nobody did.
        public readonly record struct Result(bool Delivered, string Note);

        private string Setting(string key) =>
            (_configuration[$"WhatsApp:{key}"] ?? string.Empty).Trim();

        /// The numbers to write to, country code and all.
        ///
        /// One setting holding a comma-separated list rather than a
        /// configuration array, because on Render these are environment
        /// variables and an array there means WhatsApp__To__0,
        /// WhatsApp__To__1, renumbered by hand every time somebody
        /// leaves.
        private IReadOnlyList<string> Recipients() =>
            Setting("To")
                .Split(',', StringSplitOptions.RemoveEmptyEntries
                          | StringSplitOptions.TrimEntries)
                .Select(Normalise)
                .Where(n => n.Length >= 8)
                .Distinct()
                .ToList();

        /// Meta wants digits only - country code first, no plus, no
        /// spaces, no dashes. A number typed any of the usual ways
        /// becomes the same number here.
        private static string Normalise(string number) =>
            new(number.Where(char.IsDigit).ToArray());

        public bool Configured =>
            Setting("Token").Length > 0
            && Setting("PhoneNumberId").Length > 0
            && Recipients().Count > 0;

        /// What is set up, for somebody trying to find out why no
        /// message arrived.
        ///
        /// The token is reported as a yes or a no and never as itself.
        /// It is the one credential here that can write to the
        /// factory's customers, and an endpoint that hands it back -
        /// even to an administrator, even over https - is a credential
        /// sitting in a browser history and a proxy log. The numbers
        /// come back masked for the same reason in smaller: enough to
        /// see WHICH numbers are set, not enough to be a list of
        /// managers' mobiles.
        public object Describe() => new
        {
            configured = Configured,
            hasToken = Setting("Token").Length > 0,
            senderId = Setting("PhoneNumberId"),
            recipients = Recipients().Select(Mask).ToArray(),
            template = Setting("Template") is { Length: > 0 } t ? t : "line_stopped",
            language = Setting("Language") is { Length: > 0 } l ? l : "en",
            apiVersion = Setting("ApiVersion") is { Length: > 0 } v ? v : "v26.0",
        };

        /// Sends [parameters] through the configured template, in order:
        /// they fill {{1}}, {{2}}, {{3}} as the template numbers them.
        public async Task<Result> SendAsync(
            IReadOnlyList<string> parameters, CancellationToken stop = default)
        {
            if (!Configured)
                return new Result(false, "WhatsApp is not configured");

            var token = Setting("Token");
            var phoneNumberId = Setting("PhoneNumberId");
            var template = Setting("Template") is { Length: > 0 } t
                ? t : "line_stopped";
            var language = Setting("Language") is { Length: > 0 } l
                ? l : "en";

            // Graph API versions are retired on a schedule - roughly two
            // years - and a call against a retired one is refused
            // outright, which is a feature that works for eighteen
            // months and then stops on a date nobody wrote down.
            //
            // v26.0 is what Meta published in July 2026. Set
            // WhatsApp:ApiVersion on the host rather than trusting this
            // to be updated: the host can be changed in a minute when
            // the retirement notice arrives, and this cannot.
            var version = Setting("ApiVersion") is { Length: > 0 } v
                ? v : "v26.0";

            var sent = 0;
            var refusals = new List<string>();

            foreach (var to in Recipients())
            {
                var body = JsonSerializer.Serialize(new
                {
                    messaging_product = "whatsapp",
                    to,
                    type = "template",
                    template = new
                    {
                        name = template,
                        language = new { code = language },
                        components = new[]
                        {
                            new
                            {
                                type = "body",
                                parameters = parameters
                                    .Select(p => new { type = "text", text = p })
                                    .ToArray(),
                            },
                        },
                    },
                });

                try
                {
                    using var request = new HttpRequestMessage(
                        HttpMethod.Post,
                        $"https://graph.facebook.com/{version}/{phoneNumberId}/messages");
                    request.Headers.Authorization =
                        new AuthenticationHeaderValue("Bearer", token);
                    request.Content = new StringContent(
                        body, Encoding.UTF8, "application/json");

                    using var response = await Http.SendAsync(request, stop);
                    if (response.IsSuccessStatusCode)
                    {
                        sent++;
                        continue;
                    }

                    // Meta explains a refusal in the body, and the
                    // explanation is the whole value of reading it: a
                    // 400 alone does not distinguish an unapproved
                    // template from a number that never opted in.
                    var said = await response.Content.ReadAsStringAsync(stop);
                    refusals.Add($"{Mask(to)}: {(int)response.StatusCode} {Trim(said)}");
                }
                catch (Exception ex)
                {
                    refusals.Add($"{Mask(to)}: {ex.GetType().Name}");
                }
            }

            var note = refusals.Count == 0
                ? $"sent to {sent}"
                : $"sent to {sent}; refused {string.Join("; ", refusals)}";

            if (refusals.Count > 0)
                _log.LogWarning("WhatsApp alert partly refused. {Note}", note);

            return new Result(sent > 0, note);
        }

        /// A number with its middle taken out, for logs and for the
        /// alert table. Enough to tell two recipients apart; not enough
        /// to be a list of managers' mobile numbers sitting in a log
        /// file somebody can read.
        private static string Mask(string number) =>
            number.Length <= 4
                ? new string('*', number.Length)
                : number[..2] + new string('*', number.Length - 4) + number[^2..];

        /// Provider errors can run to kilobytes of nested JSON. The
        /// first line of it is the part that says what was wrong.
        private static string Trim(string said) =>
            said.Length <= 300 ? said : said[..300] + "...";
    }
}
