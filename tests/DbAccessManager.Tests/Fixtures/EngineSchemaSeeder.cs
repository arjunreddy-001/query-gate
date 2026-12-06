using System.Data.Common;
using DbAccessManager.Data;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace DbAccessManager.Tests.Fixtures;

public static class EngineSchemaSeeder
{
    public static async Task SeedAsync(DatabaseEngine engine, string connectionString, CancellationToken ct = default)
    {
        switch (engine)
        {
            case DatabaseEngine.PostgreSql:
                await SeedPostgreSqlAsync(connectionString, ct);
                break;
            case DatabaseEngine.MySql:
            case DatabaseEngine.MariaDb:
                await SeedMySqlFamilyAsync(connectionString, ct);
                break;
            case DatabaseEngine.SqlServer:
                await SeedSqlServerAsync(connectionString, ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unsupported engine for seeding.");
        }
    }

    private static async Task SeedPostgreSqlAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            DROP VIEW IF EXISTS v_customer_orders;
            DROP PROCEDURE IF EXISTS sp_get_customer_summary(INT);
            DROP FUNCTION IF EXISTS fn_order_count(INT);
            DROP TABLE IF EXISTS orders;
            DROP TABLE IF EXISTS customers;
            DROP TABLE IF EXISTS products;
            DROP TABLE IF EXISTS scratch_writes;
            DROP TABLE IF EXISTS "public"."AppLogs";

            CREATE TABLE customers (
                id SERIAL PRIMARY KEY,
                full_name VARCHAR(100) NOT NULL,
                email VARCHAR(200) NOT NULL,
                phone VARCHAR(40) NOT NULL,
                ssn VARCHAR(20) NOT NULL,
                credit_card VARCHAR(32) NOT NULL,
                salary NUMERIC(12, 2) NOT NULL,
                is_vip BOOLEAN NOT NULL DEFAULT FALSE,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );

            CREATE TABLE orders (
                id SERIAL PRIMARY KEY,
                customer_id INT NOT NULL REFERENCES customers(id),
                status VARCHAR(30) NOT NULL,
                amount NUMERIC(10, 2) NOT NULL,
                notes TEXT NULL,
                payload BYTEA NULL,
                ordered_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );

            CREATE INDEX ix_orders_customer_status ON orders(customer_id, status);

            CREATE TABLE products (
                id SERIAL PRIMARY KEY,
                sku VARCHAR(40) NOT NULL UNIQUE,
                name VARCHAR(120) NOT NULL,
                price NUMERIC(10, 2) NOT NULL,
                stock INT NOT NULL
            );

            CREATE TABLE scratch_writes (
                id SERIAL PRIMARY KEY,
                label VARCHAR(100) NOT NULL,
                counter INT NOT NULL DEFAULT 0
            );

            CREATE TABLE "public"."AppLogs" (
                "Id" BIGSERIAL PRIMARY KEY,
                "Level" TEXT NOT NULL,
                "Message" TEXT NOT NULL
            );

            CREATE VIEW v_customer_orders AS
            SELECT c.id AS customer_id, c.full_name, o.id AS order_id, o.status, o.amount
            FROM customers c
            JOIN orders o ON o.customer_id = c.id;

            CREATE FUNCTION fn_order_count(p_customer_id INT) RETURNS INT AS $$
            DECLARE
                v_count INT;
            BEGIN
                SELECT COUNT(*) INTO v_count FROM orders WHERE customer_id = p_customer_id;
                RAISE NOTICE 'fn_order_count evaluated for customer %', p_customer_id;
                RETURN v_count;
            END;
            $$ LANGUAGE plpgsql;

            CREATE PROCEDURE sp_get_customer_summary(p_customer_id INT)
            LANGUAGE plpgsql
            AS $$
            BEGIN
                RAISE NOTICE 'Summary notice for customer %', p_customer_id;
            END;
            $$;

            INSERT INTO customers (full_name, email, phone, ssn, credit_card, salary, is_vip) VALUES
                ('Alice Johnson', 'alice.johnson@example.com', '555-010-1234', '123-45-6789', '4111-1111-1111-4242', 125000.00, TRUE),
                ('Bob Smith', 'bob.smith@example.com', '555-010-5678', '987-65-4321', '5500-0000-0000-9999', 92000.50, FALSE),
                ('Carol Davis', 'carol.davis@example.com', '555-010-9012', '456-78-9012', '3782-8224-6310-005', 110500.75, TRUE);

            INSERT INTO orders (customer_id, status, amount, notes, payload) VALUES
                (1, 'paid', 199.95, '{"channel":"web","priority":1}', E'\\xDEADBEEF'),
                (1, 'pending', 49.50, NULL, E'\\xCAFEBABE'),
                (2, 'paid', 320.00, '{"channel":"api","priority":2}', NULL),
                (3, 'cancelled', 15.00, '{"reason":"duplicate"}', NULL);

            INSERT INTO products (sku, name, price, stock) VALUES
                ('SKU-100', 'Enterprise Gateway License', 499.00, 25),
                ('SKU-200', 'Audit Retention Addon', 149.50, 100),
                ('SKU-300', 'Masking Compliance Pack', 299.00, 50);

            INSERT INTO scratch_writes (label, counter) VALUES
                ('seed-row-1', 10),
                ('seed-row-2', 20);

            INSERT INTO "public"."AppLogs" ("Level", "Message") VALUES
                ('Error', 'Sample database error'),
                ('Info', 'Workspace initialized');
            """;

        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task SeedMySqlFamilyAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            DROP VIEW IF EXISTS v_customer_orders;
            DROP PROCEDURE IF EXISTS sp_get_customer_summary;
            DROP TABLE IF EXISTS orders;
            DROP TABLE IF EXISTS customers;
            DROP TABLE IF EXISTS products;
            DROP TABLE IF EXISTS scratch_writes;

            CREATE TABLE customers (
                id INT AUTO_INCREMENT PRIMARY KEY,
                full_name VARCHAR(100) NOT NULL,
                email VARCHAR(200) NOT NULL,
                phone VARCHAR(40) NOT NULL,
                ssn VARCHAR(20) NOT NULL,
                credit_card VARCHAR(32) NOT NULL,
                salary DECIMAL(12, 2) NOT NULL,
                is_vip TINYINT(1) NOT NULL DEFAULT 0,
                created_at DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP
            );

            CREATE TABLE orders (
                id INT AUTO_INCREMENT PRIMARY KEY,
                customer_id INT NOT NULL,
                status VARCHAR(30) NOT NULL,
                amount DECIMAL(10, 2) NOT NULL,
                notes TEXT NULL,
                payload VARBINARY(64) NULL,
                ordered_at DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
                CONSTRAINT fk_orders_customer FOREIGN KEY (customer_id) REFERENCES customers(id),
                INDEX ix_orders_customer_status (customer_id, status)
            );

            CREATE TABLE products (
                id INT AUTO_INCREMENT PRIMARY KEY,
                sku VARCHAR(40) NOT NULL UNIQUE,
                name VARCHAR(120) NOT NULL,
                price DECIMAL(10, 2) NOT NULL,
                stock INT NOT NULL
            );

            CREATE TABLE scratch_writes (
                id INT AUTO_INCREMENT PRIMARY KEY,
                label VARCHAR(100) NOT NULL,
                counter INT NOT NULL DEFAULT 0
            );

            CREATE VIEW v_customer_orders AS
            SELECT c.id AS customer_id, c.full_name, o.id AS order_id, o.status, o.amount
            FROM customers c
            JOIN orders o ON o.customer_id = c.id;

            CREATE PROCEDURE sp_get_customer_summary(IN p_customer_id INT)
            BEGIN
                SELECT c.id, c.full_name, COUNT(o.id) AS order_count, COALESCE(SUM(o.amount), 0) AS total_amount
                FROM customers c
                LEFT JOIN orders o ON o.customer_id = c.id
                WHERE c.id = p_customer_id
                GROUP BY c.id, c.full_name;
            END;

            INSERT INTO customers (full_name, email, phone, ssn, credit_card, salary, is_vip) VALUES
                ('Alice Johnson', 'alice.johnson@example.com', '555-010-1234', '123-45-6789', '4111-1111-1111-4242', 125000.00, 1),
                ('Bob Smith', 'bob.smith@example.com', '555-010-5678', '987-65-4321', '5500-0000-0000-9999', 92000.50, 0),
                ('Carol Davis', 'carol.davis@example.com', '555-010-9012', '456-78-9012', '3782-8224-6310-005', 110500.75, 1);

            INSERT INTO orders (customer_id, status, amount, notes, payload) VALUES
                (1, 'paid', 199.95, '{"channel":"web","priority":1}', UNHEX('DEADBEEF')),
                (1, 'pending', 49.50, NULL, UNHEX('CAFEBABE')),
                (2, 'paid', 320.00, '{"channel":"api","priority":2}', NULL),
                (3, 'cancelled', 15.00, '{"reason":"duplicate"}', NULL);

            INSERT INTO products (sku, name, price, stock) VALUES
                ('SKU-100', 'Enterprise Gateway License', 499.00, 25),
                ('SKU-200', 'Audit Retention Addon', 149.50, 100),
                ('SKU-300', 'Masking Compliance Pack', 299.00, 50);

            INSERT INTO scratch_writes (label, counter) VALUES
                ('seed-row-1', 10),
                ('seed-row-2', 20);
            """;

        await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task SeedSqlServerAsync(string connectionString, CancellationToken ct)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        var targetDb = string.IsNullOrWhiteSpace(builder.InitialCatalog) ? "test_db" : builder.InitialCatalog;
        var masterBuilder = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" };

        await using (var masterConn = new SqlConnection(masterBuilder.ConnectionString))
        {
            await masterConn.OpenAsync(ct);
            await using var createDbCmd = masterConn.CreateCommand();
            createDbCmd.CommandTimeout = 60;
            createDbCmd.CommandText = $"""
                IF DB_ID(N'{targetDb.Replace("'", "''")}') IS NULL
                BEGIN
                    CREATE DATABASE [{targetDb.Replace("]", "]]")}];
                END
                """;
            await createDbCmd.ExecuteNonQueryAsync(ct);
        }

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string dropAndCreateTables = """
            IF OBJECT_ID('dbo.v_customer_orders', 'V') IS NOT NULL DROP VIEW dbo.v_customer_orders;
            IF OBJECT_ID('dbo.sp_get_customer_summary', 'P') IS NOT NULL DROP PROCEDURE dbo.sp_get_customer_summary;
            IF OBJECT_ID('dbo.orders', 'U') IS NOT NULL DROP TABLE dbo.orders;
            IF OBJECT_ID('dbo.customers', 'U') IS NOT NULL DROP TABLE dbo.customers;
            IF OBJECT_ID('dbo.products', 'U') IS NOT NULL DROP TABLE dbo.products;
            IF OBJECT_ID('dbo.scratch_writes', 'U') IS NOT NULL DROP TABLE dbo.scratch_writes;

            CREATE TABLE dbo.customers (
                id INT IDENTITY(1,1) PRIMARY KEY,
                full_name NVARCHAR(100) NOT NULL,
                email NVARCHAR(200) NOT NULL,
                phone NVARCHAR(40) NOT NULL,
                ssn NVARCHAR(20) NOT NULL,
                credit_card NVARCHAR(32) NOT NULL,
                salary DECIMAL(12, 2) NOT NULL,
                is_vip BIT NOT NULL DEFAULT 0,
                created_at DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME()
            );

            CREATE TABLE dbo.orders (
                id INT IDENTITY(1,1) PRIMARY KEY,
                customer_id INT NOT NULL CONSTRAINT fk_orders_customer REFERENCES dbo.customers(id),
                status NVARCHAR(30) NOT NULL,
                amount DECIMAL(10, 2) NOT NULL,
                notes NVARCHAR(MAX) NULL,
                payload VARBINARY(64) NULL,
                ordered_at DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME()
            );

            CREATE INDEX ix_orders_customer_status ON dbo.orders(customer_id, status);

            CREATE TABLE dbo.products (
                id INT IDENTITY(1,1) PRIMARY KEY,
                sku NVARCHAR(40) NOT NULL UNIQUE,
                name NVARCHAR(120) NOT NULL,
                price DECIMAL(10, 2) NOT NULL,
                stock INT NOT NULL
            );

            CREATE TABLE dbo.scratch_writes (
                id INT IDENTITY(1,1) PRIMARY KEY,
                label NVARCHAR(100) NOT NULL,
                counter INT NOT NULL DEFAULT 0
            );
            """;

        await using (var cmd = new SqlCommand(dropAndCreateTables, conn) { CommandTimeout = 60 })
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }

        const string createView = """
            CREATE VIEW dbo.v_customer_orders AS
            SELECT c.id AS customer_id, c.full_name, o.id AS order_id, o.status, o.amount
            FROM dbo.customers c
            JOIN dbo.orders o ON o.customer_id = c.id;
            """;
        await using (var cmd = new SqlCommand(createView, conn) { CommandTimeout = 60 })
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }

        const string createProc = """
            CREATE PROCEDURE dbo.sp_get_customer_summary
                @p_customer_id INT
            AS
            BEGIN
                SET NOCOUNT ON;
                PRINT CONCAT('Summary notice for customer ', @p_customer_id);
                SELECT c.id, c.full_name, COUNT(o.id) AS order_count, COALESCE(SUM(o.amount), 0) AS total_amount
                FROM dbo.customers c
                LEFT JOIN dbo.orders o ON o.customer_id = c.id
                WHERE c.id = @p_customer_id
                GROUP BY c.id, c.full_name;
            END;
            """;
        await using (var cmd = new SqlCommand(createProc, conn) { CommandTimeout = 60 })
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }

        const string insertData = """
            INSERT INTO dbo.customers (full_name, email, phone, ssn, credit_card, salary, is_vip) VALUES
                (N'Alice Johnson', N'alice.johnson@example.com', N'555-010-1234', N'123-45-6789', N'4111-1111-1111-4242', 125000.00, 1),
                (N'Bob Smith', N'bob.smith@example.com', N'555-010-5678', N'987-65-4321', N'5500-0000-0000-9999', 92000.50, 0),
                (N'Carol Davis', N'carol.davis@example.com', N'555-010-9012', N'456-78-9012', N'3782-8224-6310-005', 110500.75, 1);

            INSERT INTO dbo.orders (customer_id, status, amount, notes, payload) VALUES
                (1, N'paid', 199.95, N'{"channel":"web","priority":1}', 0xDEADBEEF),
                (1, N'pending', 49.50, NULL, 0xCAFEBABE),
                (2, N'paid', 320.00, N'{"channel":"api","priority":2}', NULL),
                (3, N'cancelled', 15.00, N'{"reason":"duplicate"}', NULL);

            INSERT INTO dbo.products (sku, name, price, stock) VALUES
                (N'SKU-100', N'Enterprise Gateway License', 499.00, 25),
                (N'SKU-200', N'Audit Retention Addon', 149.50, 100),
                (N'SKU-300', N'Masking Compliance Pack', 299.00, 50);

            INSERT INTO dbo.scratch_writes (label, counter) VALUES
                (N'seed-row-1', 10),
                (N'seed-row-2', 20);
            """;
        await using (var cmd = new SqlCommand(insertData, conn) { CommandTimeout = 60 })
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
