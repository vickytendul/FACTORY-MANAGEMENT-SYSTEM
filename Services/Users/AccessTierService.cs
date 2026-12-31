using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services.Departments;

namespace FactoryManagementSystem.Services.Users
{
    /// What somebody may see, worked out from where they actually work.
    ///
    /// Roles used to be typed in one at a time and then went stale the
    /// moment anybody moved. This reads the floor instead: the placement
    /// the GM confirmed for all 810 people, falling back to payroll's own
    /// department and designation.
    ///
    /// The placement is used in preference, and it has to be. Payroll
    /// files twenty cutting workers under something else - thirteen of
    /// them as TAILOR, three as SEWING/HELPER, two as STORES/HELPER - and
    /// calls exactly one of them CUTTING. Granting access on payroll's
    /// department would have given the cutting screen to one of the
    /// twenty people who need it.
    ///
    /// Recomputed at every login, so a move on the floor changes what
    /// somebody sees the next morning with nobody editing anything.
    public sealed class AccessTierService
    {
        private readonly CompanyApiClient _companyApi;

        /// Where the floor says somebody works, from the department work
        /// details they are allocated to. Null on a deployment with no
        /// Supabase, where payroll's own department has to answer alone.
        private readonly DepartmentLayoutRepository? _departments;

        private readonly ILogger<AccessTierService> _logger;

        public AccessTierService(
            CompanyApiClient companyApi,
            ILogger<AccessTierService> logger,
            DepartmentLayoutRepository? departments = null)
        {
            _companyApi = companyApi;
            _departments = departments;
            _logger = logger;
        }

        private const int CompCode = 17;

        // The tiers, which are also what lands in app_users.role and in
        // the token the app reads its menu from.
        public const string Admin = "Admin";
        public const string Manager = "Manager";
        public const string Production = "Production";
        public const string LineLeader = "Line Leader";
        public const string Cutting = "Cutting";
        public const string Store = "Store";
        public const string IE = "IE";
        public const string Hr = "HR";
        public const string Quality = "Quality";
        public const string QualityChecker = "Quality Checker";
        public const string Maintenance = "Maintenance";
        public const string None = "None";

        /// Access granted to a PERSON rather than to a job.
        ///
        /// [Tier] answers for a designation, and designations cover
        /// everybody - which is the whole point of it, and exactly why
        /// it cannot answer for one person. GUL1456 is a CHECKER, so
        /// the first line of that rule sends her to None along with the
        /// six hundred others on the floor who carry the same word, and
        /// the GM wants her and only her able to read the quality
        /// sheet. Widening the rule to CHECKER would have handed it to
        /// all of them.
        ///
        /// Keyed by employee code and read before anything else, so it
        /// outranks every rule below, the exclusions included.
        ///
        /// Deliberately short. A list like this growing past a handful
        /// means the rule itself is wrong and should be changed instead
        /// - a per-person list is a thing somebody has to maintain, and
        /// nothing reminds anybody to take a name off it when that
        /// person moves or leaves.
        private static readonly Dictionary<string, string> PersonalTiers =
            new(StringComparer.OrdinalIgnoreCase)
            {
                // DEVIKA, a checker, reads the quality sheet.
                ["GUL1456"] = QualityChecker,

                // GUA0034 administers the system. Granted to the person
                // and not to the designation: whatever payroll files
                // them under, the rules below would send them to
                // whatever that word means for everybody who carries
                // it, and this is a grant to one person.
                ["GUA0034"] = Admin,
            };

