-- 025: the customer's answer to a quote, and the draft invoice made from an accepted quote. Expand-only.
-- The answer can be corrected until there is an invoice. When that draft invoice is deleted, the quote is free again.
alter table quote drop constraint quote_status_check;
alter table quote add constraint quote_status_check check (status in ('draft', 'final', 'accepted', 'declined'));
alter table quote add column decided_at timestamptz;
alter table quote add column decided_by uuid references app_user(id);
alter table quote add column invoice_id uuid;
alter table quote add constraint quote_decided check ((status in ('accepted', 'declined')) = (decided_at is not null));
alter table quote add constraint quote_invoice_accepted check (invoice_id is null or status = 'accepted');
alter table quote add constraint quote_one_invoice unique (workspace_id, invoice_id);
alter table quote add constraint quote_invoice_fk foreign key (workspace_id, invoice_id)
  references sales_invoice (workspace_id, id) on delete set null (invoice_id);

-- Number, customer, dates, amounts and snapshot of a final quote still never change.
create or replace function quote_guard() returns trigger language plpgsql as $$
begin
  if old.status = 'draft' or (tg_op = 'DELETE' and retention_erasing()) then return coalesce(new, old); end if;
  if tg_op = 'UPDATE' and new.status <> 'draft' then
    if old.invoice_id is null
       and only_changed(to_jsonb(old), to_jsonb(new), array['status', 'decided_at', 'decided_by', 'invoice_id', 'version']) then return new; end if;
    -- The link disappears only together with the deleted draft invoice.
    if new.invoice_id is null and only_changed(to_jsonb(old), to_jsonb(new), array['invoice_id'])
       and not exists (select 1 from sales_invoice where workspace_id = old.workspace_id and id = old.invoice_id) then return new; end if;
  end if;
  raise exception 'quote % is final', old.number using errcode = 'P0001';
end $$;
