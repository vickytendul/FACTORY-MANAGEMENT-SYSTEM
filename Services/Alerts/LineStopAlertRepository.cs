using Npgsql;

namespace FactoryManagementSystem.Services.Alerts
{
    /// What has already been said about a line that stopped. Supabase
    /// only, on the same terms as the snapshots it is worked out from:
    /// new data, never in Firestore, nothing to migrate from.
    public sealed class LineStopAlertRepository
    {
        private readonly NpgsqlDataSource _dataSource;

        public LineStopAlertRepository(NpgsqlDataSource dataSource)
        {
            _dataSource = dataSource;
        }

        /// Takes the right to tell somebody about [lineId] stopping in
        /// [slotIndex], and says whether it got it.
        ///
        /// True means this caller is the one that may send. False means
        /// a row is already there - an earlier run, or another instance
        /// a moment ago - and this caller must stay quiet.
        ///
        /// The claim is the insert itself rather than a read followed by
        /// one: two instances that both read "nothing sent" would both
        /// send. Here the unique constraint settles it inside the
        /// database, and the loser learns it lost from the row count.
        public async Task<long?> ClaimAsync(
            DateTime day, int lineId, int slotIndex, string detail)
        {
            await using var cmd = _dataSource.CreateCommand("""
                insert into public.line_stop_alerts
                    (alert_day, line_id, slot_index, detail)
                values (@d, @l, @s, @detail)
                on conflict (alert_day, line_id, slot_index) do nothing
                returning id
                """);
            cmd.Parameters.Add(new NpgsqlParameter("d", day.Date)
            {
                NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Date,
            });
            cmd.Parameters.AddWithValue("l", lineId);
            cmd.Parameters.AddWithValue("s", (short)slotIndex);
            cmd.Parameters.AddWithValue("detail", detail);

            var id = await cmd.ExecuteScalarAsync();
            return id is long claimed ? claimed : null;
        }

        /// Records what became of a claimed alert.
        ///
        /// [detail] is appended to rather than replaced, so that the
        /// reason a message was refused sits beside the figures that
        /// caused it to be sent.
        public async Task MarkAsync(long id, bool delivered, string? note = null)
        {
            await using var cmd = _dataSource.CreateCommand("""
                update public.line_stop_alerts
                set delivered = @ok,
                    detail = case
                        when @note = '' then detail
                        else detail || ' | ' || @note
                    end
                where id = @id
                """);
            cmd.Parameters.AddWithValue("ok", delivered);
            cmd.Parameters.AddWithValue("note", note ?? string.Empty);
            cmd.Parameters.AddWithValue("id", id);

            await cmd.ExecuteNonQueryAsync();
        }
    }
}
