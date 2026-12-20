-- Partial credit notes: each credit-note line points at the line of the original invoice it corrects.
alter table sales_invoice_line add column credits_line_no int;
