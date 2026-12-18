using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services;
using FactoryManagementSystem.Services.Employees;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    /// The trainer's sheet, as a screen.
    ///
    /// One row per trainee learning one operation: who, on which line,
    /// on which CC, learning what, how many days they have been at it,
    /// how many pieces that comes to, and what fraction of a trained
    /// operator's output that is.
    ///
    /// Deliberately independent of the layout. A trainee is not on a
    /// line's layout and is not allocated through it - they sit under
    /// the TRAINING AND DEVELOPMENT department - so nothing here can
    /// reach OWE or the strength counts. That is the point of the
    /// module, not a side effect of it.
    [ApiController]
    [Route("api/training")]
    public class TrainingController : ControllerBase
    {
        private readonly FirestoreService _firestore;
        private readonly IEmployeeRepository _employees;

        public TrainingController(
            FirestoreService firestore, IEmployeeRepository employees)
        {
            _firestore = firestore;
            _employees = employees;
        }

        private static string DayKey(DateTime? date) =>
            (date ?? DateTime.Now).Date.ToString("yyyy-MM-dd");

        private string CallerCode()
        {
            var name = User.Identity?.Name?.Trim();
            if (string.IsNullOrEmpty(name)) return string.Empty;
            return string.Equals(name, "open-access", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : name;
        }

        /// The whole sheet.
        ///
        /// Every figure on it is derived from the daily rows rather than
        /// stored: days is how many there are, total is their sum. A
        /// stored total and the rows behind it part company the first
        /// time somebody corrects a day, and only the rows can be
        /// checked afterwards.
        ///
        /// GET: api/training?includeCompleted=false
        [HttpGet]
        public async Task<IActionResult> Get(
            [FromQuery] bool includeCompleted = false,
            [FromQuery] DateTime? date = null)
        {
            var today = DayKey(date);

            var assignmentDocs = (await _firestore.TrainingAssignments.GetSnapshotAsync())
                .Documents
                .Select(d => (Id: d.Id, Record: d.ConvertTo<TrainingAssignment>()))
                .Where(x => includeCompleted || x.Record.IsActive)
                .ToList();

            // One read of the whole collection rather than one per
            // trainee: a sheet of twenty people would otherwise be
            // twenty queries, and the collection holds one small row per
            // trainee per day.
            var outputsByAssignment = (await _firestore.TrainingDailyOutputs.GetSnapshotAsync())
                .Documents
                .Select(d => d.ConvertTo<TrainingDailyOutput>())
                .GroupBy(o => o.AssignmentId)
                .ToDictionary(g => g.Key, g => g.ToList());

            var rows = assignmentDocs
                .Select(x =>
                {
                    var days = outputsByAssignment.GetValueOrDefault(x.Id)
                        ?? new List<TrainingDailyOutput>();

                    var dayCount = days.Count;
                    var total = days.Sum(d => d.Qty);

                    // Nothing earned against nothing planned is not nought
                    // per cent, it is unanswerable - and a sheet that
                    // prints 0% against a trainee whose target was never
                    // set is a sheet that gets somebody a talking-to they
                    // did not earn.
                    double? efficiency = x.Record.DailyTarget > 0 && dayCount > 0
                        ? Math.Round(
                            (double)total / (x.Record.DailyTarget * dayCount) * 100, 1)
                        : null;

                    return new
                    {
                        id = x.Id,
                        employeeCode = x.Record.EmployeeCode,
                        employeeName = x.Record.EmployeeName,
                        lineId = x.Record.LineId,
                        lineName = x.Record.LineName,
                        ccId = x.Record.CcId,
                        ccNo = x.Record.CcNo,
                        operationName = x.Record.OperationName,
                        dailyTarget = x.Record.DailyTarget,
                        startDate = x.Record.StartDate,
                        isActive = x.Record.IsActive,
                        completedDate = x.Record.CompletedDate,
                        noOfDays = dayCount,
                        totalProduction = total,
                        efficiency,
                        // What this trainee made today, so the screen can
                        // show the box already filled in rather than
                        // inviting a second entry for the same day.
                        todayQty = days
                            .Where(d => d.EntryDate == today)
                            .Select(d => (int?)d.Qty)
                            .FirstOrDefault(),
                    };
                })
                .OrderBy(r => r.lineName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.employeeName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Ok(new { success = true, date = today, rows });
        }

        /// Every day this trainee has worked on this operation, oldest
        /// first - the history behind one row of the sheet, which is the
        /// only way to see whether somebody is actually getting faster
        /// rather than having had one good week.
        ///
        /// GET: api/training/{id}/days
        [HttpGet("{id}/days")]
        public async Task<IActionResult> Days(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return BadRequest(new { success = false, message = "Which trainee?" });

            var assignment = await _firestore.TrainingAssignments.Document(id).GetSnapshotAsync();
            if (!assignment.Exists)
                return NotFound(new { success = false, message = "That training record is gone." });

            var record = assignment.ConvertTo<TrainingAssignment>();

            var days = (await _firestore.TrainingDailyOutputs
                    .WhereEqualTo(nameof(TrainingDailyOutput.AssignmentId), id)
                    .GetSnapshotAsync())
                .Documents
                .Select(d => d.ConvertTo<TrainingDailyOutput>())
                .OrderBy(d => d.EntryDate, StringComparer.Ordinal)
                .Select(d => new
                {
                    date = d.EntryDate,
                    qty = d.Qty,
                    target = record.DailyTarget,
                    efficiency = record.DailyTarget > 0
                        ? (double?)Math.Round((double)d.Qty / record.DailyTarget * 100, 1)
                        : null,
                    enteredBy = d.EnteredBy,
                    updatedAt = d.UpdatedAt,
                })
                .ToList();

            return Ok(new
            {
                success = true,
                employeeCode = record.EmployeeCode,
                employeeName = record.EmployeeName,
                operationName = record.OperationName,
                ccNo = record.CcNo,
                lineName = record.LineName,
                dailyTarget = record.DailyTarget,
                days,
            });
        }

        /// Put a trainee on an operation.
        ///
        /// A person learning a SECOND operation gets a second record
        /// rather than an edit to this one, so the days and the pieces
        /// behind each skill stay apart. Only a second ACTIVE record for
        /// the same operation is refused - that is the same stint typed
        /// twice.
        [Authorize(Roles = "Admin,IE,Manager")]
        [HttpPost]
        public async Task<IActionResult> Add([FromBody] TrainingAssignmentInput body)
        {
            var code = (body.EmployeeCode ?? string.Empty).Trim().ToUpperInvariant();
            var operation = (body.OperationName ?? string.Empty).Trim();

            if (code.Length == 0)
                return BadRequest(new { success = false, message = "An employee code is needed." });
            if (operation.Length == 0)
                return BadRequest(new { success = false, message = "Which operation is being learnt?" });
            if (body.DailyTarget < 0)
                return BadRequest(new { success = false, message = "A target cannot be negative." });

            var employee = await _employees.FindByCodeAsync(code);
            if (employee == null)
                return BadRequest(new { success = false, message = $"{code} is not on the employee roster." });

            var alreadyOn = (await _firestore.TrainingAssignments
                    .WhereEqualTo(nameof(TrainingAssignment.EmployeeCode), code)
                    .GetSnapshotAsync())
                .Documents
                .Select(d => d.ConvertTo<TrainingAssignment>())
                .Any(a => a.IsActive && string.Equals(
                    a.OperationName.Trim(), operation, StringComparison.OrdinalIgnoreCase));

            if (alreadyOn)
                return BadRequest(new
                {
                    success = false,
                    message = $"{employee.EmployeeName} is already learning {operation}.",
                });

            var now = DateTime.UtcNow;
            var document = _firestore.TrainingAssignments.Document();

            await document.SetAsync(new TrainingAssignment
            {
                EmployeeCode = code,
                EmployeeName = employee.EmployeeName,
                LineId = body.LineId,
                LineName = (body.LineName ?? string.Empty).Trim(),
                CcId = body.CcId,
                CcNo = (body.CcNo ?? string.Empty).Trim(),
                OperationName = operation,
                DailyTarget = body.DailyTarget,
                StartDate = DayKey(body.StartDate),
                IsActive = true,
                CreatedBy = CallerCode(),
                CreatedAt = now,
                UpdatedAt = now,
            });

            return Ok(new { success = true, id = document.Id, employeeName = employee.EmployeeName });
        }

        /// Change where a trainee is, what they are learning, or the
        /// target they are read against. The days already written stay -
        /// they are a record of what happened, and a corrected target
        /// re-reads the whole history through the new figure, which is
        /// what somebody correcting a typo means by it.
        [Authorize(Roles = "Admin,IE,Manager")]
        [HttpPut("{id}")]
        public async Task<IActionResult> Update(string id, [FromBody] TrainingAssignmentInput body)
        {
            var document = _firestore.TrainingAssignments.Document(id);
            var snapshot = await document.GetSnapshotAsync();
            if (!snapshot.Exists)
                return NotFound(new { success = false, message = "That training record is gone." });

            var operation = (body.OperationName ?? string.Empty).Trim();
            if (operation.Length == 0)
                return BadRequest(new { success = false, message = "Which operation is being learnt?" });
            if (body.DailyTarget < 0)
                return BadRequest(new { success = false, message = "A target cannot be negative." });

            await document.UpdateAsync(new Dictionary<string, object>
            {
                { nameof(TrainingAssignment.LineId), body.LineId },
                { nameof(TrainingAssignment.LineName), (body.LineName ?? string.Empty).Trim() },
                { nameof(TrainingAssignment.CcId), body.CcId },
                { nameof(TrainingAssignment.CcNo), (body.CcNo ?? string.Empty).Trim() },
                { nameof(TrainingAssignment.OperationName), operation },
                { nameof(TrainingAssignment.DailyTarget), body.DailyTarget },
                { nameof(TrainingAssignment.UpdatedAt), DateTime.UtcNow },
            });

            return Ok(new { success = true });
        }

        /// End a stint, or put somebody back on one.
        ///
        /// Not a delete: how long this person took to learn this
        /// operation is the one question the whole module exists to
        /// answer later, and it cannot be answered from a row that was
        /// removed the day it stopped being interesting.
        [Authorize(Roles = "Admin,IE,Manager")]
        [HttpPatch("{id}/active")]
        public async Task<IActionResult> SetActive(string id, [FromQuery] bool active)
        {
            var document = _firestore.TrainingAssignments.Document(id);
            if (!(await document.GetSnapshotAsync()).Exists)
                return NotFound(new { success = false, message = "That training record is gone." });

            await document.UpdateAsync(new Dictionary<string, object>
            {
                { nameof(TrainingAssignment.IsActive), active },
                { nameof(TrainingAssignment.CompletedDate), active ? null! : DayKey(null) },
                { nameof(TrainingAssignment.UpdatedAt), DateTime.UtcNow },
            });

            return Ok(new { success = true });
        }

        /// Remove a record entirely, and the days behind it.
        ///
        /// For a row typed in by mistake. Finishing a stint is the patch
        /// above, not this.
        [Authorize(Roles = "Admin")]
        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(string id)
        {
            var document = _firestore.TrainingAssignments.Document(id);
            if (!(await document.GetSnapshotAsync()).Exists)
                return NotFound(new { success = false, message = "That training record is gone." });

            var days = await _firestore.TrainingDailyOutputs
                .WhereEqualTo(nameof(TrainingDailyOutput.AssignmentId), id)
                .GetSnapshotAsync();

            // The days go in the same commit as the row they belong to.
            // Left behind they would be counted against nothing and
            // reappear under a new record that happened to reuse the id.
            var batch = _firestore.Db.StartBatch();
            foreach (var day in days.Documents) batch.Delete(day.Reference);
            batch.Delete(document);
            await batch.CommitAsync();

            return Ok(new { success = true });
        }

        /// The day's pieces, for one trainee or for the whole sheet at
        /// once - the trainer walks the row and types a column of
        /// numbers, then saves once.
        ///
        /// The document id is the assignment and the day together, so
        /// typing the same day twice corrects it rather than counting it
        /// twice. A negative quantity is refused; zero is kept, because a
        /// day at the machine that produced nothing is not a day off and
        /// should pull the average down.
        [Authorize(Roles = "Admin,IE,Manager,Production")]
        [HttpPost("daily")]
        public async Task<IActionResult> SaveDaily([FromBody] TrainingDailySave body)
        {
            var rows = body.Entries ?? new List<TrainingDailyInput>();
            if (rows.Count == 0)
                return BadRequest(new { success = false, message = "Nothing to save." });

            var dayKey = DayKey(body.Date);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var row in rows)
            {
                var id = (row.AssignmentId ?? string.Empty).Trim();
                if (id.Length == 0)
                    return BadRequest(new { success = false, message = "A row is missing its trainee." });
                if (!seen.Add(id))
                    return BadRequest(new { success = false, message = "The same trainee is on the sheet twice." });
                if (row.Qty < 0)
                    return BadRequest(new { success = false, message = "A quantity cannot be negative." });
            }

            var batch = _firestore.Db.StartBatch();
            var now = DateTime.UtcNow;
            var enteredBy = CallerCode();

            foreach (var row in rows)
            {
                var id = row.AssignmentId!.Trim();
                var document = _firestore.TrainingDailyOutputs.Document($"{id}_{dayKey}");

                // A cleared box means the day was not worked, which is
                // not the same as a day of nought - so the row goes
                // rather than being stored as zero, and neither half of
                // the efficiency counts it.
                if (row.Qty == null)
                {
                    batch.Delete(document);
                    continue;
                }

                batch.Set(document, new Dictionary<string, object>
                {
                    { nameof(TrainingDailyOutput.AssignmentId), id },
                    { nameof(TrainingDailyOutput.EntryDate), dayKey },
                    { nameof(TrainingDailyOutput.Qty), row.Qty.Value },
                    { nameof(TrainingDailyOutput.EnteredBy), enteredBy },
                    { nameof(TrainingDailyOutput.UpdatedAt), now },
                });
            }

            await batch.CommitAsync();

            return Ok(new { success = true, date = dayKey, saved = rows.Count });
        }
    }

    public class TrainingAssignmentInput
    {
        public string? EmployeeCode { get; set; }
        public int LineId { get; set; }
        public string? LineName { get; set; }
        public int CcId { get; set; }
        public string? CcNo { get; set; }
        public string? OperationName { get; set; }
        public int DailyTarget { get; set; }
        public DateTime? StartDate { get; set; }
    }

    public class TrainingDailySave
    {
        public DateTime? Date { get; set; }
        public List<TrainingDailyInput>? Entries { get; set; }
    }

    public class TrainingDailyInput
    {
        public string? AssignmentId { get; set; }

        /// Null clears the day. Zero is a real answer - see SaveDaily.
        public int? Qty { get; set; }
    }
}
