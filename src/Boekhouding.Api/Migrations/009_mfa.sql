-- Two-step login (TOTP). The secret is encrypted by the application (ASP.NET Core Data Protection) before it is stored.
create table user_mfa (
  user_id uuid primary key references app_user(id) on delete cascade,
  secret_protected text not null,
  enabled_at timestamptz,               -- null while the user is still setting it up
  last_step bigint not null default 0,  -- last accepted 30-second step: a code is accepted once
  created_at timestamptz not null default now()
);

create table mfa_recovery_code (
  user_id uuid not null references app_user(id) on delete cascade,
  code_hash text not null,
  used_at timestamptz,
  primary key (user_id, code_hash)
);

-- After a correct password: a short-lived challenge instead of a session.
create table mfa_challenge (
  token_hash text primary key,
  user_id uuid not null references app_user(id) on delete cascade,
  attempts int not null default 0,
  expires_at timestamptz not null
);
create index mfa_challenge_by_user on mfa_challenge (user_id);
