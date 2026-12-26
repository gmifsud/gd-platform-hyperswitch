-- Merchants whose new payments .NET takes. Deleting a row sends new payments to the Rust router again.
create table if not exists dotnet.merchant_rollout (
    merchant_id varchar(64) primary key,
    created_at  timestamp   not null default (now() at time zone 'utc')
);

-- For callers whose merchant is unknown, such as a browser with a publishable key.
create index if not exists payment_ownership_payment_id_index on dotnet.payment_ownership (payment_id);
