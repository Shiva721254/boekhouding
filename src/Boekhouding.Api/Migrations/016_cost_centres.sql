-- 016: kostenplaatsen (cost centres). Expand-only: every existing row stays valid.
-- (Written as 004 on main; renumbered to 016 when main and develop were reunited, so it runs after 004..015.)
--
-- A kostenplaats is a management label on result lines (revenue and expense). It never changes a
-- VAT or balance-sheet figure; it answers "what does project X cost and earn?".
--
-- Invariant (enforced here, for every writer): a journal line on a revenue or expense account carries
-- a kostenplaats of the same workspace; a line on a balance-sheet account never carries one.
-- Journal lines posted before this migration have none; reports show them as "zonder kostenplaats".

create table cost_centre (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  code text not null check (code ~ '^[A-Z0-9][A-Z0-9_-]{0,11}$'),
  name text not null check (length(btrim(name)) between 1 and 100),
  is_active boolean not null default true,
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  unique (workspace_id, code)
);
-- Posted lines refer to it, so a kostenplaats is deactivated, never deleted.
create trigger cost_centre_no_delete before delete on cost_centre for each row execute function forbid_change();

-- Default kostenplaats per workspace: used when a document line names none.
alter table workspace add column default_cost_centre_id uuid;
insert into cost_centre (workspace_id, code, name) select id, 'ALG', 'Algemeen' from workspace;
update workspace w set default_cost_centre_id = cc.id from cost_centre cc where cc.workspace_id = w.id and cc.code = 'ALG';
alter table workspace add constraint workspace_default_cost_centre_fk
  foreign key (id, default_cost_centre_id) references cost_centre (workspace_id, id) deferrable initially deferred;

-- The default must stay active.
create function check_cost_centre_default() returns trigger language plpgsql as $$
begin
  if not new.is_active and exists (select 1 from workspace where id = new.workspace_id and default_cost_centre_id = new.id) then
    raise exception 'COST_CENTRE_DEFAULT: the default cost centre cannot be deactivated' using errcode = 'P0005';
  end if;
  return new;
end $$;
create trigger cost_centre_default_active before update on cost_centre for each row execute function check_cost_centre_default();

alter table journal_line add column cost_centre_id uuid;
alter table journal_line add constraint journal_line_cost_centre_fk
  foreign key (workspace_id, cost_centre_id) references cost_centre (workspace_id, id);
create index journal_line_by_cost_centre on journal_line (workspace_id, cost_centre_id) where cost_centre_id is not null;

create function check_line_cost_centre() returns trigger language plpgsql as $$
declare t text;
begin
  select type into t from account where workspace_id = new.workspace_id and id = new.account_id;
  if t in ('revenue', 'expense') then
    if new.cost_centre_id is null then
      raise exception 'COST_CENTRE_REQUIRED: a % line needs a cost centre', t using errcode = 'P0004';
    end if;
  elsif new.cost_centre_id is not null then
    raise exception 'COST_CENTRE_NOT_ALLOWED: a % line cannot carry a cost centre', t using errcode = 'P0004';
  end if;
  return new;
end $$;
create trigger journal_line_cost_centre before insert on journal_line for each row execute function check_line_cost_centre();

-- Document lines remember the chosen kostenplaats, so a credit note can mirror it.
alter table sales_invoice_line add column cost_centre_id uuid;
alter table sales_invoice_line add constraint sales_invoice_line_cost_centre_fk
  foreign key (workspace_id, cost_centre_id) references cost_centre (workspace_id, id);

alter table purchase_bill add column cost_centre_id uuid;
alter table purchase_bill add constraint purchase_bill_cost_centre_fk
  foreign key (workspace_id, cost_centre_id) references cost_centre (workspace_id, id);

-- Row-level security, as for every tenant table since 011: workspace requests (role boekhouding_app) see and
-- write only the cost centres of their own workspace.
alter table cost_centre enable row level security;
alter table cost_centre force row level security;
create policy workspace_isolation on cost_centre
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on cost_centre to boekhouding_app;
