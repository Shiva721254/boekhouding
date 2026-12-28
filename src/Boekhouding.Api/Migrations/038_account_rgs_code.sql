-- 038: optional RGS reference code (Referentie Grootboekschema) per account. Expand-only. It is a label for the
-- bookkeeper's software: no posting or report depends on it, so it may change at any time, also on a system account.
alter table account add column rgs_code text;
alter table account add constraint account_rgs_code_format check (rgs_code ~ '^[BW][A-Za-z0-9]{3,20}$');
create or replace function account_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'DELETE' or not only_changed(to_jsonb(old), to_jsonb(new), array['name', 'is_active', 'retention_years', 'rgs_code']) then
    raise exception 'account %: only name, status, retention and RGS code can change', old.code using errcode = 'P0001';
  end if;
  return new;
end $$;
