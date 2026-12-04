-- Baseline script for legacy databases that already contain the
-- accounts table (created by Chat.Server/Database/schema.sql).
-- Marks InitialCreate as applied WITHOUT recreating accounts, then
-- lets EF Core create only the missing messages table.
-- Usage: psql -d <db> -f baseline-legacy.sql
CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261203194436_InitialCreate', '8.0.11')
ON CONFLICT ("MigrationId") DO NOTHING;
