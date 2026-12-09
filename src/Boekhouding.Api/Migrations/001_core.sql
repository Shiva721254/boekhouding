-- 001_core: identity, ledger, sales, purchases, banking, tax facts, audit, idempotency.
-- Money columns are numeric(19,2) (booked EUR). Quantities and unit prices use numeric(19,4).
-- Accounting dates are DATE; event timestamps are timestamptz (UTC).

create extension if not exists btree_gist;

-- ---------------------------------------------------------------- identity
create table app_user (
  id uuid primary key default gen_random_uuid(),
  email text not null unique,
  display_name text not null,
  password_hash text not null,
  created_at timestamptz not null default now()
);

create table user_session (
  token_hash text primary key,
  user_id uuid not null references app_user(id) on delete cascade,
  csrf_token text not null,
  expires_at timestamptz not null,
  created_at timestamptz not null default now()
);

create table workspace (
  id uuid primary key default gen_random_uuid(),
  name text not null,
  legal_name text not null,
  address_line text not null default '',
  postal_code text not null default '',
  city text not null default '',
  kvk_number text not null default '',
  vat_number text not null default '',
  iban text not null default '',
  timezone text not null default 'Europe/Amsterdam',
  vat_rounding text not null default 'per_invoice' check (vat_rounding in ('per_invoice', 'per_line')),
  vat_basis text not null default 'invoice' check (vat_basis in ('invoice')),
  created_at timestamptz not null default now()
);

create table membership (
  workspace_id uuid not null references workspace(id),
  user_id uuid not null references app_user(id),
  role text not null check (role in ('owner', 'bookkeeper', 'viewer')),
  created_at timestamptz not null default now(),
  primary key (workspace_id, user_id)
);

-- ---------------------------------------------------------------- ledger
create table account (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  code text not null,
  name text not null,
  type text not null check (type in ('asset', 'liability', 'equity', 'revenue', 'expense')),
  system_role text,
  is_active boolean not null default true,
  primary key (workspace_id, id),
  unique (workspace_id, code),
  unique (workspace_id, system_role)
);

create table fiscal_period (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  start_date date not null,
  end_date date not null,
  status text not null default 'open' check (status in ('open', 'reviewed', 'locked')),
  primary key (workspace_id, id),
  check (end_date >= start_date),
  exclude using gist (workspace_id with =, daterange(start_date, end_date, '[]') with &&)
);

create table journal_entry (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  entry_no bigint generated always as identity,
  posting_date date not null,
  period_id uuid not null,
  description text not null,
  source_type text not null,
  source_id uuid,
  event_key text not null,
  reverses_entry_id uuid,
  actor_id uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  unique (workspace_id, event_key),
  foreign key (workspace_id, period_id) references fiscal_period (workspace_id, id),
  foreign key (workspace_id, reverses_entry_id) references journal_entry (workspace_id, id)
);
create index journal_entry_by_date on journal_entry (workspace_id, posting_date, id);
create index journal_entry_by_source on journal_entry (workspace_id, source_type, source_id);

create table journal_line (
  workspace_id uuid not null,
  id uuid not null default gen_random_uuid(),
  entry_id uuid not null,
  line_no int not null,
  account_id uuid not null,
  debit numeric(19,2) not null default 0 check (debit >= 0),
  credit numeric(19,2) not null default 0 check (credit >= 0),
  party_id uuid,
  description text not null default '',
  primary key (workspace_id, id),
  unique (workspace_id, entry_id, line_no),
  check ((debit > 0 and credit = 0) or (credit > 0 and debit = 0)),
  foreign key (workspace_id, entry_id) references journal_entry (workspace_id, id),
  foreign key (workspace_id, account_id) references account (workspace_id, id)
);
create index journal_line_by_account on journal_line (workspace_id, account_id);

-- Posted ledger is append-only.
create function forbid_change() returns trigger language plpgsql as $$
begin
  raise exception 'append-only table %: % is not allowed', tg_table_name, tg_op using errcode = 'P0001';
end $$;
create trigger journal_entry_append_only before update or delete on journal_entry for each row execute function forbid_change();
create trigger journal_line_append_only before update or delete on journal_line for each row execute function forbid_change();

-- An entry can only be posted into an open period that contains its posting date.
create function check_entry_period() returns trigger language plpgsql as $$
declare p record;
begin
  select * into p from fiscal_period where workspace_id = new.workspace_id and id = new.period_id;
  if p.status <> 'open' then
    raise exception 'PERIOD_CLOSED: period % is %', p.start_date, p.status using errcode = 'P0002';
  end if;
  if new.posting_date < p.start_date or new.posting_date > p.end_date then
    raise exception 'posting date % outside period', new.posting_date using errcode = 'P0001';
  end if;
  return new;
end $$;
create trigger journal_entry_period before insert on journal_entry for each row execute function check_entry_period();

