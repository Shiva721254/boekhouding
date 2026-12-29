-- 041: business assets bought before the administration started. They have no purchase bill: bill_id is then only the key of
-- the asset, and the asset has its own description, purchase date and opening entry. Expand-only for the previous version.
alter table fixed_asset
  add column description text check (length(description) between 1 and 200),
  add column bought_on date,
  add column opening_on date,
  add column depreciated_before numeric(19,2) not null default 0 check (depreciated_before >= 0 and depreciated_before <= cost - residual),
  add column opening_entry_id uuid,
  add column reversal_entry_id uuid,
  add column purchase_bill_id uuid generated always as (case when opening_entry_id is null then bill_id end) stored,
  add constraint fixed_asset_opening_complete check (
    (opening_entry_id is null and num_nonnulls(description, bought_on, opening_on, reversal_entry_id) = 0 and depreciated_before = 0)
    or (opening_entry_id is not null and num_nonnulls(description, bought_on, opening_on) = 3)),
  add foreign key (workspace_id, opening_entry_id) references journal_entry (workspace_id, id),
  add foreign key (workspace_id, reversal_entry_id) references journal_entry (workspace_id, id),
  add foreign key (workspace_id, purchase_bill_id) references purchase_bill (workspace_id, id);
-- An asset from a bill still points to that bill, through purchase_bill_id.
alter table fixed_asset drop constraint fixed_asset_workspace_id_bill_id_fkey;

-- An asset that was taken over by mistake is reversed, once; nothing else about an asset ever changes.
create function fixed_asset_guard() returns trigger language plpgsql as $$
begin
  if tg_op = 'UPDATE' and old.opening_entry_id is not null and old.reversal_entry_id is null and new.reversal_entry_id is not null
     and only_changed(to_jsonb(old), to_jsonb(new), array['reversal_entry_id', 'purchase_bill_id']) then return new; end if;
  raise exception 'fixed_asset is append-only' using errcode = 'P0001';
end $$;
drop trigger fixed_asset_append_only on fixed_asset;
create trigger fixed_asset_guard before update or delete on fixed_asset for each row execute function fixed_asset_guard();
