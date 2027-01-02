using System.Text.Json;

namespace FactoryManagementSystem.Services
{
    /// Turns away builds of the app older than the floor is meant to be
    /// running.
    ///
    /// ── why a header and not a login field ──────────────────────────
    ///
    /// The app never told the server what it was. pubspec has said
    /// 1.0.0+1 since the first build and nothing was ever sent, so there
    /// is no version to compare against: the rule has to be "a build
    /// that does not say is old", and every build already installed on
    /// the floor says nothing. That is what makes this work at all, and
    /// it is also why the header goes on EVERY request rather than on
    /// the login - a device that signed in a fortnight ago is still
    /// signed in, and waiting for its token to run out would leave it
    /// running for thirty days.
    ///
    /// ── why it turns into a clean screen, not an error ──────────────
    ///
    /// 401, deliberately, and not 426 or 403. The builds this turns away
    /// cannot be changed, so the only behaviour available is the one
    /// they already have - and ApiService._checkUnauthorized signs the
    /// app out on a 401 and sends it back to the login page, "instead of
    /// showing a confusing API error" in its own words. The login page
    /// then asks, is refused here too, and prints whatever is in the
    /// body's message field, because that is what it does with any
    /// non-200. So an old build lands on its own login screen showing a
    /// sentence written here. Nothing on the device had to know.
    ///
    /// ── off unless somebody turns it on ─────────────────────────────
    ///
    /// App:MinVersion is 0 by default and 0 means off. It is read on
    /// every request rather than captured once, so Render's environment
    /// is the switch and changing it back costs a restart rather than a
    /// deploy. That matters more here than anywhere else in this
    /// application: set too early, this stops every device that has not
    /// been given the new APK yet, which is the factory.
    public sealed class AppVersionGate
    {
        private readonly RequestDelegate _next;
        private readonly IConfiguration _config;
        private readonly ILogger<AppVersionGate> _log;

        public AppVersionGate(
            RequestDelegate next,
            IConfiguration config,
            ILogger<AppVersionGate> log)
        {
            _next = next;
            _config = config;
            _log = log;
        }

        public const string Header = "X-App-Version";

        /// What the floor is told. Plain, and about what to do rather
        /// than about what went wrong: the person reading it is standing
        /// at a tablet, not looking at a log.
        private const string DefaultMessage =
            "This app is out of date. Please install the new version - ask the office.";

        /// The migration endpoints are run by hand from a browser, which
        /// sends no header and never will. Everything else under /api is
        /// the app talking to itself.
        ///
        /// An allow-list of exemptions rather than of gated paths, for
        /// the reason BoardScopeMiddleware gives for doing the opposite:
        /// there, forgetting a path leaves a door open; here, forgetting
        /// one stops a screen, which is noticed the same morning.
        ///
        /// It was noticed the same morning. The two proxies below are
        /// the only calls the app makes with its own http client instead
        /// of ApiService, and each was written before this gate existed
        /// with a plain Content-Type header and nothing else; the gate
        /// turned both away and Layout Allocation could not fetch its
        /// lines. The app now sends the header on both - but an APK
        /// already on the floor does not, and the floor is not going to
        /// stop while it is handed a new one.
        ///
        /// TEMPORARY, and the only reason it is safe: both are
        /// [AllowAnonymous] and were callable by anything before this
        /// gate was written, so exempting them opens nothing new, and an
        /// old build still cannot log in - /api/auth is gated, it sends
        /// no header, and without a session there is no screen for these
        /// two to feed. Take them out once the new APK is on every
        /// device.
        private static readonly string[] Exempt =
        [
            "/api/supabasemigration",
            "/api/companyapiproxy",
            "/api/employeeapiproxy",
        ];

        public async Task InvokeAsync(HttpContext context)
        {
            var min = _config.GetValue<int>("App:MinVersion");
            if (min <= 0)
            {
                await _next(context);
                return;
            }

            var path = context.Request.Path.Value ?? string.Empty;
            if (!path.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
                || Exempt.Any(e => path.StartsWith(e, StringComparison.OrdinalIgnoreCase)))
            {
                await _next(context);
                return;
            }

            // A build that does not say is old. So is one that says
            // something that is not a number.
            var sent = context.Request.Headers[Header].ToString();
            var version = int.TryParse(sent, out var v) ? v : 0;
            if (version >= min)
            {
                await _next(context);
                return;
            }

            _log.LogInformation(
                "Turned away app version {Sent} on {Path}; minimum is {Min}.",
                string.IsNullOrWhiteSpace(sent) ? "(none)" : sent, path, min);

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                // Read by the login page, which prints it as it stands.
                message = _config.GetValue<string>("App:UpdateMessage")
                    is { Length: > 0 } custom ? custom : DefaultMessage,
                // Not "sessionEnded", so ApiService takes the ordinary
                // path: sign out, go back to the login page, and let the
                // sentence above be said there rather than in a toast
                // over whatever screen happened to be open.
                reason = "updateRequired",
            }));
        }
    }
}
