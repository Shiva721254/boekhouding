-- 037: own turnover accounts (8xxx). Expand-only. A line remembers the account the user chose; empty means 8000, the
-- default turnover account. Turnover still only comes from invoices, so every euro of it has its VAT facts.
alter table sales_invoice_line add column revenue_account_id uuid;
alter table sales_invoice_line add constraint sales_invoice_line_revenue_account_fk foreign key (workspace_id, revenue_account_id) references account (workspace_id, id);
alter table quote_line add column revenue_account_id uuid;
alter table quote_line add constraint quote_line_revenue_account_fk foreign key (workspace_id, revenue_account_id) references account (workspace_id, id);
alter table product add column revenue_account_id uuid;
alter table product add constraint product_revenue_account_fk foreign key (workspace_id, revenue_account_id) references account (workspace_id, id);
