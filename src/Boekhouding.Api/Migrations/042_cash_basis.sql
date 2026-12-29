-- 042: VAT on the cash basis (kasstelsel). invoice_from is the first day on the invoice basis again; null while the cash
-- basis runs. Every invoice keeps the basis it was issued on, so a change of basis never counts VAT twice. Expand-only.
create table cash_basis_period (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  starts_on date not null,
  invoice_from date,
  created_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  check (invoice_from > starts_on)
);
create unique index cash_basis_period_one_open on cash_basis_period (workspace_id) where invoice_from is null;

alter table cash_basis_period enable row level security;
alter table cash_basis_period force row level security;
create policy workspace_isolation on cash_basis_period
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on cash_basis_period to boekhouding_app;

alter table sales_invoice add column vat_on_receipt boolean not null default false;
create index tax_fact_by_source on tax_fact (workspace_id, source_type, source_id);

-- VAT on invoices that are not paid yet. A workspace that already uses 1815 gets the next free number. FORCE is lifted for
-- this insert, as in 030.
alter table account no force row level security;
insert into account (workspace_id, code, name, type, system_role)
  select w.id, (select min(n)::text from generate_series(1815, 1829) n where n <> 1820 and not exists (select 1 from account a where a.workspace_id = w.id and a.code = n::text)),
         'Btw op nog niet betaalde facturen (kasstelsel)', 'liability', 'vat_deferred' from workspace w;
alter table account force row level security;