-- Every entry must balance and have at least two lines (checked at commit).
create function check_entry_balanced() returns trigger language plpgsql as $$
declare d numeric; c numeric; n int;
begin
  select coalesce(sum(debit),0), coalesce(sum(credit),0), count(*) into d, c, n
    from journal_line where workspace_id = new.workspace_id and entry_id = new.entry_id;
  if n < 2 or d <> c or d = 0 then
    raise exception 'UNBALANCED: entry % debit % credit % lines %', new.entry_id, d, c, n using errcode = 'P0003';
  end if;
  return null;
end $$;
create constraint trigger journal_line_balanced after insert on journal_line
  deferrable initially deferred for each row execute function check_entry_balanced();

-- An entry with no lines is also caught at commit.
create function check_entry_has_lines() returns trigger language plpgsql as $$
begin
  if not exists (select 1 from journal_line where workspace_id = new.workspace_id and entry_id = new.id) then
    raise exception 'UNBALANCED: entry % has no lines', new.id using errcode = 'P0003';
  end if;
  return null;
end $$;
create constraint trigger journal_entry_has_lines after insert on journal_entry
  deferrable initially deferred for each row execute function check_entry_has_lines();

-- ---------------------------------------------------------------- parties and documents
create table party (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  kind text not null check (kind in ('customer', 'supplier')),
  name text not null,
  address_line text not null default '',
  postal_code text not null default '',
  city text not null default '',
  country text not null default 'NL',
  kvk_number text not null default '',
  vat_number text not null default '',
  email text not null default '',
  created_at timestamptz not null default now(),
  primary key (workspace_id, id)
);

create table document (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  kind text not null check (kind in ('invoice_pdf', 'receipt', 'bank_statement')),
  file_name text not null,
  mime_type text not null,
  size_bytes int not null,
  sha256 text not null,
  content bytea not null,
  created_by uuid references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id)
);
create trigger document_append_only before update or delete on document for each row execute function forbid_change();

-- ---------------------------------------------------------------- sales
create table number_series (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  kind text not null check (kind in ('sales')),
  prefix text not null,
  next_number bigint not null default 1 check (next_number > 0),
  primary key (workspace_id, id),
  unique (workspace_id, kind, prefix)
);

create table sales_invoice (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  kind text not null default 'invoice' check (kind in ('invoice', 'credit_note')),
  status text not null default 'draft' check (status in ('draft', 'issued')),
  version int not null default 1,
  customer_id uuid not null,
  series_id uuid not null,
  number text,
  invoice_date date not null,
  supply_date date not null,
  due_date date not null,
  credits_invoice_id uuid,
  rounding_method text,
  net_total numeric(19,2) not null default 0,
  vat_total numeric(19,2) not null default 0,
  gross_total numeric(19,2) not null default 0,
  snapshot jsonb,
  journal_entry_id uuid,
  pdf_document_id uuid,
  issued_at timestamptz,
  issued_by uuid references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  unique (workspace_id, series_id, number),
  foreign key (workspace_id, customer_id) references party (workspace_id, id),
  foreign key (workspace_id, series_id) references number_series (workspace_id, id),
  foreign key (workspace_id, credits_invoice_id) references sales_invoice (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id),
  check (status = 'draft' or (number is not null and snapshot is not null and journal_entry_id is not null))
);

create table sales_invoice_line (
  workspace_id uuid not null,
  id uuid not null default gen_random_uuid(),
  invoice_id uuid not null,
  line_no int not null,
  description text not null,
  quantity numeric(19,4) not null,
  unit_price numeric(19,4) not null,
  vat_code text not null,
  net numeric(19,2) not null,
  vat numeric(19,2) not null,
  primary key (workspace_id, id),
  foreign key (workspace_id, invoice_id) references sales_invoice (workspace_id, id) on delete cascade
);

-- Issued invoices are frozen; only the PDF reference may be filled in once.
create function protect_issued_invoice() returns trigger language plpgsql as $$
begin
  if tg_op = 'DELETE' then
    if old.status = 'issued' then raise exception 'issued invoice cannot be deleted' using errcode = 'P0001'; end if;
    return old;
  end if;
  if old.status = 'issued' then
    if (to_jsonb(new) - 'pdf_document_id') <> (to_jsonb(old) - 'pdf_document_id')
       or (old.pdf_document_id is not null and new.pdf_document_id is distinct from old.pdf_document_id) then
      raise exception 'issued invoice % is immutable', old.number using errcode = 'P0001';
    end if;
  end if;
  return new;
end $$;
create trigger sales_invoice_protect before update or delete on sales_invoice for each row execute function protect_issued_invoice();

create function protect_issued_lines() returns trigger language plpgsql as $$
declare st text;
begin
  select status into st from sales_invoice
   where workspace_id = coalesce(new.workspace_id, old.workspace_id) and id = coalesce(new.invoice_id, old.invoice_id);
  if st = 'issued' then raise exception 'lines of an issued invoice are immutable' using errcode = 'P0001'; end if;
  return coalesce(new, old);
end $$;
create trigger sales_invoice_line_protect before insert or update or delete on sales_invoice_line for each row execute function protect_issued_lines();