        /// The tier for one employee code, or null when the floor and
        /// payroll between them cannot say - which the caller treats as
        /// "leave whatever role is already stored alone" rather than as
        /// a demotion.
        public async Task<string?> TierForAsync(string employeeCode)
        {
            var code = (employeeCode ?? string.Empty).Trim();
            if (code.Length == 0) return null;

            // Before payroll is read at all. A tier granted to the
            // person does not depend on what the roster says their job
            // is, and it must survive the vendor being unreachable -
            // which is the one case where this method otherwise gives
            // up and returns null.
            if (PersonalTiers.TryGetValue(code, out var granted)) return granted;

            CompanyApiEmployee? person;
            try
            {
                var today = DateTime.Now.Date;
                var roster = await _companyApi.FetchEmployeesAsync(CompCode, today, today);
                person = roster.FirstOrDefault(e =>
                    string.Equals((e.Tno ?? string.Empty).Trim(), code,
                        StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                // Payroll being unreachable must not lock anybody out of
                // a system they could use a minute ago.
                _logger.LogWarning(ex, "Access tier could not read the payroll roster");
                return null;
            }

            if (person == null)
            {
                // The third way this can come back null, and the only one
                // that used to leave no trace at all. A code payroll does
                // not know and payroll being unreachable are different
                // problems with the same symptom - a role that never
                // changes - so the log says which.
                _logger.LogInformation(
                    "Access tier: {Code} is not on today's payroll roster", code);
                return null;
            }

            string? section = null;
            if (_departments != null)
            {
                try
                {
                    var all = await _departments.GetPlacementsByCodeAsync();
                    if (all.TryGetValue(code, out var placed))
                    {
                        // The floor's own answer. Absent for the 650
                        // standing on a line - they are placed by layout
                        // rather than by work detail - and payroll's
                        // designation answers for them instead.
                        section = placed.Department;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Access tier could not read work details");
                }
            }

            var tier = Tier(section, person.DeptName, person.DesignationName);

            // What the rule decided and the three words it decided it
            // from. Without this, a tier that comes out wrong can only be
            // chased by guessing at which of the three the floor and
            // payroll disagree about.
            _logger.LogInformation(
                "Access tier for {Code}: {Tier} "
                + "(section {Section}, department {Department}, designation {Designation})",
                code, tier, section ?? "-", person.DeptName, person.DesignationName);

            return tier;
        }

        /// The rule itself, pure and in one place so it can be read
        /// without running anything.
        ///
        /// Order matters: the first match wins, and the exclusions come
        /// first. A line checker is QUALITY by department and has no
        /// business in the reports, so they are ruled out before the
        /// department is ever looked at.
        public static string Tier(
            string? workSection, string? department, string? designation)
        {
            var section = Section(workSection);
            var dept = (department ?? string.Empty).Trim().ToUpperInvariant();
            var desig = (designation ?? string.Empty).Trim().ToUpperInvariant();

            // Checkers, line QC and helpers stand on the floor doing the
            // work. Nothing in this application is for them, and giving
            // them the reports would put six hundred people in front of
            // figures nobody asked them to read.
            if (desig is "CHECKER" or "LINE QC" or "HELPER") return None;

            // The three who can open and close other people's accounts.
            if (desig is "GM-OPERATIONS" or "FACTORY MANAGER" or "AGM") return Admin;

            // The line leaders, who get four pages: the dashboard, the
            // layout allocation, the feeding request and the line
            // display. All four are about the line they are standing at.
            //
            // They used to fall into Production with the supervisors and
            // the recorders and saw every screen that tier opens. A line
            // leader stands at a line; what this application is for them
            // is what the line is doing and asking for the next bundle,
            // and the reports and the skill records were a menu to
            // scroll past.
            //
            // By DESIGNATION and ahead of every section test, because
            // that is what was asked for - every line leader, wherever
            // payroll files them and whatever work detail the floor has
            // them under. Ahead of the sewing test in particular, which
            // names LINE LEADER itself and would otherwise take them
            // first.
            //
            // Safe above HR and MANAGER as well: "LINE LEADER" contains
            // neither word, so nothing that belongs to those two can
            // land here by accident.
            if (desig == "LINE LEADER") return LineLeader;

            // HR manage people, not production. Strength Summary is a
            // headcount, which is theirs; the rest is not.
            //
            // By designation and not by department: the HR department
            // also holds a nurse, a counsellor, recruitment officers and
            // training instructors, none of whom asked for a headcount.
            // Measured across the roster, exactly three designations
            // carry HR - MANAGER - HR twice and EXECUTIVE - HR once -
            // and nothing else matches by accident.
            //
            // Before the manager test below, so MANAGER - HR lands here
            // and not in the tier that sees production.
            if (desig.Contains("HR")) return Hr;

            if (desig.Contains("MANAGER")) return Manager;

            // The mechanics, and the incharge over them. Six people:
            // four MECHANIC, one INCHARGE - MAINTENANCE and the one who
            // issues needles.
            //
            // Before the sewing test below, and that placement is the
            // whole reason this line is here rather than further down.
            // That test takes anything whose designation contains
            // INCHARGE, so INCHARGE - MAINTENANCE was landing in
            // Production - the one person in the department who most
            // needs to see the machine requests, filed with the line
            // leaders instead.
            //
            // ELECTRICAL is deliberately not in here. Electricians
            // answer for power and the building; a sewing machine that
            // has stopped is a mechanic's.
            if (section == "MAINTENANCE" || dept == "MAINTENANCE") return Maintenance;

            if (section == "IED" || dept == "IED") return IE;
            if (section == "CUTTING") return Cutting;
            if (section == "STORES" || dept == "STORES") return Store;
            if (section == "QUALITY" || dept == "QUALITY") return Quality;
            if (section == "ADMIN" || dept == "ADMIN") return Manager;

            // LINE LEADER is handled above and deliberately no longer
            // named here.
            if (section == "SEWING"
                || desig is "SUPERVISOR" or "RECORDER"
                || desig.Contains("INCHARGE"))
            {
                return Production;
            }

            return None;
        }

        /// The part of a work detail before the dash - "CUTTING - HT
        /// STICKER" is the cutting section. Measured across the roster:
        /// the prefixes are clean, whatever the typing after them.
        private static string Section(string? workDetail)
        {
            var w = (workDetail ?? string.Empty).Trim();
            if (w.Length == 0) return string.Empty;
            var dash = w.IndexOf('-');
            return (dash < 0 ? w : w[..dash]).Trim().ToUpperInvariant();
        }
    }
}
