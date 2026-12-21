-- 017: the app's login role no longer needs BYPASSRLS (review finding 10 on PR #17).
-- Unrestricted paths now choose a workspace themselves (Db.ScopeAsync). One lookup cannot know the workspace yet:
-- accepting a member invitation starts from the token in the link. This policy lets a connection see exactly the one
-- invitation whose token hash it has set in app.invitation_token_hash, read-only. Permissive policies are OR-ed, so
-- workspace_isolation keeps working as before; writes still need app.workspace_id.
create policy invitation_by_token on invitation for select
  using (token_hash = nullif(current_setting('app.invitation_token_hash', true), ''));