-- ---------------------------------------------------------------- purchases
create table purchase_bill (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  supplier_id uuid not null,
  supplier_reference text not null,
  bill_date date not null,
  due_date date not null,
  description text not null,
  expense_account_id uuid not null,
  vat_code text not null,
  net numeric(19,2) not null,
  vat numeric(19,2) not null,
  gross numeric(19,2) not null,
  document_id uuid,
  journal_entry_id uuid not null,
  created_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  unique (workspace_id, supplier_id, supplier_reference),
  foreign key (workspace_id, supplier_id) references party (workspace_id, id),
  foreign key (workspace_id, expense_account_id) references account (workspace_id, id),
  foreign key (workspace_id, document_id) references document (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id)
);
create trigger purchase_bill_append_only before update or delete on purchase_bill for each row execute function forbid_change();

-- ---------------------------------------------------------------- tax facts
create table tax_fact (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  source_type text not null,
  source_id uuid not null,
  journal_entry_id uuid not null,
  tax_date date not null,
  vat_code text not null,
  rubric text not null,
  base numeric(19,2) not null,
  vat numeric(19,2) not null,
  rule_version text not null,
  primary key (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id)
);
create index tax_fact_by_date on tax_fact (workspace_id, tax_date);
create trigger tax_fact_append_only before update or delete on tax_fact for each row execute function forbid_change();

-- ---------------------------------------------------------------- banking
create table bank_account (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  name text not null,
  iban text not null,
  ledger_account_id uuid not null,
  primary key (workspace_id, id),
  unique (workspace_id, iban),
  foreign key (workspace_id, ledger_account_id) references account (workspace_id, id)
);

create table bank_import (
  workspace_id uuid not null references workspace(id),
  id uuid not null default gen_random_uuid(),
  bank_account_id uuid not null,
  file_name text not null,
  file_sha256 text not null,
  parser_version text not null,
  status text not null default 'preview' check (status in ('preview', 'committed')),
  raw_content text not null,
  row_count int not null,
  created_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  committed_at timestamptz,
  primary key (workspace_id, id),
  unique (workspace_id, bank_account_id, file_sha256),
  foreign key (workspace_id, bank_account_id) references bank_account (workspace_id, id)
);

create table bank_item (
  workspace_id uuid not null,
  id uuid not null default gen_random_uuid(),
  bank_account_id uuid not null,
  import_id uuid not null,
  row_no int not null,
  booking_date date not null,
  amount numeric(19,2) not null check (amount <> 0),
  counterparty_name text not null default '',
  counterparty_iban text not null default '',
  description text not null default '',
  bank_reference text not null default '',
  fingerprint text not null,
  review_status text not null check (review_status in ('posted', 'possible_duplicate', 'discarded')),
  duplicate_of uuid,
  journal_entry_id uuid,
  allocated_total numeric(19,2) not null default 0,
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  unique (workspace_id, import_id, row_no),
  foreign key (workspace_id, import_id) references bank_import (workspace_id, id),
  foreign key (workspace_id, bank_account_id) references bank_account (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id),
  check (allocated_total >= 0 and allocated_total <= abs(amount)),
  check (review_status <> 'posted' or journal_entry_id is not null)
);
create index bank_item_fingerprint on bank_item (workspace_id, bank_account_id, fingerprint);

create table allocation (
  workspace_id uuid not null,
  id uuid not null default gen_random_uuid(),
  bank_item_id uuid not null,
  invoice_id uuid not null,
  amount numeric(19,2) not null check (amount > 0),
  journal_entry_id uuid not null,
  reversal_entry_id uuid,
  reversed_at timestamptz,
  reversed_by uuid references app_user(id),
  reversal_reason text,
  created_by uuid not null references app_user(id),
  created_at timestamptz not null default now(),
  primary key (workspace_id, id),
  foreign key (workspace_id, bank_item_id) references bank_item (workspace_id, id),
  foreign key (workspace_id, invoice_id) references sales_invoice (workspace_id, id),
  foreign key (workspace_id, journal_entry_id) references journal_entry (workspace_id, id),
  foreign key (workspace_id, reversal_entry_id) references journal_entry (workspace_id, id)
);
create index allocation_by_item on allocation (workspace_id, bank_item_id);
create index allocation_by_invoice on allocation (workspace_id, invoice_id);

-- ---------------------------------------------------------------- audit and idempotency
create table audit_event (
  id bigint generated always as identity primary key,
  workspace_id uuid references workspace(id),
  actor_id uuid references app_user(id),
  action text not null,
  target_type text not null,
  target_id uuid,
  data jsonb not null default '{}',
  correlation_id text not null,
  created_at timestamptz not null default now()
);
create index audit_event_by_ws on audit_event (workspace_id, id);
create trigger audit_event_append_only before update or delete on audit_event for each row execute function forbid_change();

create table idempotency_key (
  workspace_id uuid not null references workspace(id),
  actor_id uuid not null references app_user(id),
  key text not null,
  operation text not null,
  request_hash text not null,
  status_code int not null,
  response jsonb not null,
  created_at timestamptz not null default now(),
  primary key (workspace_id, actor_id, key)
);
