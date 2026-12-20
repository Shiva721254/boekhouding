-- Year-end close: one active close per workspace and year. Reopening keeps the row (with the reason) for the audit trail.
create table fiscal_year_close (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  year int not null check (year between 2000 and 2100),
  result numeric(19,2) not null,
  journal_entry_id uuid,
  closed_at timestamptz not null default now(),
  closed_by uuid not null references app_user(id),
  reopened_at timestamptz,
  reopened_by uuid references app_user(id),
  reopen_reason text,
  reversal_entry_id uuid,
  primary key (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id),
  foreign key (workspace_id, reversal_entry_id) references journal_entry (workspace_id, id),
  check ((reopened_at is null) = (reopen_reason is null))
);
create unique index fiscal_year_close_active on fiscal_year_close (workspace_id, year) where reopened_at is null;

-- A close is only ever reopened, never edited or deleted.
create function fiscal_year_close_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'DELETE' then raise exception 'fiscal_year_close is append-only'; end if;
  if old.reopened_at is not null or new.year <> old.year or new.result <> old.result
     or new.journal_entry_id is distinct from old.journal_entry_id or new.closed_at <> old.closed_at or new.closed_by <> old.closed_by then
    raise exception 'a year close can only be reopened once';
  end if;
  return new;
end $$;
create trigger fiscal_year_close_guard before update or delete on fiscal_year_close for each row execute function fiscal_year_close_guard();
