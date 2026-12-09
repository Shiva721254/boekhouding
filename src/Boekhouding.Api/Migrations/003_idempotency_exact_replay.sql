-- A replayed response must be byte-identical to the original one.
-- jsonb normalises key order, so keep the stored response as json (text-preserving).
alter table idempotency_key alter column response type json using response::json;
