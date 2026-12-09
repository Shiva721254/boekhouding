-- 002: default payment terms per party (expand-only change, safe on existing data).
alter table party add column payment_terms_days int not null default 30 check (payment_terms_days between 0 and 365);
