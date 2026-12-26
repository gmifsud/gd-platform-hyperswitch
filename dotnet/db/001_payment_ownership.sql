-- Records which payments the .NET router owns. The Rust router's tables are not changed.
-- Both routers read the same payment tables, so without this either could act on the other's payments.
create schema if not exists dotnet;

create table if not exists dotnet.payment_ownership (
    merchant_id varchar(64) not null,
    payment_id  varchar(64) not null,
    created_at  timestamp   not null default (now() at time zone 'utc'),
    primary key (merchant_id, payment_id)
);
