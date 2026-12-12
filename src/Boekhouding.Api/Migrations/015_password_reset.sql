-- Forgot password (owner decision 2026-12-12). Only a SHA-256 hash of the link token is stored; a link works once, 30 minutes.
-- Belongs to a user, not to a workspace, so no row-level security (like user_session).
create table password_reset (
  id uuid primary key default gen_random_uuid(),
  user_id uuid not null references app_user(id) on delete cascade,
  token_hash text not null unique,
  created_at timestamptz not null default now(),
  expires_at timestamptz not null,
  used_at timestamptz
);
create index password_reset_user on password_reset (user_id, created_at desc);
