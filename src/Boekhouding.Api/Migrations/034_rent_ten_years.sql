-- 034: records on 4100 Huisvestingskosten (rent) are kept 10 years, as for real estate (owner's decision, 27 December 2026).
-- Longer is always allowed; the owner can still change it per account. FORCE is lifted for this one update, as in 030.
alter table account no force row level security;
update account set retention_years = 10 where code = '4100';
alter table account force row level security;
