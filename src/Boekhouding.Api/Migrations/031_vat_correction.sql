-- 031: correct VAT of a return that is already filed. The correction is booked in a later period and remembers which date it
-- corrects. A correction that is too large for the next return goes by suppletie; that is recorded here. Expand-only.
alter table tax_fact add column corrects_date date;
alter table tax_fact add constraint tax_fact_corrects_earlier check (corrects_date is null or corrects_date < tax_date);
create index tax_fact_corrections on tax_fact (workspace_id, corrects_date) where corrects_date is not null;

create table vat_supplement (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  vat_return_id uuid not null,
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
  foreign key (workspace_id, vat_return_id) references vat_return (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id),
  foreign key (workspace_id, reversal_entry_id) references journal_entry (workspace_id, id),
  check ((undone_at is null) = (undo_reason is null))
);

-- Which corrections a suppletie covers; those stay out of the ordinary return.
create table vat_supplement_fact (
  workspace_id uuid not null,
  supplement_id uuid not null,
  tax_fact_id uuid not null,
  primary key (workspace_id, supplement_id, tax_fact_id),
  foreign key (workspace_id, supplement_id) references vat_supplement (workspace_id, id),
  foreign key (workspace_id, tax_fact_id) references tax_fact (workspace_id, id)
);
create index vat_supplement_fact_by_fact on vat_supplement_fact (workspace_id, tax_fact_id);

create function vat_supplement_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' and old.undone_at is null and new.undone_at is not null
     and only_changed(to_jsonb(old), to_jsonb(new), array['undone_at', 'undone_by', 'undo_reason', 'reversal_entry_id']) then return new; end if;
  raise exception 'vat_supplement is append-only' using errcode = 'P0001';
end $$;
create trigger vat_supplement_guard before update or delete on vat_supplement for each row execute function vat_supplement_guard();
create trigger vat_supplement_fact_append_only before update or delete on vat_supplement_fact for each row execute function forbid_change();

alter table vat_supplement enable row level security;
alter table vat_supplement force row level security;
create policy workspace_isolation on vat_supplement
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
alter table vat_supplement_fact enable row level security;
alter table vat_supplement_fact force row level security;
create policy workspace_isolation on vat_supplement_fact
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on vat_supplement, vat_supplement_fact to boekhouding_app;
