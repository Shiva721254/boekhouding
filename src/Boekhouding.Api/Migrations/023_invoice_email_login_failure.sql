-- 023: a failed sign-in at the mail server gets its own failure value, so the screen can say "check the mailbox
-- password" instead of "the mail server was not reachable". Expand-only: old rows keep their values.
alter table invoice_email drop constraint invoice_email_failure_check;
alter table invoice_email add constraint invoice_email_failure_check check (failure in ('temporary', 'refused', 'unknown', 'changed', 'login'));
