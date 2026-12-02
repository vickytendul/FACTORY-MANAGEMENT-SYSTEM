-- A third figure beside the plan and the day count: what was loaded.
--
-- Run this in the Supabase SQL editor BEFORE deploying the backend that
-- reads it. The editor runs the whole script as one transaction, so a
-- syntax error anywhere reverts all of it. Safe to run twice.
--
-- ── what changes ────────────────────────────────────────────────────
--
-- How many pieces were loaded onto the line that day, typed on the Down
-- Time Entry screen in the same column of boxes as the plan and the day
-- count, saved by the same one Save.
--
-- Here and not in a table of its own for the reason no_of_days is here:
-- it is the same person, the same screen, the same morning. A second
-- table means a second round trip that can fail on its own and leave
-- half the entry behind.
--
-- In pieces, like target, so the OWE sheet can read loading, target and
-- production across one row in the same unit. A line loaded with 1,200
-- against a plan of 1,000 having made 860 is three figures that mean
-- something together and nothing apart.
--
-- ── and why it is nullable ──────────────────────────────────────────
--
-- Nought is a real answer: a line can be loaded with nothing. "Nobody
-- entered a figure" is a different answer and has to be sayable as
-- something other than nought, or the sheet reports an empty box as an
-- empty line. Null is that, and the report prints a dash for it.
--
-- Existing rows get null, which is correct for every one of them:
-- nobody had a box to type this in until now.

alter table public.line_targets
    add column if not exists loading integer;

comment on column public.line_targets.loading is
    'Pieces loaded onto the line that day, as the floor enters them. '
    'Typed, not derived. Null means nothing was entered, which is not '
    'the same as nought - a line really can be loaded with nothing.';
