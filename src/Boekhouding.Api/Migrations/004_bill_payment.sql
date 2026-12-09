-- Outgoing bank payments allocated to purchase bills (mirror of allocation for sales invoices).
create table bill_payment (
  workspace_id uuid not null,
  id uuid not null default gen_random_uuid(),
  bank_item_id uuid not null,
  bill_id uuid not null,
  amount numeric(19,2) not null check (amount > 0),
  journal_entry_id uuid not null,
  reversal_entry_id uuid,
  reversed_at timestamptz,
  reversed_by uuid references app_user(id),
  reversal_reason text,
  created_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  foreign key (workspace_id, bank_item_id) references bank_item (workspace_id, id),
  foreign key (workspace_id, bill_id) references purchase_bill (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id),
  foreign key (workspace_id, reversal_entry_id) references journal_entry (workspace_id, id),
  check ((reversal_entry_id is null) = (reversed_at is null))
);
create index bill_payment_by_item on bill_payment (workspace_id, bank_item_id);
create index bill_payment_by_bill on bill_payment (workspace_id, bill_id);

-- Only the reversal columns may change, once; amounts and links are fixed.
create function bill_payment_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'DELETE' then raise exception 'bill_payment is append-only' using errcode = 'P0001'; end if;
  if old.reversal_entry_id is not null
     or new.bank_item_id <> old.bank_item_id or new.bill_id <> old.bill_id or new.amount <> old.amount
     or new.journal_entry_id <> old.journal_entry_id or new.created_by <> old.created_by then
    raise exception 'bill_payment is append-only' using errcode = 'P0001';
  end if;
  return new;
end $$;
create trigger bill_payment_guard before update or delete on bill_payment for each row execute function bill_payment_guard();

-- Same protection for receipt allocations (gap found while adding bill payments).
create function allocation_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'DELETE' then raise exception 'allocation is append-only' using errcode = 'P0001'; end if;
  if old.reversal_entry_id is not null
     or new.bank_item_id <> old.bank_item_id or new.invoice_id <> old.invoice_id or new.amount <> old.amount
     or new.journal_entry_id <> old.journal_entry_id or new.created_by <> old.created_by then
    raise exception 'allocation is append-only' using errcode = 'P0001';
  end if;
  return new;
end $$;
create trigger allocation_guard before update or delete on allocation for each row execute function allocation_guard();
