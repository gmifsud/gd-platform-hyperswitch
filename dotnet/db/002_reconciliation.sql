-- When to ask the processor about a payment that has not settled, or that has a refund that has not settled. Null means never.
alter table dotnet.payment_ownership add column if not exists next_check_at timestamp;

create index if not exists payment_ownership_next_check_at_index on dotnet.payment_ownership (next_check_at) where next_check_at is not null;

-- Payments that were already waiting when this column was added.
update dotnet.payment_ownership o set next_check_at = now() at time zone 'utc'
where next_check_at is null and (
    exists (select 1 from payment_intent i where i.merchant_id = o.merchant_id and i.payment_id = o.payment_id and i.status = 'processing')
    or exists (select 1 from refund r where r.merchant_id = o.merchant_id and r.payment_id = o.payment_id and r.refund_status = 'pending'));
