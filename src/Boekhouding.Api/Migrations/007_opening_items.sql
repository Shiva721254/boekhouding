-- Opening open items: unpaid customer and supplier invoices brought over from a previous system.
-- They post against 0990 Tussenrekening beginbalans (no VAT: it was already declared in the old system).

alter table sales_invoice drop constraint sales_invoice_kind_check;
alter table sales_invoice add constraint sales_invoice_kind_check check (kind in ('invoice', 'credit_note', 'opening_item'));

alter table number_series drop constraint number_series_kind_check;
alter table number_series add constraint number_series_kind_check check (kind in ('sales', 'opening'));

alter table purchase_bill add column kind text not null default 'bill' check (kind in ('bill', 'opening_item'));
alter table purchase_bill alter column expense_account_id drop not null;
alter table purchase_bill add constraint purchase_bill_expense_check check (kind = 'opening_item' or expense_account_id is not null);

-- The suspense account for every existing workspace (new workspaces get it from the default chart).
insert into account (workspace_id, code, name, type, system_role)
select id, '0990', 'Tussenrekening beginbalans', 'equity', 'opening_suspense' from workspace
on conflict do nothing;
