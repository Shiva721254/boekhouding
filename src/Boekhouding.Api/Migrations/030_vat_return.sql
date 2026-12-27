-- 030: mark a VAT return as filed. Filing itself happens at the Belastingdienst; here the filed amounts are kept, 1810 and
-- 1820 are cleared against 1830, and no VAT can be added to the filed period any more. Expand-only: no existing row changes.
create table vat_return (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  start_date date not null,
  end_date date not null,
  filed_on date not null,
  boxes jsonb not null,
  output_vat numeric(19,2) not null,
  input_vat numeric(19,2) not null,
  payable numeric(19,0) not null,
  journal_entry_id uuid,
  filed_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  undone_at timestamptz,
  undone_by uuid references app_user(id),
  undo_reason text,
  reversal_entry_id uuid,
  primary key (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id),
  foreign key (workspace_id, reversal_entry_id) references journal_entry (workspace_id, id),
  check (start_date < end_date and filed_on > end_date),
  check ((undone_at is null) = (undo_reason is null)),
  constraint vat_return_no_overlap exclude using gist (workspace_id with =, daterange(start_date, end_date, '[]') with &&) where (undone_at is null)
);

-- A filed return is only ever undone, once; never edited or deleted.
create function vat_return_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' and old.undone_at is null and new.undone_at is not null
     and only_changed(to_jsonb(old), to_jsonb(new), array['undone_at', 'undone_by', 'undo_reason', 'reversal_entry_id']) then return new; end if;
  raise exception 'vat_return is append-only' using errcode = 'P0001';
end $$;
create trigger vat_return_guard before update or delete on vat_return for each row execute function vat_return_guard();

-- What was filed stays what the books say: no VAT fact can be added inside an active filed return.
create function tax_fact_not_in_filed_return() returns trigger language plpgsql as $$
begin
  if exists (select 1 from vat_return r where r.workspace_id = new.workspace_id and r.undone_at is null
               and new.tax_date between r.start_date and r.end_date) then
    raise exception 'VAT_RETURN_FILED: %', new.tax_date using errcode = 'P0006';
  end if;
  return new;
end $$;
create trigger tax_fact_not_in_filed_return before insert on tax_fact for each row execute function tax_fact_not_in_filed_return();

alter table vat_return enable row level security;
alter table vat_return force row level security;
create policy workspace_isolation on vat_return
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on vat_return to boekhouding_app;

-- The gain from rounding the return to whole euros. A workspace that already uses 4990 gets the next free number.
-- FORCE is lifted for this one insert, as in 019.
alter table account no force row level security;
insert into account (workspace_id, code, name, type, system_role)
  select w.id, (select min(n)::text from generate_series(4990, 4999) n where not exists (select 1 from account a where a.workspace_id = w.id and a.code = n::text)),
         'Afrondingsverschillen btw', 'expense', 'vat_rounding' from workspace w;
alter table account force row level security;
