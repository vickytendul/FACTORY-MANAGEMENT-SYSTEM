-- One row per alert sent about a line that stopped.
--
-- Run this in the Supabase SQL editor BEFORE deploying the backend that
-- writes it. The editor runs the whole script as one transaction, so a
-- syntax error anywhere reverts all of it. Safe to run twice.
--
-- WHY A TABLE AT ALL
--
-- The alert itself is worked out from line_production_snapshots and
-- needs nothing kept: an hour that produced nothing is still an hour
-- that produced nothing tomorrow. What cannot be worked out from the
-- snapshots is whether anybody was TOLD.
--
-- That matters because the thing deciding is a background service on a
-- free Render instance, which restarts when it is deployed, when it
-- runs out of memory, and when Render feels like it. It re-reads the
-- hour it came back in, by design - see HourlySnapshotService. Without
-- a record of what was sent, three restarts in an afternoon is the same
-- line reported stopped three times, and a manager who starts ignoring
-- the messages.
--
-- So a row is claimed here BEFORE the message goes out, and the unique
-- constraint is what makes the claim mean something: the insert either
-- writes a row, which is permission to send, or hits the constraint and
-- writes nothing, which is proof somebody already has. Two instances
-- racing each other at 11:02 both ask, one wins, one message is sent.
--
-- Claiming before sending rather than after is deliberate. The two
-- failures are not equal: a message sent twice teaches people to ignore
-- the alerts, and a message lost to a crash between the claim and the
-- send leaves delivered = false, which is visible here and recoverable
-- by a person. Nothing retries it on its own.

create table if not exists public.line_stop_alerts (
    id              bigint generated always as identity primary key,

    -- The factory day, in Asia/Kolkata and not the server's zone, which
    -- is UTC on Render - an alert raised at half five here would
    -- otherwise be stamped with tomorrow, and tomorrow's first alert
    -- for that line would collide with it.
    alert_day       date        not null
        default ((now() at time zone 'Asia/Kolkata')::date),

    line_id         integer     not null,

    -- The slot that had just ended when the line was found stopped -
    -- the hour the line made nothing in, not the hour the message was
    -- sent in. Slots are defined in HourlyProduction.cs.
    slot_index      smallint    not null,

    -- When the row was claimed. The send happens just after, so this is
    -- within a second or two of the message, and a long gap between
    -- this and a delivered = false row is how a crash mid-send looks.
    sent_at         timestamptz not null default now(),

    -- Whether the provider actually accepted the message. False means
    -- either it was refused or nothing was configured to send it, and
    -- in both cases the claim still stands: this table records what was
    -- decided, and delivered records what happened.
    delivered       boolean     not null default false,

    -- What the message said, as it was worked out: the hour, the day's
    -- total at that point, and anything the provider said when it
    -- refused. The one place to look when somebody asks why they were
    -- told a line stopped when it had not.
    detail          text        not null default '',

    constraint line_stop_alerts_once
        unique (alert_day, line_id, slot_index)
);

-- Every read is one day, every line.
create index if not exists line_stop_alerts_day
    on public.line_stop_alerts (alert_day);

-- The API connects as the Postgres user in Supabase__ConnectionString,
-- which bypasses row level security. RLS is enabled anyway, with no
-- policy, so the anon and authenticated keys Supabase exposes to the
-- public internet cannot read this if the project ever uses them.
alter table public.line_stop_alerts enable row level security;
