-- Refunds: an outgoing bank payment that pays back a customer's credit balance (after a credit note on a paid invoice).
create table refund (
  workspace_id uuid not null,
  id uuid not null default gen_random_uuid(),
  bank_item_id uuid not null,
  invoice_id uuid not null,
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
  foreign key (workspace_id, invoice_id) references sales_invoice (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id),
  foreign key (workspace_id, reversal_entry_id) references journal_entry (workspace_id, id),
  check ((reversal_entry_id is null) = (reversed_at is null))
);
create index refund_by_item on refund (workspace_id, bank_item_id);
create index refund_by_invoice on refund (workspace_id, invoice_id);

create function refund_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'DELETE' then raise exception 'refund is append-only' using errcode = 'P0001'; end if;
  if old.reversal_entry_id is not null
     or new.bank_item_id <> old.bank_item_id or new.invoice_id <> old.invoice_id or new.amount <> old.amount
     or new.journal_entry_id <> old.journal_entry_id or new.created_by <> old.created_by then
    raise exception 'refund is append-only' using errcode = 'P0001';
  end if;
  return new;
end $$;
create trigger refund_guard before update or delete on refund for each row execute function refund_guard();
