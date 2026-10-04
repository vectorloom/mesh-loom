-- Creates one database per data-owning service plus a least-privilege SQL login for each,
-- per docs/coding-standards.md ("Database per service, for real"): every service connects
-- with its own login, scoped to db_owner on its own database only — never the sa account.
-- Run once against the shared sqlserver container by the one-shot sql-init service in
-- infra/docker-compose.yml. The login passwords are sqlcmd scripting variables
-- (ORDERS_SVC_PASSWORD etc., referenced below in sqlcmd variable syntax), passed by the
-- sql-init service with -v from the gitignored infra/.env -- no password literal lives in
-- this file (docs/coding-standards.md, "No secrets ... are ever committed"). A value must
-- not contain a single quote (it's substituted inside a T-SQL string literal) or a semicolon
-- (it's also embedded in each service's connection string).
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

-- Milestone 5: the Storefront's customer accounts (ASP.NET Core Identity).
IF DB_ID('StorefrontIdentity') IS NULL
BEGIN
    CREATE DATABASE StorefrontIdentity;
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = 'inventory_svc')
BEGIN
    CREATE LOGIN inventory_svc WITH PASSWORD = '$(INVENTORY_SVC_PASSWORD)', CHECK_POLICY = OFF;
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = 'shipping_svc')
BEGIN
    CREATE LOGIN shipping_svc WITH PASSWORD = '$(SHIPPING_SVC_PASSWORD)', CHECK_POLICY = OFF;
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = 'orders_svc')
BEGIN
    CREATE LOGIN orders_svc WITH PASSWORD = '$(ORDERS_SVC_PASSWORD)', CHECK_POLICY = OFF;
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = 'storefront_svc')
BEGIN
    CREATE LOGIN storefront_svc WITH PASSWORD = '$(STOREFRONT_SVC_PASSWORD)', CHECK_POLICY = OFF;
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

USE StorefrontIdentity;
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = 'storefront_svc')
BEGIN
    CREATE USER storefront_svc FOR LOGIN storefront_svc;
    ALTER ROLE db_owner ADD MEMBER storefront_svc;
END;
GO
