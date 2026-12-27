-- 026: send a final quote by e-mail, through the same queue, job and daily limit as invoices. Expand-only: every existing
-- row is about an invoice. A message is about exactly one invoice or one quote.
alter table invoice_email alter column invoice_id drop not null;
alter table invoice_email add column quote_id uuid;
alter table invoice_email add constraint invoice_email_quote_fk foreign key (workspace_id, quote_id) references quote (workspace_id, id) on delete cascade;
alter table invoice_email drop constraint invoice_email_kind_check;
alter table invoice_email add constraint invoice_email_kind_check check (kind in ('invoice', 'reminder', 'quote'));
alter table invoice_email add constraint invoice_email_one_subject check ((kind = 'quote') = (quote_id is not null) and (invoice_id is null) = (quote_id is not null));
create index invoice_email_by_quote on invoice_email (workspace_id, quote_id, requested_at) where quote_id is not null;
create unique index invoice_email_one_pending_quote on invoice_email (workspace_id, quote_id) where status in ('queued', 'sending');

-- As in 021, and the retention job deletes the messages of a quote together with that quote.
create or replace function invoice_email_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'DELETE' and old.quote_id is not null and retention_erasing() then return old; end if;
  if tg_op = 'UPDATE' then
    if retention_erasing() and only_changed(to_jsonb(old), to_jsonb(new), array['recipient', 'reply_to']) then return new; end if;
    if old.finished_at is null
       and only_changed(to_jsonb(old), to_jsonb(new), array['status', 'attempts', 'next_try_at', 'failure', 'finished_at']) then return new; end if;
  end if;
  raise exception 'invoice_email is append-only' using errcode = 'P0001';
end $$;
