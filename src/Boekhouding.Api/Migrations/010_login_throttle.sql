-- Failed-login counters. Keys are hashed (e-mail address, IP, user id), so the table holds no readable personal data.
create table auth_throttle (
  key text primary key,
  failures int not null default 0,
  window_start timestamptz not null default now(),
  locked_until timestamptz
);
