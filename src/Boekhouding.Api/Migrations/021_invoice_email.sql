-- 021: send an issued invoice or credit note to the customer by e-mail. Expand-only.
-- The request only queues a row; the invoice_mail job sends it, so a slow mail server never blocks the screen and a
-- restart loses nothing. The row is also the proof of when the invoice was sent and to which address.
-- Answers must reach the business, not the no-reply sender: the owner sets this address before the first invoice is sent.
alter table workspace add column invoice_reply_to text not null default '';

create table invoice_email (
  workspace_id uuid not null,
  id uuid not null default gen_random_uuid(),
  invoice_id uuid not null,
  recipient text not null,
  reply_to text not null,
  status text not null default 'queued' check (status in ('queued', 'sending', 'sent', 'failed')),
  attempts int not null default 0,
  next_try_at timestamptz not null default now(),
  -- temporary: not delivered after every retry; refused: the server said no; unknown: may have been delivered.
  failure text check (failure in ('temporary', 'refused', 'unknown')),
  requested_by uuid not null references app_user(id),
  requested_at timestamptz not null default now(),
  finished_at timestamptz,
  primary key (workspace_id, id),
  foreign key (workspace_id, invoice_id) references sales_invoice (workspace_id, id),
  check ((status in ('sent', 'failed')) = (finished_at is not null)),
  check (status <> 'failed' or failure is not null)
);
create index invoice_email_by_invoice on invoice_email (workspace_id, invoice_id, requested_at);
-- One message at a time per invoice: a double click or a second user cannot send it twice.
create unique index invoice_email_one_pending on invoice_email (workspace_id, invoice_id) where status in ('queued', 'sending');

-- To whom and by whom never changes, and a finished row is final. The retention job may blank the two addresses (see 013).
create function invoice_email_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' then
    if retention_erasing() and only_changed(to_jsonb(old), to_jsonb(new), array['recipient', 'reply_to']) then return new; end if;
    if old.finished_at is null
       and only_changed(to_jsonb(old), to_jsonb(new), array['status', 'attempts', 'next_try_at', 'failure', 'finished_at']) then return new; end if;
  end if;
  raise exception 'invoice_email is append-only' using errcode = 'P0001';
end $$;
create trigger invoice_email_guard before update or delete on invoice_email for each row execute function invoice_email_guard();

alter table invoice_email enable row level security;
alter table invoice_email force row level security;
create policy workspace_isolation on invoice_email
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
grant select, insert, update, delete on invoice_email to boekhouding_app;
