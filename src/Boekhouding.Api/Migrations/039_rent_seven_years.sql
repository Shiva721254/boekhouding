-- 039: records on 4100 Huisvestingskosten (rent) are kept 7 years again (owner's decision, 29 December 2026; undoes 034).
-- Rent is not a record on real estate by itself, and personal data may not be kept longer as a precaution. An account that
-- the owner set to 10 years by hand after 034 stays at 10. FORCE is lifted for this one update, as in 030.
alter table account no force row level security;
alter table audit_event no force row level security;
update account a set retention_years = 7
 where a.code = '4100' and a.retention_years = 10
   and coalesce((select e.data->>'to' from audit_event e
                  where e.workspace_id = a.workspace_id and e.action = 'account.retention_changed' and e.data->>'code' = '4100'
                    and e.created_at > (select applied_at from schema_migration where name = '034_rent_ten_years.sql')
                  order by e.created_at desc limit 1), '7') <> '10';
alter table audit_event force row level security;
alter table account force row level security;
