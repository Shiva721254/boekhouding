-- 020: users manage their own ledger accounts. What an account means never changes once it exists: code, type and
-- system role are fixed and accounts are never deleted, because posted lines and closed years refer to them.
create function account_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'DELETE' or not only_changed(to_jsonb(old), to_jsonb(new), array['name', 'is_active', 'retention_years']) then
    raise exception 'account %: only name, status and retention can change', old.code using errcode = 'P0001';
  end if;
  return new;
end $$;
create trigger account_guard before update or delete on account for each row execute function account_guard();
-- The posting paths look up system accounts by role, so these always stay in use.
alter table account add constraint account_system_active check (is_active or system_role is null);
