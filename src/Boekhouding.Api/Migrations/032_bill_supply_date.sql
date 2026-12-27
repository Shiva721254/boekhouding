-- 032: the delivery date of a purchase from abroad or with reverse-charged VAT. It decides the VAT period. Expand-only.
alter table purchase_bill add column supply_date date;
