-- 040: keep one purchase bill 10 years, for example a renovation, without marking its whole account. Expand-only: every
-- existing bill stays at 7 years. Only the term may change afterwards, and not once the bill is erased.
alter table purchase_bill add column retention_years int not null default 7 check (retention_years in (7, 10));
create or replace function purchase_bill_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' then
    if old.reversal_entry_id is null and new.reversal_entry_id is not null
       and only_changed(to_jsonb(old), to_jsonb(new), array['reversal_entry_id', 'reversed_at', 'reversed_by', 'reversal_reason']) then return new; end if;
    if old.erased_at is null and only_changed(to_jsonb(old), to_jsonb(new), array['retention_years']) then return new; end if;
    if retention_erasing()
       and only_changed(to_jsonb(old), to_jsonb(new), array['description', 'document_id', 'erased_at', 'reversal_reason'])
       and (old.reversal_reason is null) = (new.reversal_reason is null) then return new; end if;
  end if;
  raise exception 'append-only table purchase_bill: % is not allowed', tg_op using errcode = 'P0001';
end $$;
