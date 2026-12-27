-- 035: the entry on the first day of the next year that moves the result (0900) and private withdrawals (0510) of a closed
-- year to equity (0500). Null as long as that has not been done. Expand-only.
alter table fiscal_year_close add column equity_entry_id uuid;
alter table fiscal_year_close add foreign key (workspace_id, equity_entry_id) references journal_entry (workspace_id, id);
