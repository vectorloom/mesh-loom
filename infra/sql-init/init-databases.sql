-- Creates one database per data-owning service plus a least-privilege SQL login for each,
-- per docs/coding-standards.md ("Database per service, for real"): every service connects
-- with its own login, scoped to db_owner on its own database only — never the sa account.
-- Run once against the shared sqlserver container by the one-shot sql-init service in
-- infra/docker-compose.yml. Passwords here are local-only demo defaults (see README), not
-- real secrets — the same convention docker-compose.yml already uses for MSSQL_SA_PASSWORD.
--
-- CREATE DATABASE must be the only statement in its batch, and USE takes effect only for
-- the batches that follow it, so this script is split into GO-separated batches rather
-- than running as one.

IF DB_ID('InventoryDb') IS NULL
BEGIN
    CREATE DATABASE InventoryDb;
END;
GO

IF DB_ID('ShippingDb') IS NULL
BEGIN
    CREATE DATABASE ShippingDb;
END;
GO

IF DB_ID('OrdersDb') IS NULL
BEGIN
    CREATE DATABASE OrdersDb;
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = 'inventory_svc')
BEGIN
    CREATE LOGIN inventory_svc WITH PASSWORD = 'Inv3ntory!Local', CHECK_POLICY = OFF;
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = 'shipping_svc')
BEGIN
    CREATE LOGIN shipping_svc WITH PASSWORD = 'Sh1pping!Local', CHECK_POLICY = OFF;
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = 'orders_svc')
BEGIN
    CREATE LOGIN orders_svc WITH PASSWORD = 'Ord3rs!Local', CHECK_POLICY = OFF;
END;
GO

USE InventoryDb;
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = 'inventory_svc')
BEGIN
    CREATE USER inventory_svc FOR LOGIN inventory_svc;
    ALTER ROLE db_owner ADD MEMBER inventory_svc;
END;
GO

USE ShippingDb;
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = 'shipping_svc')
BEGIN
    CREATE USER shipping_svc FOR LOGIN shipping_svc;
    ALTER ROLE db_owner ADD MEMBER shipping_svc;
END;
GO

USE OrdersDb;
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = 'orders_svc')
BEGIN
    CREATE USER orders_svc FOR LOGIN orders_svc;
    ALTER ROLE db_owner ADD MEMBER orders_svc;
END;
GO
