using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services;
using FactoryManagementSystem.Services.Sessions;
using FactoryManagementSystem.Services.Users;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController : ControllerBase
    {
        private readonly IUserRepository _users;
        private readonly JwtTokenService _jwt;
        private readonly EnrolmentService _enrolment;
        private readonly AccessTierService _access;
        private readonly SessionTracker _sessions;
        private readonly ILogger<AuthController> _log;

        public AuthController(
            IUserRepository users,
            JwtTokenService jwt,
            EnrolmentService enrolment,
            AccessTierService access,
            SessionTracker sessions,
            ILogger<AuthController> log)
        {
            _users = users;
            _jwt = jwt;
            _enrolment = enrolment;
            _access = access;
            _sessions = sessions;
            _log = log;
        }

        /// Writes down this login and returns a token naming it.
        ///
        /// The session is what makes "three devices are signed in" and
        /// "sign that one out" answerable at all - before it, the token
        /// left and the server forgot. If the table cannot be written
        /// the person still gets in, with a token that names no
        /// session: being unable to keep a list is not a reason to
        /// refuse somebody who typed the right password.
        private async Task<string> TokenForAsync(AppUser user, string? device, string? platform)
        {
            if (!_sessions.Enabled || _sessions.Repository == null)
                return _jwt.GenerateToken(user);

            var id = Guid.NewGuid();
            try
            {
                await _sessions.Repository.OpenAsync(
                    id, user.Username, user.DisplayName, user.Role,
                    Trim(device, 200), Trim(platform, 60),
                    DateTimeOffset.UtcNow + _jwt.Lifetime);

                // Rare, and this is the rare moment: tidying old rows
                // on a login costs nothing anybody is waiting for.
                _ = Task.Run(async () =>
                {
                    try { await _sessions.Repository.PruneAsync(); }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "Old sessions could not be pruned");
                    }
                });

                return _jwt.GenerateToken(user, id);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Session could not be opened for this login");
                return _jwt.GenerateToken(user);
            }
        }

        private static string? Trim(string? s, int max) =>
            string.IsNullOrWhiteSpace(s)
                ? null
                : s.Trim().Length <= max ? s.Trim() : s.Trim()[..max];

        /// Brings the stored role back in line with where this person
        /// actually works, at every login.
        ///
        /// Roles used to be typed in one at a time and went stale the
        /// moment anybody moved. Reading the floor on the way in means a
        /// move changes what somebody sees the next morning with nobody
        /// editing anything.
        ///
        /// A null tier - payroll unreachable, or a code it does not know
        /// - leaves the stored role exactly as it was. Being unable to
        /// confirm somebody's job is not a reason to take their access
        /// away mid-shift.
        private async Task RefreshRoleAsync(AppUser user)
        {
            var tier = await _access.TierForAsync(user.Username);
            if (tier == null)
            {
                // Said rather than passed over. "Nothing happened" and
                // "payroll could not be reached" look identical from the
                // outside, and the difference is the whole of why a role
                // is wrong.
                _log.LogInformation(
                    "Access tier unknown for {User}; keeping the stored role {Role}",
                    user.Username, user.Role);
                return;
            }

            if (tier == user.Role) return;

            // The session first, the stores second.
            //
            // The menu somebody is shown comes from the token, and the
            // token is built from THIS object a few lines further on.
            // Setting it only after the write meant that a store which
            // refused the update also held the session on the old tier -
            // which is how a line leader went on being shown the
            // supervisors' menu for weeks after payroll had said what
            // her job was, with a caught exception the only trace.
            //
            // Nothing is lost by letting the session have it first: the
            // tier is derived from payroll at every login, so a write
            // that failed today is simply attempted again tomorrow.
            var was = user.Role;
            user.Role = tier;

            try
            {
                await _users.SetRoleAsync(user.Username, tier);
                _log.LogInformation(
                    "Access tier for {User}: {Was} -> {Tier}",
                    user.Username, was, tier);
            }
            catch (Exception ex)
            {
                _log.LogError(ex,
                    "Access tier for {User} is {Tier} but could not be stored; "
                    + "this session has it, the next login will derive it again",
                    user.Username, tier);
            }
        }

        /// A token for a line display, with nobody to sign in.
        ///
        /// The whole point of the board is that it is switched on and
        /// left. Asking it for a username would put a login page on a
        /// factory wall, and somebody would type a real account into a
        /// television that fifty people walk past.
        ///
        /// So it asks for a key instead of a person. The key is in the
        /// app that was installed on the television, which means it is
        /// in the hands of anybody holding that app - and that is
        /// acceptable only because of what the token it buys can do,
        /// which is read three figures for a line and nothing else. See
        /// BoardScopeMiddleware.
        ///
        /// Board:Key is settable, so it can be changed without a code
        /// change; the default is what an untouched build sends.
        [AllowAnonymous]
        [HttpPost("board")]
        public IActionResult Board(
            [FromBody] BoardTokenRequest request,
            [FromServices] IConfiguration configuration)
        {
            var expected = configuration["Board:Key"];
            if (string.IsNullOrWhiteSpace(expected)) expected = DefaultBoardKey;

            if (!string.Equals(request?.Key, expected, StringComparison.Ordinal))
            {
                _log.LogWarning("A board token was asked for with the wrong key.");
                return Unauthorized(new
                {
                    Success = false,
                    Message = "This display is not set up for this factory.",
                });
            }

            return Ok(new { Success = true, Token = _jwt.GenerateBoardToken() });
        }

        /// What an untouched build sends. Not a secret worth the name -
        /// it is compiled into an app that is handed out - and it is
        /// not asked to be one: it keeps a passer-by who finds the URL
        /// from being handed a token, and that is all it is for.
        private const string DefaultBoardKey = "owe-line-display";

        public sealed class BoardTokenRequest
        {
            public string? Key { get; set; }
        }

        [AllowAnonymous]
        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequest request)
        {
            // TEMPORARY diagnostic timing only - stage durations, never any
            // secret (username, password, password hash, or JWT/token) is
            // logged. Remove once the login-delay investigation is closed.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            void LogStage(string stage) =>
                Console.WriteLine($"[AuthTiming] {stage}: T+{sw.ElapsedMilliseconds}ms");

            LogStage("Request received");

            if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
                return BadRequest(new { Success = false, Message = "Employee Code and password are required." });

            LogStage("User lookup started");
            var user = await _users.FindByUsernameAsync(request.Username);
            LogStage("User lookup completed");

            if (user == null)
                return Unauthorized(new { Success = false, Message = "Invalid Employee Code or password." });

            if (!user.IsActive)
                return Unauthorized(new { Success = false, Message = "This account has been deactivated." });

            // The bcrypt work factor is embedded in cleartext at a fixed
            // position in the hash string itself ($2a$XX$...) - it's a
            // public tuning parameter by bcrypt's own design (only the
            // salt/digest portion is sensitive), so parsing and logging it
            // here never exposes anything secret.
            var storedWorkFactor = GetBCryptWorkFactor(user.PasswordHash);
            LogStage($"BCrypt verification started (stored work factor: {storedWorkFactor})");
            var passwordOk = BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash);
            LogStage("BCrypt verification completed");
            if (!passwordOk)
                return Unauthorized(new { Success = false, Message = "Invalid Employee Code or password." });

            // Opportunistic rehash: runs ONLY after the password just
            // submitted has already been cryptographically verified against
            // the EXISTING stored hash above, so this never weakens or
            // bypasses verification of this or any login attempt. If the
            // stored hash's work factor is higher than a modern,
            // OWASP-standard target (12 - still 4096 rounds, the same
            // default used by Rails/Laravel/most production stacks, not a
            // weak setting), the password is re-hashed at the lower target
            // and saved, so every login AFTER this one is fast - without
            // ever resetting, exposing, or weakening protection of the
            // password itself.
            const int targetWorkFactor = 12;
            if (storedWorkFactor > targetWorkFactor)
            {
                // Saving the cheaper hash is housekeeping for next time.
                // If it fails, this login is still a good login.
                try
                {
                    var newHash = BCrypt.Net.BCrypt.HashPassword(request.Password, targetWorkFactor);
                    await _users.SetPasswordHashAsync(user.Username, newHash);
                    LogStage($"Password rehashed (work factor {storedWorkFactor} -> {targetWorkFactor})");
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex,
                        "Password could not be rehashed for {User}; signing in anyway",
                        user.Username);
                }
            }

            // After the password is verified and before the token is
            // made, so the token carries where this person works today
            // rather than where they worked when somebody last typed it
            // in.
            //
            // Wrapped, because this reads payroll and writes the user
            // back, and neither of those is the password. Somebody who
            // typed the right PIN has already proved who they are; a
            // bookkeeping errand that fails afterwards must not turn
            // that into a locked door. The role already on the account
            // stands for this session, and the next login tries again.
            try
            {
                await RefreshRoleAsync(user);
                LogStage("Access tier refreshed");
            }
            catch (Exception ex)
            {
                _log.LogError(ex,
                    "Access tier could not be refreshed for {User}; "
                    + "signing in with the role already on the account",
                    user.Username);
            }

            var token = await TokenForAsync(user, request.Device, request.Platform);
            LogStage("JWT generation completed");

            var result = Ok(new
            {
                Success = true,
                Token = token,
                Username = user.Username,
                DisplayName = user.DisplayName,
                Role = user.Role
            });
            LogStage("Response completed");
            return result;
        }

        // POST: api/Auth/enrol
        //
        // Opening your own account from the payroll roster, so eight
        // hundred people do not have to be entered by hand.
        //
        // Payroll proves you work here and that you are you - by a date
        // of birth or the last four of your mobile, both of which it
        // already holds. The PIN is yours from then on and payroll never
        // sees it. See EnrolmentService for what this is and is not
        // worth.
        //
        // Returns a token on success: somebody who has just proved who
        // they are and chosen a PIN should not be made to type it
        // straight back.
        [AllowAnonymous]
        [HttpPost("enrol")]
        public async Task<IActionResult> Enrol([FromBody] EnrolRequest request)
        {
            try
            {
                var result = await _enrolment.EnrolAsync(
                    request.EmployeeCode, request.Proof, request.Pin);

                if (!result.Ok || result.User == null)
                    return BadRequest(new { Success = false, result.Message });

                var user = result.User;
                return Ok(new
                {
                    Success = true,
                    Token = await TokenForAsync(user, request.Device, request.Platform),
                    Username = user.Username,
                    DisplayName = user.DisplayName,
                    Role = user.Role,
                    Message = result.Message,
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        // POST: api/Auth/reset-pin
        //
        // A PIN forgotten and set again by the person who forgot it,
        // against the same payroll proof enrolment uses. Until this, a
        // forgotten PIN meant finding an Admin, and eight hundred people
        // share three of them.
        //
        // Every device that person was signed in on is signed out. Two
        // reasons, and the second is the important one: a PIN changed on
        // a phone left somewhere should not leave that phone signed in,
        // and if somebody else did this, the real person finds out the
        // moment their own screens ask for a password.
        [AllowAnonymous]
        [HttpPost("reset-pin")]
        public async Task<IActionResult> ResetPin([FromBody] EnrolRequest request)
        {
            try
            {
                var result = await _enrolment.ResetPinAsync(
                    request.EmployeeCode, request.Proof, request.Pin);

                if (!result.Ok || result.User == null)
                    return BadRequest(new { Success = false, result.Message });

                var user = result.User;
                var endedElsewhere = 0;

                if (_sessions.Repository != null)
                {
                    try
                    {
                        var ids = await _sessions.Repository.EndAllForAsync(
                            user.Username, "pin-reset");
                        _sessions.ForgetAll(ids);
                        endedElsewhere = ids.Count;
                    }
                    catch (Exception ex)
                    {
                        // The PIN is already changed and the old one no
                        // longer opens anything. Tokens already issued
                        // outlive this by their own clock, which is the
                        // thing worth logging and not worth refusing a
                        // sign-in over.
                        _log.LogWarning(
                            ex, "Sessions could not be ended after a PIN reset");
                    }
                }

                // Signed in on this device, the way enrolling is: somebody
                // who has just proved who they are and chosen a PIN should
                // not be made to type it straight back.
                return Ok(new
                {
                    Success = true,
                    Token = await TokenForAsync(user, request.Device, request.Platform),
                    Username = user.Username,
                    DisplayName = user.DisplayName,
                    Role = user.Role,
                    SignedOutElsewhere = endedElsewhere,
                    Message = result.Message,
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        // One-time bootstrap: only works while the Users collection is empty,
        // so it self-disables permanently after the first Admin is created.
        [AllowAnonymous]
        [HttpPost("bootstrap-admin")]
        public async Task<IActionResult> BootstrapAdmin([FromBody] BootstrapAdminRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
                return BadRequest(new { Success = false, Message = "Username and password are required." });

            if (await _users.AnyAsync())
                return BadRequest(new { Success = false, Message = "Setup already completed. Ask an existing Admin to create your account." });

            var admin = new AppUser
            {
                Username = request.Username.Trim(),
                DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? request.Username.Trim() : request.DisplayName,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password),
                Role = "Admin",
                IsActive = true,
                CreatedOn = DateTime.UtcNow
            };

            await _users.CreateAsync(admin);

            return Ok(new { Success = true, Message = "Admin account created. You can now log in." });
        }

        // Parses only the work factor (a public, non-secret parameter) out
        // of a bcrypt hash string, e.g. "$2a$17$..." -> 17. Never touches or
        // logs the salt/digest portion. Returns -1 if unparseable, which
        // callers treat as "leave the hash alone".
        private static int GetBCryptWorkFactor(string hash)
        {
            var parts = hash.Split('$');
            return parts.Length >= 3 && int.TryParse(parts[2], out var factor) ? factor : -1;
        }
    }

    public class LoginRequest
    {
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;

        /// What the device says it is, so a list of signed-in devices
        /// reads as "Chrome on Windows" and "the board on line 21"
        /// rather than as eleven identical rows.
        ///
        /// Taken from the client rather than parsed out of a user
        /// agent, because the application knows which of its own builds
        /// it is and a user agent only knows it is Chrome. Optional: an
        /// older build sends neither and gets a session with no name.
        public string? Device { get; set; }
        public string? Platform { get; set; }
    }

    public class EnrolRequest
    {
        /// As on LoginRequest.
        public string? Device { get; set; }
        public string? Platform { get; set; }

        public string EmployeeCode { get; set; } = string.Empty;

        /// A date of birth or the last four digits of a mobile number -
        /// whichever the person knows. Only the digits are read, so
        /// 01-01-1990 and 01011990 are the same answer.
        public string Proof { get; set; } = string.Empty;

        public string Pin { get; set; } = string.Empty;
    }

    public class BootstrapAdminRequest
    {
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
    }
}
