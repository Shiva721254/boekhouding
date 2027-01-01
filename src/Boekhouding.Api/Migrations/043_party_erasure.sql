-- 043: remove the details of a customer or supplier on request (GDPR, right to erasure). Expand-only.
-- The owner's request only marks the relation. The party_erasure job does the work, because API requests run as
-- boekhouding_app and may never erase (013). Who asked is in the audit log.
alter table party add column erase_requested_at timestamptz;
create index party_erase_requested on party (workspace_id) where erase_requested_at is not null and erased_at is null;
