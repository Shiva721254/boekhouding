-- Row-level security as a second isolation layer between workspaces (the first is the workspace_id filter in every query).
-- Workspace requests run as the restricted role boekhouding_app with app.workspace_id set on the connection
-- (Db.ForWorkspace). Table owners and superusers bypass RLS, so migrations, sign-up and the seed are unaffected.
-- The role is created here without a password and cannot log in. In production, connect as a login role that is a
-- member of boekhouding_app; if the migrating user lacks CREATEROLE, create the role beforehand.
do $$
begin
  if not exists (select 1 from pg_roles where rolname = 'boekhouding_app') then
    create role boekhouding_app nologin nosuperuser nobypassrls;
  end if;
end $$;

grant usage on schema public to boekhouding_app;
grant select, insert, update, delete on all tables in schema public to boekhouding_app;
grant usage, select on all sequences in schema public to boekhouding_app;
alter default privileges in schema public grant select, insert, update, delete on tables to boekhouding_app;
alter default privileges in schema public grant usage, select on sequences to boekhouding_app;

-- Every table with a workspace_id, except membership (it links users to workspaces and is read before a workspace is chosen).
do $$
declare t text;
begin
  for t in
    select c.table_name from information_schema.columns c
      join information_schema.tables tb on tb.table_schema = c.table_schema and tb.table_name = c.table_name and tb.table_type = 'BASE TABLE'
     where c.table_schema = 'public' and c.column_name = 'workspace_id' and c.table_name <> 'membership'
  loop
    execute format('alter table %I enable row level security', t);
    execute format('alter table %I force row level security', t);
    execute format($p$create policy workspace_isolation on %I
                      using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
                      with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)$p$, t);
  end loop;
end $$;
