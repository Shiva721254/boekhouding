-- 027: reverse a wrongly booked purchase bill. The bill and its entry stay; a mirrored entry takes them back. Safe for
-- existing data: every existing bill is simply not reversed.
alter table purchase_bill add column reversal_entry_id uuid;
alter table purchase_bill add column reversed_at timestamptz;
alter table purchase_bill add column reversed_by uuid references app_user(id);
alter table purchase_bill add column reversal_reason text;
alter table purchase_bill add constraint purchase_bill_reversal_fk foreign key (workspace_id, reversal_entry_id) references journal_entry (workspace_id, id);
alter table purchase_bill add constraint purchase_bill_reversal_complete
  check ((reversal_entry_id is null) = (reversed_at is null) and (reversal_entry_id is null) = (reversal_reason is null));

-- The same supplier number can be booked again after a reversal, and still only once at a time.
alter table purchase_bill drop constraint purchase_bill_workspace_id_supplier_id_supplier_reference_key;
create unique index purchase_bill_one_active on purchase_bill (workspace_id, supplier_id, supplier_reference) where reversal_entry_id is null;

-- Everything about a bill stays fixed. Two changes are allowed: reversing it once, and what the retention job erases.
create function purchase_bill_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' then
    if old.reversal_entry_id is null and new.reversal_entry_id is not null
       and only_changed(to_jsonb(old), to_jsonb(new), array['reversal_entry_id', 'reversed_at', 'reversed_by', 'reversal_reason']) then return new; end if;
    if retention_erasing()
       and only_changed(to_jsonb(old), to_jsonb(new), array['description', 'document_id', 'erased_at', 'reversal_reason'])
       and (old.reversal_reason is null) = (new.reversal_reason is null) then return new; end if;
  end if;
  raise exception 'append-only table purchase_bill: % is not allowed', tg_op using errcode = 'P0001';
end $$;
drop trigger purchase_bill_append_only on purchase_bill;
create trigger purchase_bill_append_only before update or delete on purchase_bill for each row execute function purchase_bill_guard();
