-- Background jobs: a run log (operations visibility) and per-invoice retry state for PDFs that failed at issue time.
create table job_run (
  id bigint generated always as identity primary key,
  job text not null,
  started_at timestamptz not null default now(),
  finished_at timestamptz,
  ok boolean,
  processed int not null default 0,
  failed int not null default 0,
  detail text
);
create index job_run_by_job on job_run (job, started_at desc);

create table pdf_retry (
  workspace_id uuid not null references workspace(id),
  invoice_id uuid not null,
  attempts int not null default 0,
  next_try_at timestamptz not null default now(),
  last_error text,
  primary key (workspace_id, invoice_id),
  foreign key (workspace_id, invoice_id) references sales_invoice (workspace_id, id)
);

-- Tenant data: same row-level security as the other workspace tables (migration 011).
alter table pdf_retry enable row level security;
alter table pdf_retry force row level security;
create policy workspace_isolation on pdf_retry
  using (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid)
  with check (workspace_id = nullif(current_setting('app.workspace_id', true), '')::uuid);
