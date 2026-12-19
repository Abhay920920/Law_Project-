-- =============================================================================
-- Migration 77: Add SQL Server 2012-compatible ROWVERSION concurrency token
-- Target table: dbo.MVC_CASES
-- Safe, idempotent, fail-explicit:
--   - Throws explicitly if dbo.MVC_CASES does not exist.
--   - Throws explicitly if dbo.MVC_CASES.RowVersion exists with incompatible type.
--   - Does NOT alter ModifiedDate, UpdatedAt, or any existing business columns.
--   - Backward-compatible with older application binaries specifying column lists.
-- =============================================================================
SET NOCOUNT ON;

IF OBJECT_ID('dbo.MVC_CASES', 'U') IS NULL
BEGIN
    THROW 50077, 'Migration 77 failed: Required table dbo.MVC_CASES does not exist.', 1;
END

IF COL_LENGTH('dbo.MVC_CASES', 'RowVersion') IS NULL
BEGIN
    ALTER TABLE dbo.MVC_CASES ADD [RowVersion] ROWVERSION NOT NULL;
    PRINT 'SUCCESS: Added [RowVersion] ROWVERSION NOT NULL to dbo.MVC_CASES.';
END
ELSE
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM sys.columns c
        INNER JOIN sys.types t ON c.user_type_id = t.user_type_id
        WHERE c.object_id = OBJECT_ID('dbo.MVC_CASES')
          AND c.name = 'RowVersion'
          AND t.name = 'timestamp'
          AND c.max_length = 8
          AND c.is_nullable = 0
    )
    BEGIN
        THROW 50078, 'Migration 77 failed: Existing column dbo.MVC_CASES.[RowVersion] is incompatible (expected non-nullable ROWVERSION/TIMESTAMP(8)).', 1;
    END

    PRINT 'OK: Valid dbo.MVC_CASES.[RowVersion] ROWVERSION NOT NULL already installed; no changes applied.';
END
GO
