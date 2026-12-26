-- 022: a payment reminder for an overdue invoice, sent through the same queue as the invoice itself. Expand-only:
-- every existing row is an invoice message. The guard of 021 already refuses changes to the new columns.
alter table invoice_email add column kind text not null default 'invoice' check (kind in ('invoice', 'reminder'));
-- What the user confirmed as still owed. The job sends the reminder only if this is still the amount owed.
alter table invoice_email add column amount_due numeric(19,2) check (amount_due > 0);
alter table invoice_email add constraint invoice_email_reminder_amount check ((kind = 'reminder') = (amount_due is not null));
-- changed: the amount owed changed after the user confirmed, so nothing was sent.
alter table invoice_email drop constraint invoice_email_failure_check;
alter table invoice_email add constraint invoice_email_failure_check check (failure in ('temporary', 'refused', 'unknown', 'changed'));
