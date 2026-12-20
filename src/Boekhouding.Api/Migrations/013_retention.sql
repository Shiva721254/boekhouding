-- 013_retention: retention and erasure (owner decision D-REC-1, 2026-12-11).
-- Records are kept 7 years, data on real estate 10 years, counted from the end of the fiscal year in which a case
-- stopped being current. After that the retention job removes personal data and document content. Amounts, accounts,
-- dates and VAT facts stay, so balances and reports do not change.
--
-- The append-only triggers stay in force for the application. Only the retention job may change the listed personal
-- columns: it sets boekhouding.retention_erase = 'on' for its transaction and does not run as boekhouding_app, the
-- role every API request uses (011). A request can therefore never take this path, even if it set the flag itself.

alter table workspace add column retention_hold boolean not null default false;
alter table workspace add column retention_hold_reason text;
alter table workspace add column retention_hold_at timestamptz;
alter table workspace add constraint workspace_retention_hold_reason check (not retention_hold or coalesce(length(trim(retention_hold_reason)), 0) >= 5);

alter table account add column retention_years int not null default 7 check (retention_years in (7, 10));

alter table sales_invoice add column erased_at timestamptz;
alter table purchase_bill add column erased_at timestamptz;
alter table bank_item add column erased_at timestamptz;
alter table bank_import add column erased_at timestamptz;
alter table party add column erased_at timestamptz;

create function retention_erasing() returns boolean language sql stable as $$
  select coalesce(current_setting('boekhouding.retention_erase', true), '') = 'on' and current_user <> 'boekhouding_app'
$$;

-- True when only the given columns differ between old and new.
create function only_changed(o jsonb, n jsonb, cols text[]) returns boolean language sql immutable as $$
  select (o - cols) = (n - cols)
$$;

create or replace function forbid_change() returns trigger language plpgsql as $$
declare allowed text[];
begin
  if retention_erasing() then
    if tg_op = 'DELETE' and tg_table_name = 'document' then return old; end if;
    if tg_op = 'UPDATE' then
      allowed := case tg_table_name
        when 'journal_entry' then array['description']
        when 'journal_line' then array['description']
        when 'purchase_bill' then array['description', 'document_id', 'erased_at']
        when 'audit_event' then array['data']
        else array[]::text[] end;
      if cardinality(allowed) > 0 and only_changed(to_jsonb(old), to_jsonb(new), allowed) then return new; end if;
    end if;
  end if;
  raise exception 'append-only table %: % is not allowed', tg_table_name, tg_op using errcode = 'P0001';
end $$;

create or replace function protect_issued_invoice() returns trigger language plpgsql as $$
begin
  if tg_op = 'DELETE' then
    if old.status = 'issued' then raise exception 'issued invoice cannot be deleted' using errcode = 'P0001'; end if;
    return old;
  end if;
  if old.status = 'issued' then
    if retention_erasing() and only_changed(to_jsonb(old), to_jsonb(new), array['snapshot', 'pdf_document_id', 'erased_at']) then return new; end if;
    if (to_jsonb(new) - 'pdf_document_id') <> (to_jsonb(old) - 'pdf_document_id')
       or (old.pdf_document_id is not null and new.pdf_document_id is distinct from old.pdf_document_id) then
      raise exception 'issued invoice % is immutable', old.number using errcode = 'P0001';
    end if;
  end if;
  return new;
end $$;

create or replace function protect_issued_lines() returns trigger language plpgsql as $$
declare st text;
begin
  select status into st from sales_invoice
   where workspace_id = coalesce(new.workspace_id, old.workspace_id) and id = coalesce(new.invoice_id, old.invoice_id);
  if st = 'issued' then
    if tg_op = 'UPDATE' and retention_erasing() and only_changed(to_jsonb(old), to_jsonb(new), array['description']) then return new; end if;
    raise exception 'lines of an issued invoice are immutable' using errcode = 'P0001';
  end if;
  return coalesce(new, old);
end $$;

create or replace function bill_payment_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' and retention_erasing() and only_changed(to_jsonb(old), to_jsonb(new), array['reversal_reason']) then return new; end if;
  if tg_op = 'DELETE' then raise exception 'bill_payment is append-only' using errcode = 'P0001'; end if;
  if old.reversal_entry_id is not null
     or new.bank_item_id <> old.bank_item_id or new.bill_id <> old.bill_id or new.amount <> old.amount
     or new.journal_entry_id <> old.journal_entry_id or new.created_by <> old.created_by then
    raise exception 'bill_payment is append-only' using errcode = 'P0001';
  end if;
  return new;
end $$;

create or replace function allocation_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' and retention_erasing() and only_changed(to_jsonb(old), to_jsonb(new), array['reversal_reason']) then return new; end if;
  if tg_op = 'DELETE' then raise exception 'allocation is append-only' using errcode = 'P0001'; end if;
  if old.reversal_entry_id is not null
     or new.bank_item_id <> old.bank_item_id or new.invoice_id <> old.invoice_id or new.amount <> old.amount
     or new.journal_entry_id <> old.journal_entry_id or new.created_by <> old.created_by then
    raise exception 'allocation is append-only' using errcode = 'P0001';
  end if;
  return new;
end $$;

create or replace function refund_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' and retention_erasing() and only_changed(to_jsonb(old), to_jsonb(new), array['reversal_reason']) then return new; end if;
  if tg_op = 'DELETE' then raise exception 'refund is append-only' using errcode = 'P0001'; end if;
  if old.reversal_entry_id is not null
     or new.bank_item_id <> old.bank_item_id or new.invoice_id <> old.invoice_id or new.amount <> old.amount
     or new.journal_entry_id <> old.journal_entry_id or new.created_by <> old.created_by then
    raise exception 'refund is append-only' using errcode = 'P0001';
  end if;
  return new;
end $$;

-- Once erased, a record stays erased: the API cannot clear erased_at or put data back.
create function keep_erased() returns trigger language plpgsql as $$
begin
  if old.erased_at is not null and not retention_erasing() then
    raise exception '% % is erased (retention period ended)', tg_table_name, old.id using errcode = 'P0001';
  end if;
  return new;
end $$;
create trigger party_keep_erased before update on party for each row execute function keep_erased();
create trigger bank_item_keep_erased before update on bank_item for each row execute function keep_erased();
create trigger bank_import_keep_erased before update on bank_import for each row execute function keep_erased();
