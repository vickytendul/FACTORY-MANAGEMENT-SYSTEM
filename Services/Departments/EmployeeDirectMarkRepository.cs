using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace FactoryManagementSystem.Services.Departments
{
    /// Who the floor has said does not belong in the direct block.
    ///
    /// See employee_direct_marks.sql, beside this file, for what the
    /// three states mean and why no row is one of them.
    ///
    /// No source flag: new data with no Firestore history behind it, so
    /// it exists when Supabase is configured and not otherwise.
    public sealed class EmployeeDirectMarkRepository
    {
        public const string Direct = "direct";
        public const string Indirect = "indirect";

        private const string CacheKey = "EmployeeDirectMarks:All";

        /// The whole table is a few hundred short rows at most and it
        /// changes when somebody taps a switch, so it is held rather
        /// than read on every report. Dropped on write, so the person
        /// who tapped sees their own tap.
        private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

        private readonly NpgsqlDataSource _dataSource;
        private readonly IMemoryCache _cache;

        public EmployeeDirectMarkRepository(
            NpgsqlDataSource dataSource, IMemoryCache cache)
        {
            _dataSource = dataSource;
            _cache = cache;
        }

        /// Every mark, by employee code. Codes with no mark are absent.
        public async Task<Dictionary<string, string>> GetAllAsync()
        {
            if (_cache.TryGetValue(CacheKey, out Dictionary<string, string>? held)
                && held != null)
                return held;

            var found = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

            await using var cmd = _dataSource.CreateCommand(
                "select employee_code, mark from public.employee_direct_marks");
            await using (var r = await cmd.ExecuteReaderAsync())
            {
                while (await r.ReadAsync())
                {
                    var code = r.GetString(0).Trim();
                    if (code.Length == 0) continue;
                    found[code] = r.GetString(1);
                }
            }

            _cache.Set(CacheKey, found, Ttl);
            return found;
        }

        /// Set a mark, or clear it by passing null or an empty string.
        ///
        /// Clearing is a delete rather than a third value, so that "no
        /// opinion" has exactly one representation. Two ways of saying
        /// the same nothing is how a filter comes to miss half of them.
        public async Task SetAsync(string employeeCode, string? mark, string by)
        {
            var code = (employeeCode ?? string.Empty).Trim();
            if (code.Length == 0)
                throw new ArgumentException("An employee code is needed.");

            var value = (mark ?? string.Empty).Trim().ToLowerInvariant();

            if (value.Length == 0)
            {
                await using var del = _dataSource.CreateCommand(
                    "delete from public.employee_direct_marks where employee_code = @c");
                del.Parameters.Add(new NpgsqlParameter("c", code));
                await del.ExecuteNonQueryAsync();
            }
            else
            {
                if (value != Direct && value != Indirect)
                    throw new ArgumentException(
                        $"A mark is '{Direct}' or '{Indirect}', not '{mark}'.");

                await using var cmd = _dataSource.CreateCommand("""
                    insert into public.employee_direct_marks
                        (employee_code, mark, marked_by, marked_at)
                    values (@c, @m, @by, now())
                    on conflict (employee_code) do update set
                        mark = excluded.mark,
                        marked_by = excluded.marked_by,
                        marked_at = excluded.marked_at
                    """);
                cmd.Parameters.Add(new NpgsqlParameter("c", code));
                cmd.Parameters.Add(new NpgsqlParameter("m", value));
                cmd.Parameters.Add(new NpgsqlParameter("by", by ?? string.Empty));
                await cmd.ExecuteNonQueryAsync();
            }

            _cache.Remove(CacheKey);
        }
    }
}
