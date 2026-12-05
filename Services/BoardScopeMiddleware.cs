using System.Security.Claims;

namespace FactoryManagementSystem.Services
{
    /// Holds a line display to the three things it reads.
    ///
    /// A board has no account and nobody signs it in, so its token is
    /// handed out to whoever asks with the right key - see
    /// AuthController.Board. That is only safe while the token opens
    /// almost nothing, and this is what makes that true: a request
    /// carrying the Board role is let through for a GET of the three
    /// endpoints the screen draws from, and refused for everything
    /// else, whatever any controller would otherwise have allowed.
    ///
    /// Written as an allow-list rather than a deny-list deliberately. A
    /// deny-list is wrong the first time somebody adds a controller and
    /// does not think of this file; an allow-list is wrong the first
    /// time the board needs something new, which is a broken screen
    /// rather than an open door.
    ///
    /// It sits after UseAuthentication, so there is a user to look at,
    /// and before UseAuthorization, so a refusal here is final.
    public sealed class BoardScopeMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<BoardScopeMiddleware> _log;

        public BoardScopeMiddleware(
            RequestDelegate next, ILogger<BoardScopeMiddleware> log)
        {
            _next = next;
            _log = log;
        }

        /// What the Line Display screen reads, and nothing else.
        ///
        /// Matched as a prefix on the path, so the query string - which
        /// carries the line and the date - does not have to be listed.
        private static readonly string[] Allowed =
        [
            "/api/hourlyproduction",
            "/api/linesummary",
            "/api/linestrengthreport/allocated-lines",
        ];

        public async Task InvokeAsync(HttpContext context)
        {
            if (context.User?.IsInRole(JwtTokenService.BoardRole) != true)
            {
                await _next(context);
                return;
            }

            var path = context.Request.Path.Value?.ToLowerInvariant() ?? string.Empty;
            var isRead = HttpMethods.IsGet(context.Request.Method)
                || HttpMethods.IsHead(context.Request.Method);

            if (isRead && Allowed.Any(p => path.StartsWith(p, StringComparison.Ordinal)))
            {
                await _next(context);
                return;
            }

            _log.LogWarning(
                "Board token refused for {Method} {Path}.",
                context.Request.Method, path);

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                Success = false,
                Message = "A line display may only read the board's own figures.",
            });
        }
    }
}
