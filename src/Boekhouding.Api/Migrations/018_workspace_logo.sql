-- 018: a logo per workspace, printed top right on new invoice PDFs. Expand-only.
-- The logo is a document (append-only, like every stored file). A new logo is a new document; the workspace points
-- at the current one. An issued invoice records the logo it was issued with in its snapshot, so changing or removing
-- the logo later never changes an invoice that was already issued.
alter table document drop constraint document_kind_check;
alter table document add constraint document_kind_check check (kind in ('invoice_pdf', 'receipt', 'bank_statement', 'logo'));

alter table workspace add column logo_document_id uuid;
alter table workspace add constraint workspace_logo_fk
  foreign key (id, logo_document_id) references document (workspace_id, id);
