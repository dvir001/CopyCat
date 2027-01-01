-- database version 55
-- last-known server names so admin listings can display names for left servers with saved data

create table if not exists known_guilds (
    id         bigint primary key,
    name       text not null,
    updated_at timestamptz not null default now()
);

update info set schema_version = 55;