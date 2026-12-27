-- 033: periods in which the business takes part in the KOR (kleineondernemersregeling). vat_from is the first day with
-- normal VAT again; null while the business still takes part. Expand-only.
create table kor_period (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  starts_on date not null,
  vat_from date,
  created_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  check (vat_from > starts_on)
);
create unique index kor_period_one_open on kor_period (workspace_id) where vat_from is null;

alter table kor_period enable row level security;
alter table kor_period force row level security;
create policy workspace_isolation on kor_period
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on kor_period to boekhouding_app;
