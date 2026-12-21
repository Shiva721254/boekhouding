-- 019: book a bank line that belongs to no invoice or bill (bank fees, private withdrawals, VAT paid to the
-- Belastingdienst) straight to a ledger account. Until now such a line stayed on 1090 Kruisposten for ever, which
-- also blocked the year-end close. Expand-only: every existing row stays valid.
create table bank_booking (
  workspace_id uuid not null,
  id uuid not null default gen_random_uuid(),
  bank_item_id uuid not null,
  account_id uuid not null,
  cost_centre_id uuid,
  amount numeric(19,2) not null check (amount > 0),
  description text not null,
  journal_entry_id uuid not null,
  reversal_entry_id uuid,
  reversed_at timestamptz,
  reversed_by uuid references app_user(id),
  reversal_reason text,
  created_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  foreign key (workspace_id, bank_item_id) references bank_item (workspace_id, id),
  foreign key (workspace_id, account_id) references account (workspace_id, id),
  foreign key (workspace_id, cost_centre_id) references cost_centre (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id),
  foreign key (workspace_id, reversal_entry_id) references journal_entry (workspace_id, id),
  check ((reversal_entry_id is null) = (reversed_at is null))
);
create index bank_booking_by_item on bank_booking (workspace_id, bank_item_id);

-- Only the reversal columns may change, once. The retention job may blank the two text columns (see 013).
create function bank_booking_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' then
    if retention_erasing() and only_changed(to_jsonb(old), to_jsonb(new), array['description', 'reversal_reason']) then return new; end if;
    if old.reversal_entry_id is null
       and only_changed(to_jsonb(old), to_jsonb(new), array['reversal_entry_id', 'reversed_at', 'reversed_by', 'reversal_reason']) then return new; end if;
  end if;
  raise exception 'bank_booking is append-only' using errcode = 'P0001';
end $$;
create trigger bank_booking_guard before update or delete on bank_booking for each row execute function bank_booking_guard();

alter table bank_booking enable row level security;
alter table bank_booking force row level security;
create policy workspace_isolation on bank_booking
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on bank_booking to boekhouding_app;

-- VAT paid to (or received from) the Belastingdienst gets its own account. Booking it on 1810/1820 would make those
-- control accounts differ from the VAT overview, which is reconciled with them per period.
-- FORCE is lifted for this one insert: the migrating login may be subject to RLS and no workspace is chosen here.
alter table account no force row level security;
insert into account (workspace_id, code, name, type, system_role)
  select id, '1830', 'Btw-afdracht (betaald of ontvangen)', 'liability', 'vat_settlement' from workspace
  on conflict do nothing;
alter table account force row level security;
