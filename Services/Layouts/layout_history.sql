-- Who was standing where, by day.
--
-- layout_transactions holds the floor as it is NOW, not as it was. A row
-- is a position on a line, and when one person replaces another on that
-- position the row is written over:
--
--     update public.layout_transactions set employee_code = ...
--      where firebase_doc_id = ...
--
-- so the person who stood there yesterday leaves no trace. Change CC is
-- gentler - it only sets is_active = false, and the row survives - but it
-- records no date either, so there is nothing to say WHEN the line was
-- released.
--
-- Every report that asks about a past day reads the active layout, which
-- means it answers with today's floor. DirectLabourController says so in
-- its own comment: "For a range in the past this means somebody who has
-- since moved onto a line is treated as being on it then too." Change a
-- CC this afternoon and last week's OWE moves with it.
--
-- This table is the day's answer, written down while it is still true.
--
-- It is filled by a statement that never leaves the database -
--
--     insert into public.layout_history (...)
--     select ..., current_date from public.layout_transactions
--      where is_active and btrim(employee_code) <> ''
--
-- - so keeping it costs no egress at all, which matters on a plan that
-- stops serving requests when the quota runs out.
--
-- Only manned positions are kept. An empty station is a fact about the
-- layout, not about anybody's day, and the layout masters already hold
-- it.

create table if not exists public.layout_history (
    snapshot_date    date        not null,
    employee_code    text        not null,

    line_id          int         not null,
    line_name        text        not null default '',
    cc_id            int         not null default 0,
    cc_no            text        not null default '',
    layout_no        int         not null default 1,
    layout_master_id int         not null default 0,

    -- Section decides the trade a person counts as (PACKING HELPER,
    -- CHECKERS, SEWING HELPER, LINE LEADER, MAIN). The transaction's own
    -- copy is taken at allocation time and the live code prefers the
    -- master's, because the master's is the one that gets corrected.
    -- Both are kept: on a past day the question is not which is correct
    -- now but which was in force then, and only this table will still be
    -- able to say.
    section          text        not null default '',
    operation_name   text        not null default '',
    operation_grade  text        not null default '',

    employee_name    text        not null default '',
    employee_grade   text        not null default '',

    captured_at      timestamptz not null default now(),

    -- One allocation per person per day. The application already refuses
    -- to have somebody active on two lines at once
    -- (ValidateNoCrossLineDuplicatesAsync), so this is the shape the data
    -- already has, and it lets the day be written again cheaply: the run
    -- an hour later overwrites rather than duplicates, and the last
    -- writing before midnight is the one that stands.
    primary key (snapshot_date, employee_code)
);

-- Every read is "one day, or a range of days, all of it" - a report wants
-- the whole floor for a date, never one person across dates.
create index if not exists layout_history_date
    on public.layout_history (snapshot_date);

alter table public.layout_history enable row level security;
