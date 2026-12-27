-- 024: quotes (offertes). Expand-only. A quote books nothing: no journal entry, no VAT fact, no invoice number.
-- A draft can be changed and deleted. Once final it has its own number and a snapshot, so what the customer received
-- never changes; only the retention job removes it, 7 years after the year of the quote.
alter table number_series drop constraint number_series_kind_check;
alter table number_series add constraint number_series_kind_check check (kind in ('sales', 'opening', 'quote'));

create table quote (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  status text not null default 'draft' check (status in ('draft', 'final')),
  version int not null default 1,
  customer_id uuid not null,
  number text,
  quote_date date not null,
  valid_until date not null,
  net_total numeric(19,2) not null,
  vat_total numeric(19,2) not null,
  gross_total numeric(19,2) not null,
  snapshot jsonb,
  finalized_at timestamptz,
  finalized_by uuid references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  unique (workspace_id, number),
  foreign key (workspace_id, customer_id) references party (workspace_id, id),
  check (valid_until >= quote_date),
  check ((status = 'draft') = (number is null)),
  check ((status = 'draft') = (snapshot is null)),
  check ((status = 'draft') = (finalized_at is null))
);

create table quote_line (
  workspace_id uuid not null,
  id uuid not null default gen_random_uuid(),
  quote_id uuid not null,
  line_no int not null,
  description text not null,
  quantity numeric(19,4) not null,
  unit_price numeric(19,4) not null,
  vat_code text not null,
  net numeric(19,2) not null,
  vat numeric(19,2) not null,
  cost_centre_id uuid,
  primary key (workspace_id, id),
  unique (workspace_id, quote_id, line_no),
  foreign key (workspace_id, quote_id) references quote (workspace_id, id) on delete cascade,
  foreign key (workspace_id, cost_centre_id) references cost_centre (workspace_id, id)
);

create function quote_guard() returns trigger language plpgsql as $$
begin
  if old.status = 'draft' or (tg_op = 'DELETE' and retention_erasing()) then return coalesce(new, old); end if;
  raise exception 'quote % is final', old.number using errcode = 'P0001';
end $$;
create trigger quote_guard before update or delete on quote for each row execute function quote_guard();

-- Lines follow the quote. A cascade deletes the quote first, so then there is no status left to check.
create function quote_line_guard() returns trigger language plpgsql as $$
declare st text;
begin
  select status into st from quote
   where workspace_id = coalesce(new.workspace_id, old.workspace_id) and id = coalesce(new.quote_id, old.quote_id);
  if st is not null and st <> 'draft' then raise exception 'lines of a final quote cannot change' using errcode = 'P0001'; end if;
  return coalesce(new, old);
end $$;
create trigger quote_line_guard before insert or update or delete on quote_line for each row execute function quote_line_guard();

alter table quote enable row level security;
alter table quote force row level security;
create policy workspace_isolation on quote
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on quote to boekhouding_app;

alter table quote_line enable row level security;
alter table quote_line force row level security;
create policy workspace_isolation on quote_line
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on quote_line to boekhouding_app;
