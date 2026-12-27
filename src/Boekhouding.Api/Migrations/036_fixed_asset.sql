-- 036: business assets that are depreciated. An asset comes from one purchase bill; each entry in fixed_asset_entry is the
-- depreciation of one year or the disposal. Expand-only.
create table fixed_asset (
  workspace_id uuid not null references workspace(id),
  bill_id uuid not null,
  cost numeric(19,2) not null check (cost > 0),
  residual numeric(19,2) not null check (residual >= 0 and residual < cost),
  years int not null check (years between 1 and 50),
  in_use_from date not null,
  created_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, bill_id),
  foreign key (workspace_id, bill_id) references purchase_bill (workspace_id, id)
);

create table fixed_asset_entry (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  bill_id uuid not null,
  kind text not null check (kind in ('depreciation', 'disposal')),
  year int not null,
  amount numeric(19,2) not null,
  journal_entry_id uuid not null,
  reversal_entry_id uuid,
  created_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  foreign key (workspace_id, bill_id) references fixed_asset (workspace_id, bill_id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id),
  foreign key (workspace_id, reversal_entry_id) references journal_entry (workspace_id, id)
);
create unique index fixed_asset_entry_one_per_year on fixed_asset_entry (workspace_id, bill_id, year) where reversal_entry_id is null;

-- An entry is only ever reversed, once; never edited or deleted.
create function fixed_asset_entry_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' and old.reversal_entry_id is null and new.reversal_entry_id is not null
     and only_changed(to_jsonb(old), to_jsonb(new), array['reversal_entry_id']) then return new; end if;
  raise exception 'fixed_asset_entry is append-only' using errcode = 'P0001';
end $$;
create trigger fixed_asset_entry_guard before update or delete on fixed_asset_entry for each row execute function fixed_asset_entry_guard();
create trigger fixed_asset_append_only before update or delete on fixed_asset for each row execute function forbid_change();

alter table fixed_asset enable row level security;
alter table fixed_asset force row level security;
create policy workspace_isolation on fixed_asset
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
alter table fixed_asset_entry enable row level security;
alter table fixed_asset_entry force row level security;
create policy workspace_isolation on fixed_asset_entry
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on fixed_asset, fixed_asset_entry to boekhouding_app;

-- The three accounts. A workspace that already uses a number gets the next free one. FORCE is lifted for this insert, as in 030.
alter table account no force row level security;
insert into account (workspace_id, code, name, type, system_role)
  select w.id, (select min(lpad(n::text, 4, '0')) from generate_series(x.first, x.last) n
                 where not exists (select 1 from account a where a.workspace_id = w.id and a.code = lpad(n::text, 4, '0'))), x.name, x.type, x.role
    from workspace w cross join (values
      (200, 289, 'Bedrijfsmiddelen (aanschafwaarde)', 'asset', 'fixed_assets'),
      (290, 299, 'Afschrijving bedrijfsmiddelen', 'asset', 'accumulated_depreciation'),
      (4800, 4899, 'Afschrijvingskosten', 'expense', 'depreciation')) as x(first, last, name, type, role);
alter table account force row level security;
