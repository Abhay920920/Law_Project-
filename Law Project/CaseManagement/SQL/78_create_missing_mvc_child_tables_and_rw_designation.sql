-- =============================================================================
-- Migration 78: Create Missing MVC Child Tables & Add RWDesignation Column
-- Target: Admin_Law (SQL Server 2012 Express compatible)
-- Safety: 100% additive, idempotent, zero destructive operations.
-- =============================================================================
SET NOCOUNT ON;

IF OBJECT_ID(N'dbo.MVC_CASE_RESPONDENTS', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[MVC_CASE_RESPONDENTS] (
        [RespondentID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        [CaseID] INT NOT NULL,
        [RespondentName] NVARCHAR(500) NOT NULL,
        [Remarks] NVARCHAR(MAX) NULL,
        [CreatedAt] DATETIME NULL DEFAULT (GETDATE())
    );
    CREATE INDEX [IX_MVC_CASE_RESPONDENTS_CaseID] ON [dbo].[MVC_CASE_RESPONDENTS]([CaseID]);
END;
GO

IF OBJECT_ID(N'dbo.MVC_CASE_OPPOSITE_VEHICLES', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[MVC_CASE_OPPOSITE_VEHICLES] (
        [OppositeVehicleID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        [CaseID] INT NOT NULL,
        [VehicleNo] NVARCHAR(50) NOT NULL
    );
    CREATE INDEX [IX_MVC_CASE_OPPOSITE_VEHICLES_CaseID] ON [dbo].[MVC_CASE_OPPOSITE_VEHICLES]([CaseID]);
END;
GO

IF OBJECT_ID(N'dbo.MVC_CASE_ADVERSE_DOCS', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[MVC_CASE_ADVERSE_DOCS] (
        [DocID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        [CaseID] INT NOT NULL,
        [DocName] NVARCHAR(MAX) NOT NULL,
        [PageCount] INT NULL
    );
    CREATE INDEX [IX_MVC_CASE_ADVERSE_DOCS_CaseID] ON [dbo].[MVC_CASE_ADVERSE_DOCS]([CaseID]);
END;
GO

IF OBJECT_ID(N'dbo.MVC_CASE_ADVERSE_RW', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.MVC_CASE_ADVERSE_RW', N'RWDesignation') IS NULL
BEGIN
    ALTER TABLE [dbo].[MVC_CASE_ADVERSE_RW]
    ADD [RWDesignation] NVARCHAR(200) NULL;
END;
GO
