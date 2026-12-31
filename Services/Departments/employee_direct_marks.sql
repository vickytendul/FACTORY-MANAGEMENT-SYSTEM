-- Who the floor says does not belong in the direct block.
--
-- The OWE report's "off the lines" block is everybody who came in and
-- did not stand on a sewing line, grouped by the department that laid
-- them out. That is the right default - the block exists so the unit's
-- own headcount tallies, and a person left out of it is a person
-- missing from the sum - but it cannot tell a quality checker from the
-- GM, and some of the people in it are nobody's idea of direct labour.
--
-- Only the people who allocate know which is which, so this is where
-- they say it, on the Layout Allocation screen beside the name.
--
-- Three states, and no row is one of them:
--
--     no row     counted, as it always was
--     'direct'   counted, and somebody has said so on purpose
--     'indirect' not counted in the block
--
-- The default is deliberately "counted". Marking is optional and will
-- never be finished for everybody, so the figures have to be right on
-- the day this ships with nothing marked at all - and they are:
-- nothing marked is the block exactly as it reads today. Each
-- 'indirect' then takes one person out of it, deliberately, by
-- somebody who knows them.
--
-- Per employee and not per day. "KALAISELVAN is indirect" is a fact
-- about the man and his job, not about Tuesday, and a mark that had to
-- be set again every morning would be set once and then rot.

create table if not exists public.employee_direct_marks (
    employee_code text        not null primary key,

    -- 'direct' or 'indirect'. Anything else is refused, because a
    -- third spelling would read as neither and silently count.
    mark          text        not null
                  check (mark in ('direct', 'indirect')),

    marked_by     text        not null default '',
    marked_at     timestamptz not null default now()
);

alter table public.employee_direct_marks enable row level security;
