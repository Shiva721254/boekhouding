-- 028: recurring invoices. Expand-only. A row says "make a draft like this issued invoice every n months".
-- The issued invoice cannot change, so it is the template. Only drafts are made: no number, no journal entry, no VAT fact.
create table recurring_invoice (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  source_invoice_id uuid not null,
  interval_months int not null check (interval_months in (1, 3, 12)),
  start_date date not null,
  end_date date,
  drafts_made int not null default 0,       -- drafts really made
  next_no int not null default 0,           -- which date comes next, counted from start_date; dates skipped by a pause count too
  next_date date not null,
  status text not null default 'active' check (status in ('active', 'paused', 'stopped')),
  last_error text,
  created_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  foreign key (workspace_id, source_invoice_id) references sales_invoice (workspace_id, id),
  check (end_date is null or end_date >= start_date)
);
-- One running schedule per invoice, so a double click cannot invoice a customer twice.
create unique index recurring_invoice_one_running on recurring_invoice (workspace_id, source_invoice_id) where status <> 'stopped';

alter table recurring_invoice enable row level security;
alter table recurring_invoice force row level security;
create policy workspace_isolation on recurring_invoice
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update on recurring_invoice to boekhouding_app;
