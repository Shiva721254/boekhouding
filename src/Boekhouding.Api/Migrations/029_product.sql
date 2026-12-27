-- 029: products and services. Expand-only. A product only fills in an invoice or quote line; the line keeps its own
-- copy, so changing or deleting a product never changes a document.
create table product (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  name text not null check (name <> ''),
  unit_price numeric(19,4) not null,
  vat_code text not null,
  created_at timestamptz not null default now(),
  primary key (workspace_id, id)
);
create unique index product_name on product (workspace_id, lower(name));

alter table product enable row level security;
alter table product force row level security;
create policy workspace_isolation on product
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on product to boekhouding_app;
