-- Invitation-only accounts (owner decision 2026-12-12). Tokens are stored as SHA-256 hashes; the link is shown once.
-- invitation: a workspace owner invites a bookkeeper or viewer. Workspace data, so protected by row-level security.
create table invitation (
  id uuid primary key default gen_random_uuid(),
  workspace_id uuid not null references workspace(id),
  email text not null,
  role text not null check (role in ('bookkeeper', 'viewer')),
  token_hash text not null unique,
  invited_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  expires_at timestamptz not null,
  accepted_at timestamptz,
  accepted_by uuid references app_user(id),
  withdrawn_at timestamptz
);
create index invitation_workspace on invitation (workspace_id, created_at desc);

alter table invitation enable row level security;
alter table invitation force row level security;
create policy workspace_isolation on invitation
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);

-- owner_invitation: an operator invites a new business owner, who creates a new workspace on acceptance. Not workspace data.
create table owner_invitation (
  id uuid primary key default gen_random_uuid(),
  email text not null,
  token_hash text not null unique,
  created_at timestamptz not null default now(),
  expires_at timestamptz not null,
  accepted_at timestamptz,
  accepted_by uuid references app_user(id),
  withdrawn_at timestamptz
);
