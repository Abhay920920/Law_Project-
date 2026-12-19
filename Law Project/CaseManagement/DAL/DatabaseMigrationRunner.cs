using System;
using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace MVCCaseManagement.DAL
{
    /// <summary>
    /// Versioned database migration runner with distributed application locking (sp_getapplock).
    /// Eliminates slow startup schema introspection by recording executed migrations in SCHEMA_MIGRATIONS.
    /// </summary>
    public static class DatabaseMigrationRunner
    {
        public static void RunMigrations(DBHelper db, ILogger logger)
        {
            var stopwatch = Stopwatch.StartNew();
            logger.LogInformation("Checking database schema migrations...");

            try
            {
                using var conn = db.GetConnection();
                conn.Open();

                // 1. Ensure SCHEMA_MIGRATIONS tracking table exists
                string ensureTableSql = @"
                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 'SCHEMA_MIGRATIONS')
                    BEGIN
                        CREATE TABLE SCHEMA_MIGRATIONS (
                            MigrationID NVARCHAR(200) PRIMARY KEY,
                            Description NVARCHAR(500) NOT NULL,
                            AppliedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                            ExecutionTimeMs INT NOT NULL
                        );
                    END";

                using (var cmd = new SqlCommand(ensureTableSql, conn))
                {
                    cmd.ExecuteNonQuery();
                }

                // 2. Acquire distributed application lock to prevent multi-instance race conditions
                bool lockAcquired = false;
                try
                {
                    using (var lockCmd = new SqlCommand("sp_getapplock", conn))
                    {
                        lockCmd.CommandType = CommandType.StoredProcedure;
                        lockCmd.Parameters.AddWithValue("@Resource", "LawProject_Database_Migration_Lock");
                        lockCmd.Parameters.AddWithValue("@LockMode", "Exclusive");
                        lockCmd.Parameters.AddWithValue("@LockOwner", "Session");
                        lockCmd.Parameters.AddWithValue("@LockTimeout", 15000); // 15 seconds

                        var returnParam = lockCmd.Parameters.Add("@Result", SqlDbType.Int);
                        returnParam.Direction = ParameterDirection.ReturnValue;

                        lockCmd.ExecuteNonQuery();
                        int lockResult = (int)returnParam.Value;
                        lockAcquired = lockResult >= 0; // 0 = granted, 1 = granted after waiting
                    }

                    if (!lockAcquired)
                    {
                        logger.LogWarning("Another application instance is currently executing database migrations. Skipping migration check on this instance.");
                        return;
                    }

                    // 3. Check if baseline migration has already executed
                    const string baselineMigrationId = "V1_0_0_Baseline_Schema_Hardening";
                    bool isBaselineApplied = false;

                    using (var checkCmd = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = baselineMigrationId });
                        int count = (int)(checkCmd.ExecuteScalar() ?? 0);
                        isBaselineApplied = count > 0;
                    }

                    if (!isBaselineApplied)
                    {
                        logger.LogInformation("Executing baseline schema migrations (DBMigration.EnsureAll)...");
                        var baselineTimer = Stopwatch.StartNew();

                        DBMigration.EnsureAll(db);

                        baselineTimer.Stop();

                        // Record completion in SCHEMA_MIGRATIONS
                        string recordSql = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";

                        using (var recordCmd = new SqlCommand(recordSql, conn))
                        {
                            recordCmd.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = baselineMigrationId });
                            recordCmd.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Complete baseline schema checks, tables, and column hardening" });
                            recordCmd.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)baselineTimer.ElapsedMilliseconds });
                            recordCmd.ExecuteNonQuery();
                        }

                        logger.LogInformation("Baseline schema migration completed and recorded in {Elapsed}ms.", baselineTimer.ElapsedMilliseconds);
                    }
                    else
                    {
                        logger.LogInformation("Database schema is up to date ({MigrationId} verified in {Elapsed}ms). Skipping schema introspection.",
                            baselineMigrationId, stopwatch.ElapsedMilliseconds);
                    }

                    // 4. Versioned Migration: V1_1_0_MVC_LiveECourts_Status_Columns
                    const string v1_1_0_LiveECourtsMigrationId = "V1_1_0_MVC_LiveECourts_Status_Columns";
                    bool isV110Applied = false;
                    using (var checkCmd2 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd2.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_0_LiveECourtsMigrationId });
                        isV110Applied = (int)(checkCmd2.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV110Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_1_0_LiveECourtsMigrationId);
                        var migTimer = Stopwatch.StartNew();

                        string alterSql = @"
                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'MVC_CASES' AND COLUMN_NAME = 'CaseStatus')
                                ALTER TABLE MVC_CASES ADD CaseStatus NVARCHAR(100) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'MVC_CASES' AND COLUMN_NAME = 'CourtHall')
                                ALTER TABLE MVC_CASES ADD CourtHall NVARCHAR(150) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'MVC_CASES' AND COLUMN_NAME = 'CNRNumber')
                                ALTER TABLE MVC_CASES ADD CNRNumber NVARCHAR(16) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'MVC_CASES' AND COLUMN_NAME = 'EstCode')
                                ALTER TABLE MVC_CASES ADD EstCode NVARCHAR(50) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'MVC_CASES' AND COLUMN_NAME = 'CaseTypeCode')
                                ALTER TABLE MVC_CASES ADD CaseTypeCode NVARCHAR(50) NULL;
                        ";
                        using (var alterCmd = new SqlCommand(alterSql, conn))
                        {
                            alterCmd.ExecuteNonQuery();
                        }

                        migTimer.Stop();

                        string recordSql2 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd2 = new SqlCommand(recordSql2, conn))
                        {
                            recordCmd2.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_0_LiveECourtsMigrationId });
                            recordCmd2.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Add CaseStatus, CourtHall, CNRNumber, EstCode to MVC_CASES for live NAPIX court synchronization" });
                            recordCmd2.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer.ElapsedMilliseconds });
                            recordCmd2.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_1_0_LiveECourtsMigrationId, migTimer.ElapsedMilliseconds);
                    }

                    // 5. Versioned Migration: V1_1_1_MVC_ModifiedDate_Column
                    const string v1_1_1_ModifiedDateMigrationId = "V1_1_1_MVC_ModifiedDate_Column";
                    bool isV111Applied = false;
                    using (var checkCmd3 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd3.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_1_ModifiedDateMigrationId });
                        isV111Applied = (int)(checkCmd3.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV111Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_1_1_ModifiedDateMigrationId);
                        var migTimer2 = Stopwatch.StartNew();

                        string alterSql2 = @"
                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'MVC_CASES' AND COLUMN_NAME = 'ModifiedDate')
                                ALTER TABLE MVC_CASES ADD ModifiedDate DATETIME NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'MVC_CASES' AND COLUMN_NAME = 'ModifiedBy')
                                ALTER TABLE MVC_CASES ADD ModifiedBy INT NULL;
                        ";
                        using (var alterCmd2 = new SqlCommand(alterSql2, conn))
                        {
                            alterCmd2.ExecuteNonQuery();
                        }

                        migTimer2.Stop();

                        string recordSql3 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd3 = new SqlCommand(recordSql3, conn))
                        {
                            recordCmd3.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_1_ModifiedDateMigrationId });
                            recordCmd3.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Add ModifiedDate and ModifiedBy columns to MVC_CASES" });
                            recordCmd3.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer2.ElapsedMilliseconds });
                            recordCmd3.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_1_1_ModifiedDateMigrationId, migTimer2.ElapsedMilliseconds);
                    }

                    // 6. Versioned Migration: V1_1_2_Add_Dy_CLO_And_LO_Roles_And_Users
                    const string v1_1_2_DyCloLoMigrationId = "V1_1_2_Add_Dy_CLO_And_LO_Roles_And_Users";
                    bool isV112Applied = false;
                    using (var checkCmd4 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd4.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_2_DyCloLoMigrationId });
                        isV112Applied = (int)(checkCmd4.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV112Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_1_2_DyCloLoMigrationId);
                        var migTimer3 = Stopwatch.StartNew();

                        string seedSql = @"
                            IF NOT EXISTS (SELECT 1 FROM ROLE_MASTER WHERE RoleName = 'LO')
                                INSERT INTO ROLE_MASTER (RoleName, IsActive) VALUES ('LO', 1);

                            IF NOT EXISTS (SELECT 1 FROM ROLE_MASTER WHERE RoleName = 'Dy CLO')
                                INSERT INTO ROLE_MASTER (RoleName, IsActive) VALUES ('Dy CLO', 1);

                            DECLARE @LoRoleID INT = (SELECT RoleID FROM ROLE_MASTER WHERE RoleName = 'LO');
                            DECLARE @DyCloRoleID INT = (SELECT RoleID FROM ROLE_MASTER WHERE RoleName = 'Dy CLO');
                            DECLARE @DefaultPasswordHash NVARCHAR(256) = '8D969EEF6ECAD3C29A3A629280E686CF0C3F5D5A86AFF3CA12020C923ADC6C92';

                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'dy_clo')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('dy_clo', @DefaultPasswordHash, 'Deputy Chief Law Officer', 'dyclo@nwkrtc.in', '9876543210', @DyCloRoleID, 5, 1, GETDATE());

                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'dyclo')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('dyclo', @DefaultPasswordHash, 'Deputy Chief Law Officer', 'dyclo@nwkrtc.in', '9876543210', @DyCloRoleID, 5, 1, GETDATE());

                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'lo')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('lo', @DefaultPasswordHash, 'Law Officer', 'lo@nwkrtc.in', '9876543211', @LoRoleID, 5, 1, GETDATE());
                        ";
                        using (var seedCmd = new SqlCommand(seedSql, conn))
                        {
                            seedCmd.ExecuteNonQuery();
                        }

                        migTimer3.Stop();

                        string recordSql4 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd4 = new SqlCommand(recordSql4, conn))
                        {
                            recordCmd4.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_2_DyCloLoMigrationId });
                            recordCmd4.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Add LO and Dy CLO roles to ROLE_MASTER and seed users dy_clo, dyclo, and lo" });
                            recordCmd4.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer3.ElapsedMilliseconds });
                            recordCmd4.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_1_2_DyCloLoMigrationId, migTimer3.ElapsedMilliseconds);
                    }

                    // 7. Versioned Migration: V1_1_3_Role_Action_Columns_LO_DyCLO_CLO_MD
                    const string v1_1_3_RoleActionMigrationId = "V1_1_3_Role_Action_Columns_LO_DyCLO_CLO_MD";
                    bool isV113Applied = false;
                    using (var checkCmd5 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd5.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_3_RoleActionMigrationId });
                        isV113Applied = (int)(checkCmd5.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV113Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_1_3_RoleActionMigrationId);
                        var migTimer4 = Stopwatch.StartNew();

                        string alterRoleColumnsSql = @"
                            -- APPEAL_DETAILS: per-role action columns
                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'ActionTaken_LO')
                                ALTER TABLE APPEAL_DETAILS ADD ActionTaken_LO NVARCHAR(100) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'ApprovalDate_LO')
                                ALTER TABLE APPEAL_DETAILS ADD ApprovalDate_LO DATE NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'Opinion_LO')
                                ALTER TABLE APPEAL_DETAILS ADD Opinion_LO NVARCHAR(MAX) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'ActionTaken_DyCLO')
                                ALTER TABLE APPEAL_DETAILS ADD ActionTaken_DyCLO NVARCHAR(100) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'ApprovalDate_DyCLO')
                                ALTER TABLE APPEAL_DETAILS ADD ApprovalDate_DyCLO DATE NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'Opinion_DyCLO')
                                ALTER TABLE APPEAL_DETAILS ADD Opinion_DyCLO NVARCHAR(MAX) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'ActionTaken_CLO')
                                ALTER TABLE APPEAL_DETAILS ADD ActionTaken_CLO NVARCHAR(100) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'ApprovalDate_CLO')
                                ALTER TABLE APPEAL_DETAILS ADD ApprovalDate_CLO DATE NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'ActionTaken_MD')
                                ALTER TABLE APPEAL_DETAILS ADD ActionTaken_MD NVARCHAR(100) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'ApprovalDate_MD')
                                ALTER TABLE APPEAL_DETAILS ADD ApprovalDate_MD DATE NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'APPEAL_DETAILS' AND COLUMN_NAME = 'Opinion_MD')
                                ALTER TABLE APPEAL_DETAILS ADD Opinion_MD NVARCHAR(MAX) NULL;

                            -- LABOUR_CASES: per-role action columns
                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'LABOUR_CASES' AND COLUMN_NAME = 'ActionTaken_LO')
                                ALTER TABLE LABOUR_CASES ADD ActionTaken_LO NVARCHAR(100) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'LABOUR_CASES' AND COLUMN_NAME = 'ApprovalDate_LO')
                                ALTER TABLE LABOUR_CASES ADD ApprovalDate_LO DATE NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'LABOUR_CASES' AND COLUMN_NAME = 'ActionTaken_DyCLO')
                                ALTER TABLE LABOUR_CASES ADD ActionTaken_DyCLO NVARCHAR(100) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'LABOUR_CASES' AND COLUMN_NAME = 'ApprovalDate_DyCLO')
                                ALTER TABLE LABOUR_CASES ADD ApprovalDate_DyCLO DATE NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'LABOUR_CASES' AND COLUMN_NAME = 'Opinion_DyCLO')
                                ALTER TABLE LABOUR_CASES ADD Opinion_DyCLO NVARCHAR(MAX) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'LABOUR_CASES' AND COLUMN_NAME = 'ActionTaken_CLO')
                                ALTER TABLE LABOUR_CASES ADD ActionTaken_CLO NVARCHAR(100) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'LABOUR_CASES' AND COLUMN_NAME = 'ApprovalDate_CLO')
                                ALTER TABLE LABOUR_CASES ADD ApprovalDate_CLO DATE NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'LABOUR_CASES' AND COLUMN_NAME = 'ActionTaken_MD')
                                ALTER TABLE LABOUR_CASES ADD ActionTaken_MD NVARCHAR(100) NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'LABOUR_CASES' AND COLUMN_NAME = 'ApprovalDate_MD')
                                ALTER TABLE LABOUR_CASES ADD ApprovalDate_MD DATE NULL;

                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'LABOUR_CASES' AND COLUMN_NAME = 'Opinion_MD')
                                ALTER TABLE LABOUR_CASES ADD Opinion_MD NVARCHAR(MAX) NULL;
                        ";

                        using (var alterCmd = new SqlCommand(alterRoleColumnsSql, conn))
                        {
                            alterCmd.ExecuteNonQuery();
                        }

                        migTimer4.Stop();

                        string recordSql5 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd5 = new SqlCommand(recordSql5, conn))
                        {
                            recordCmd5.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_3_RoleActionMigrationId });
                            recordCmd5.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Add per-role action columns for LO, DyCLO, CLO, MD to APPEAL_DETAILS and LABOUR_CASES" });
                            recordCmd5.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer4.ElapsedMilliseconds });
                            recordCmd5.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_1_3_RoleActionMigrationId, migTimer4.ElapsedMilliseconds);
                    }

                    // 7. Versioned Migration: V1_1_4_Dual_Napix_App_Quota_Tracking
                    const string v1_1_4_DualNapixMigrationId = "V1_1_4_Dual_Napix_App_Quota_Tracking";
                    bool isV114Applied = false;
                    using (var checkCmd5 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd5.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_4_DualNapixMigrationId });
                        isV114Applied = (int)(checkCmd5.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV114Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_1_4_DualNapixMigrationId);
                        var migTimer5 = Stopwatch.StartNew();

                        string dualNapixSql = @"
                            IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'NAPIX_API_CALLS')
                            BEGIN
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.NAPIX_API_CALLS') AND name = 'Module')
                                    ALTER TABLE dbo.NAPIX_API_CALLS ADD Module NVARCHAR(20) NOT NULL DEFAULT 'MVC';

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_NAPIX_API_CALLS_Module_Hour')
                                    CREATE NONCLUSTERED INDEX IX_NAPIX_API_CALLS_Module_Hour
                                        ON dbo.NAPIX_API_CALLS (Module, CalledAt) INCLUDE (Endpoint, IsSuccess);
                            END
                        ";

                        using (var alterCmd = new SqlCommand(dualNapixSql, conn))
                        {
                            alterCmd.ExecuteNonQuery();
                        }

                        string dropSummarySpSql = "IF OBJECT_ID('dbo.usp_GetNapixQuotaSummary', 'P') IS NOT NULL DROP PROCEDURE dbo.usp_GetNapixQuotaSummary;";
                        using (var dropCmd = new SqlCommand(dropSummarySpSql, conn))
                        {
                            dropCmd.ExecuteNonQuery();
                        }

                        string sprocSql = @"
                            CREATE PROCEDURE dbo.usp_GetNapixQuotaSummary
                            AS
                            BEGIN
                                SET NOCOUNT ON;
                                DECLARE @HourStart DATETIME2 = DATEADD(HOUR, -1, SYSUTCDATETIME());

                                -- 1. Combined System Quota
                                SELECT
                                    COUNT(*) AS TotalCallsThisHour,
                                    ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessfulCalls,
                                    ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls,
                                    2000 AS HourlyQuota,
                                    2000 - COUNT(*) AS RemainingQuota,
                                    CAST(COUNT(*) * 100.0 / 2000 AS DECIMAL(5,1)) AS UsedPercent
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= @HourStart;

                                -- 2. Per-Module Breakdown
                                SELECT
                                    m.ModuleName AS Module,
                                    ISNULL(c.TotalCalls, 0) AS TotalCallsThisHour,
                                    ISNULL(c.SuccessfulCalls, 0) AS SuccessfulCalls,
                                    ISNULL(c.FailedCalls, 0) AS FailedCalls,
                                    1000 AS HourlyQuota,
                                    1000 - ISNULL(c.TotalCalls, 0) AS RemainingQuota,
                                    CAST(ISNULL(c.TotalCalls, 0) * 100.0 / 1000 AS DECIMAL(5,1)) AS UsedPercent
                                FROM (VALUES ('MVC'), ('Labour')) AS m(ModuleName)
                                LEFT JOIN (
                                    SELECT
                                        UPPER(Module) AS ModuleName,
                                        COUNT(*) AS TotalCalls,
                                        ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessfulCalls,
                                        ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls
                                    FROM dbo.NAPIX_API_CALLS
                                    WHERE CalledAt >= @HourStart
                                    GROUP BY UPPER(Module)
                                ) c ON m.ModuleName = c.ModuleName;

                                -- 3. Per-endpoint breakdown
                                SELECT
                                    Endpoint,
                                    Module,
                                    COUNT(*) AS TotalCalls,
                                    ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessCalls,
                                    ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls,
                                    ISNULL(AVG(DurationMs), 0) AS AvgDurationMs
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= @HourStart
                                GROUP BY Endpoint, Module
                                ORDER BY TotalCalls DESC;

                                -- 4. Per-minute trend
                                SELECT
                                    DATEPART(MINUTE, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS MinuteIST,
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS HourIST,
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE) AS DateIST,
                                    COUNT(*) AS CallCount
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= @HourStart
                                GROUP BY
                                    DATEPART(MINUTE, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE)
                                ORDER BY DateIST, HourIST, MinuteIST;

                                -- 5. Hourly trend
                                SELECT
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS HourIST,
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE) AS DateIST,
                                    COUNT(*) AS CallCount
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= DATEADD(HOUR,-24,SYSUTCDATETIME())
                                GROUP BY
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE)
                                ORDER BY DateIST, HourIST;

                                -- 6. Recent 50 calls
                                SELECT TOP 50
                                    CallID,
                                    Module,
                                    DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS CalledAtIST,
                                    Endpoint, HttpStatus, IsSuccess, Username, CNRNumber, DurationMs
                                FROM dbo.NAPIX_API_CALLS
                                ORDER BY CallID DESC;
                            END";

                        using (var sprocCmd = new SqlCommand(sprocSql, conn))
                        {
                            sprocCmd.ExecuteNonQuery();
                        }

                        migTimer5.Stop();

                        string recordSql6 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd6 = new SqlCommand(recordSql6, conn))
                        {
                            recordCmd6.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_4_DualNapixMigrationId });
                            recordCmd6.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Add Module column to NAPIX_API_CALLS for dual MVC and Labour NAPIX App quota tracking" });
                            recordCmd6.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer5.ElapsedMilliseconds });
                            recordCmd6.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_1_4_DualNapixMigrationId, migTimer5.ElapsedMilliseconds);
                    }

                    // 8. Versioned Migration: V1_1_5_Production_Napix_Sync_Queue
                    const string v1_1_5_NapixSyncQueueMigrationId = "V1_1_5_Production_Napix_Sync_Queue";
                    bool isV115Applied = false;
                    using (var checkCmd6 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd6.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_5_NapixSyncQueueMigrationId });
                        isV115Applied = (int)(checkCmd6.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV115Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_1_5_NapixSyncQueueMigrationId);
                        var migTimer6 = Stopwatch.StartNew();

                        string tablesAndIndexesSql = @"
                            -- 1. Extend MVC_CASES with NAPIX e-Courts sync audit columns
                            IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'MVC_CASES')
                            BEGIN
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'NextHearingDate')
                                    ALTER TABLE dbo.MVC_CASES ADD NextHearingDate DATE NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'LastNapixSyncAt')
                                    ALTER TABLE dbo.MVC_CASES ADD LastNapixSyncAt DATETIME2 NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'LastNapixSyncStatus')
                                    ALTER TABLE dbo.MVC_CASES ADD LastNapixSyncStatus NVARCHAR(30) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'LastNapixSyncError')
                                    ALTER TABLE dbo.MVC_CASES ADD LastNapixSyncError NVARCHAR(500) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'NapixSyncAttemptCount')
                                    ALTER TABLE dbo.MVC_CASES ADD NapixSyncAttemptCount INT NOT NULL DEFAULT 0;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'NapixDataHash')
                                    ALTER TABLE dbo.MVC_CASES ADD NapixDataHash NVARCHAR(64) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'PendDispStatus')
                                    ALTER TABLE dbo.MVC_CASES ADD PendDispStatus NVARCHAR(20) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'EstName')
                                    ALTER TABLE dbo.MVC_CASES ADD EstName NVARCHAR(250) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'ECourtsStage')
                                    ALTER TABLE dbo.MVC_CASES ADD ECourtsStage NVARCHAR(150) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'ECourtsCourtNo')
                                    ALTER TABLE dbo.MVC_CASES ADD ECourtsCourtNo NVARCHAR(50) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MVC_CASES') AND name = 'ECourtsJudge')
                                    ALTER TABLE dbo.MVC_CASES ADD ECourtsJudge NVARCHAR(250) NULL;
                            END

                            -- 2. Extend LABOUR_CASES with NAPIX e-Courts sync audit columns
                            IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'LABOUR_CASES')
                            BEGIN
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'NextHearingDate')
                                    ALTER TABLE LABOUR_CASES ADD NextHearingDate DATE NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'LastNapixSyncAt')
                                    ALTER TABLE LABOUR_CASES ADD LastNapixSyncAt DATETIME2 NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'LastNapixSyncStatus')
                                    ALTER TABLE LABOUR_CASES ADD LastNapixSyncStatus NVARCHAR(30) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'LastNapixSyncError')
                                    ALTER TABLE LABOUR_CASES ADD LastNapixSyncError NVARCHAR(500) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'NapixSyncAttemptCount')
                                    ALTER TABLE LABOUR_CASES ADD NapixSyncAttemptCount INT NOT NULL DEFAULT 0;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'NapixDataHash')
                                    ALTER TABLE LABOUR_CASES ADD NapixDataHash NVARCHAR(64) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'PendDispStatus')
                                    ALTER TABLE LABOUR_CASES ADD PendDispStatus NVARCHAR(20) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'EstName')
                                    ALTER TABLE LABOUR_CASES ADD EstName NVARCHAR(250) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'ECourtsStage')
                                    ALTER TABLE LABOUR_CASES ADD ECourtsStage NVARCHAR(150) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'ECourtsCourtNo')
                                    ALTER TABLE LABOUR_CASES ADD ECourtsCourtNo NVARCHAR(50) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'ECourtsJudge')
                                    ALTER TABLE LABOUR_CASES ADD ECourtsJudge NVARCHAR(250) NULL;
                            END

                            -- 3. Persistent Queue Table
                            IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'NAPIX_SYNC_QUEUE')
                            BEGIN
                                CREATE TABLE dbo.NAPIX_SYNC_QUEUE (
                                    QueueId BIGINT IDENTITY(1,1) PRIMARY KEY,
                                    Module NVARCHAR(20) NOT NULL,
                                    CaseId INT NOT NULL,
                                    CNRNumber NVARCHAR(30) NOT NULL,
                                    Priority INT NOT NULL DEFAULT 3,
                                    Status NVARCHAR(30) NOT NULL DEFAULT 'Queued',
                                    RequestedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                                    LockedUntil DATETIME2 NULL,
                                    NextAttemptAt DATETIME2 NULL,
                                    AttemptCount INT NOT NULL DEFAULT 0,
                                    LastError NVARCHAR(500) NULL,
                                    ProcessedAt DATETIME2 NULL
                                );
                            END

                            -- Filtered Unique Index: guarantees at most ONE active (Queued or Processing) job per Module + CNR
                            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_NAPIX_SYNC_ACTIVE')
                            BEGIN
                                CREATE UNIQUE NONCLUSTERED INDEX UQ_NAPIX_SYNC_ACTIVE 
                                    ON dbo.NAPIX_SYNC_QUEUE (Module, CNRNumber) 
                                    WHERE Status IN ('Queued', 'Processing');
                            END

                            -- Fetch index for performant bounded worker dequeue
                            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_NAPIX_SYNC_FETCH')
                            BEGIN
                                CREATE NONCLUSTERED INDEX IX_NAPIX_SYNC_FETCH 
                                    ON dbo.NAPIX_SYNC_QUEUE (Module, Status, Priority, NextAttemptAt, RequestedAt) 
                                    INCLUDE (QueueId, CaseId, CNRNumber, AttemptCount);
                            END";

                        using (var cmd = new SqlCommand(tablesAndIndexesSql, conn))
                        {
                            cmd.CommandTimeout = 120;
                            cmd.ExecuteNonQuery();
                        }

                        // 4. Stored Procedure: Atomic Quota Slot Reservation (compatible with SQL Server 2012)
                        string dropReserveQuotaSpSql = "IF OBJECT_ID('dbo.sp_ReserveNapixQuotaSlot', 'P') IS NOT NULL DROP PROCEDURE dbo.sp_ReserveNapixQuotaSlot;";
                        using (var dropCmd = new SqlCommand(dropReserveQuotaSpSql, conn))
                        {
                            dropCmd.ExecuteNonQuery();
                        }

                        string reserveQuotaSpSql = @"
                            CREATE PROCEDURE dbo.sp_ReserveNapixQuotaSlot
                                @Module NVARCHAR(20),
                                @MaxCallsPerHour INT,
                                @Reserved BIT OUTPUT,
                                @CurrentUsage INT OUTPUT,
                                @RetryAfterSeconds INT OUTPUT
                            AS
                            BEGIN
                                SET NOCOUNT ON;
                                SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
                                BEGIN TRANSACTION;

                                DECLARE @WindowStart DATETIME2 = DATEADD(MINUTE, -60, SYSUTCDATETIME());

                                SELECT @CurrentUsage = COUNT(*)
                                FROM dbo.NAPIX_API_CALLS WITH (UPDLOCK, HOLDLOCK)
                                WHERE CalledAt >= @WindowStart
                                  AND (Module = @Module OR (@Module = 'MVC' AND Module IS NULL));

                                -- Also account for currently in-flight requests in the queue
                                DECLARE @InFlight INT = 0;
                                SELECT @InFlight = COUNT(*)
                                FROM dbo.NAPIX_SYNC_QUEUE WITH (UPDLOCK, HOLDLOCK)
                                WHERE Module = @Module AND Status = 'Processing' AND LockedUntil > SYSUTCDATETIME();

                                SET @CurrentUsage = @CurrentUsage + @InFlight;

                                IF @CurrentUsage < @MaxCallsPerHour
                                BEGIN
                                    SET @Reserved = 1;
                                    SET @RetryAfterSeconds = 0;
                                    COMMIT TRANSACTION;
                                END
                                ELSE
                                BEGIN
                                    SET @Reserved = 0;
                                    SELECT @RetryAfterSeconds = DATEDIFF(SECOND, SYSUTCDATETIME(), DATEADD(MINUTE, 60, MIN(CalledAt)))
                                    FROM dbo.NAPIX_API_CALLS WITH (NOLOCK)
                                    WHERE CalledAt >= @WindowStart
                                      AND (Module = @Module OR (@Module = 'MVC' AND Module IS NULL));

                                    IF @RetryAfterSeconds IS NULL OR @RetryAfterSeconds <= 0
                                        SET @RetryAfterSeconds = 5;
                                    COMMIT TRANSACTION;
                                END
                            END;";

                        using (var cmd = new SqlCommand(reserveQuotaSpSql, conn))
                        {
                            cmd.CommandTimeout = 120;
                            cmd.ExecuteNonQuery();
                        }

                        // 5. Stored Procedure: Atomic Dequeue with Lease Lock & Crash Recovery (compatible with SQL Server 2012)
                        string dropDequeueSpSql = "IF OBJECT_ID('dbo.sp_DequeueNapixSyncJob', 'P') IS NOT NULL DROP PROCEDURE dbo.sp_DequeueNapixSyncJob;";
                        using (var dropCmd = new SqlCommand(dropDequeueSpSql, conn))
                        {
                            dropCmd.ExecuteNonQuery();
                        }

                        string dequeueJobSpSql = @"
                            CREATE PROCEDURE dbo.sp_DequeueNapixSyncJob
                                @Module NVARCHAR(20),
                                @LeaseMinutes INT = 5
                            AS
                            BEGIN
                                SET NOCOUNT ON;
                                DECLARE @Now DATETIME2 = SYSUTCDATETIME();

                                -- Recover expired leases
                                UPDATE dbo.NAPIX_SYNC_QUEUE
                                SET Status = 'Queued', LockedUntil = NULL, AttemptCount = AttemptCount + 1,
                                    LastError = 'Lease expired / recovered from ungraceful shutdown'
                                WHERE Module = @Module 
                                  AND Status = 'Processing' 
                                  AND LockedUntil < @Now;

                                -- Atomically lock and retrieve the top priority eligible job
                                ;WITH NextJob AS (
                                    SELECT TOP (1) QueueId, Module, CaseId, CNRNumber, Priority, AttemptCount, Status, LockedUntil
                                    FROM dbo.NAPIX_SYNC_QUEUE WITH (UPDLOCK, READPAST)
                                    WHERE Module = @Module
                                      AND Status = 'Queued'
                                      AND (NextAttemptAt IS NULL OR NextAttemptAt <= @Now)
                                    ORDER BY Priority ASC, RequestedAt ASC
                                )
                                UPDATE NextJob
                                SET Status = 'Processing',
                                    LockedUntil = DATEADD(MINUTE, @LeaseMinutes, @Now)
                                OUTPUT 
                                    inserted.QueueId,
                                    inserted.Module,
                                    inserted.CaseId,
                                    inserted.CNRNumber,
                                    inserted.Priority,
                                    inserted.AttemptCount;
                            END;";

                        using (var cmd = new SqlCommand(dequeueJobSpSql, conn))
                        {
                            cmd.CommandTimeout = 120;
                            cmd.ExecuteNonQuery();
                        }

                        migTimer6.Stop();

                        string recordSql7 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd7 = new SqlCommand(recordSql7, conn))
                        {
                            recordCmd7.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_5_NapixSyncQueueMigrationId });
                            recordCmd7.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Persistent NAPIX sync queue, atomic quota slot reservation, and eCourts status columns" });
                            recordCmd7.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer6.ElapsedMilliseconds });
                            recordCmd7.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_1_5_NapixSyncQueueMigrationId, migTimer6.ElapsedMilliseconds);
                    }

                    // 9. Versioned Migration: V1_1_6_Ensure_Latest_Napix_Quota_Summary_Sproc
                    const string v1_1_6_NapixSummarySprocMigrationId = "V1_1_6_Ensure_Latest_Napix_Quota_Summary_Sproc";
                    bool isV116Applied = false;
                    using (var checkCmd7 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd7.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_6_NapixSummarySprocMigrationId });
                        isV116Applied = (int)(checkCmd7.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV116Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_1_6_NapixSummarySprocMigrationId);
                        var migTimer7 = Stopwatch.StartNew();

                        string dropSql = "IF OBJECT_ID('dbo.usp_GetNapixQuotaSummary', 'P') IS NOT NULL DROP PROCEDURE dbo.usp_GetNapixQuotaSummary;";
                        using (var dropCmd = new SqlCommand(dropSql, conn))
                        {
                            dropCmd.ExecuteNonQuery();
                        }

                        string sprocSql = @"
                            CREATE PROCEDURE dbo.usp_GetNapixQuotaSummary
                            AS
                            BEGIN
                                SET NOCOUNT ON;
                                DECLARE @HourStart DATETIME2 = DATEADD(HOUR, -1, SYSUTCDATETIME());

                                -- 1. Combined System Quota
                                SELECT
                                    COUNT(*) AS TotalCallsThisHour,
                                    ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessfulCalls,
                                    ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls,
                                    2000 AS HourlyQuota,
                                    2000 - COUNT(*) AS RemainingQuota,
                                    CAST(COUNT(*) * 100.0 / 2000 AS DECIMAL(5,1)) AS UsedPercent
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= @HourStart;

                                -- 2. Per-Module Breakdown
                                SELECT
                                    m.ModuleName AS Module,
                                    ISNULL(c.TotalCalls, 0) AS TotalCallsThisHour,
                                    ISNULL(c.SuccessfulCalls, 0) AS SuccessfulCalls,
                                    ISNULL(c.FailedCalls, 0) AS FailedCalls,
                                    1000 AS HourlyQuota,
                                    1000 - ISNULL(c.TotalCalls, 0) AS RemainingQuota,
                                    CAST(ISNULL(c.TotalCalls, 0) * 100.0 / 1000 AS DECIMAL(5,1)) AS UsedPercent
                                FROM (VALUES ('MVC'), ('Labour')) AS m(ModuleName)
                                LEFT JOIN (
                                    SELECT
                                        UPPER(Module) AS ModuleName,
                                        COUNT(*) AS TotalCalls,
                                        ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessfulCalls,
                                        ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls
                                    FROM dbo.NAPIX_API_CALLS
                                    WHERE CalledAt >= @HourStart
                                    GROUP BY UPPER(Module)
                                ) c ON m.ModuleName = c.ModuleName;

                                -- 3. Per-endpoint breakdown
                                SELECT
                                    Endpoint,
                                    Module,
                                    COUNT(*) AS TotalCalls,
                                    ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessCalls,
                                    ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls,
                                    ISNULL(AVG(DurationMs), 0) AS AvgDurationMs
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= @HourStart
                                GROUP BY Endpoint, Module
                                ORDER BY TotalCalls DESC;

                                -- 4. Per-minute trend
                                SELECT
                                    DATEPART(MINUTE, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS MinuteIST,
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS HourIST,
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE) AS DateIST,
                                    COUNT(*) AS CallCount
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= @HourStart
                                GROUP BY
                                    DATEPART(MINUTE, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE)
                                ORDER BY DateIST, HourIST, MinuteIST;

                                -- 5. Hourly trend
                                SELECT
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS HourIST,
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE) AS DateIST,
                                    COUNT(*) AS CallCount
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= DATEADD(HOUR,-24,SYSUTCDATETIME())
                                GROUP BY
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE)
                                ORDER BY DateIST, HourIST;

                                -- 6. Recent 50 calls
                                SELECT TOP 50
                                    CallID,
                                    Module,
                                    DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS CalledAtIST,
                                    Endpoint, HttpStatus, IsSuccess, Username, CNRNumber, DurationMs
                                FROM dbo.NAPIX_API_CALLS
                                ORDER BY CallID DESC;
                            END;";

                        using (var createCmd = new SqlCommand(sprocSql, conn))
                        {
                            createCmd.ExecuteNonQuery();
                        }

                        migTimer7.Stop();

                        string recordSql8 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd8 = new SqlCommand(recordSql8, conn))
                        {
                            recordCmd8.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_6_NapixSummarySprocMigrationId });
                            recordCmd8.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Ensure latest 6-result-set usp_GetNapixQuotaSummary procedure with Module breakdown and endpoint stats" });
                            recordCmd8.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer7.ElapsedMilliseconds });
                            recordCmd8.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_1_6_NapixSummarySprocMigrationId, migTimer7.ElapsedMilliseconds);
                    }

                    // 10. Versioned Migration: V1_1_7_Other_Courts_NAPIX_Integration_And_Performance_Indexes
                    const string v1_1_7_OtherCourtsMigrationId = "V1_1_7_Other_Courts_NAPIX_Integration_And_Performance_Indexes";
                    bool isV117Applied = false;
                    using (var checkCmd8 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd8.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_7_OtherCourtsMigrationId });
                        isV117Applied = (int)(checkCmd8.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV117Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_1_7_OtherCourtsMigrationId);
                        var migTimer8 = Stopwatch.StartNew();

                        string otherCourtsSchemaSql = @"
                            -- Ensure OTHER_CASES columns
                            IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'OTHER_CASES')
                            BEGIN
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'CNRNumber')
                                    ALTER TABLE OTHER_CASES ADD CNRNumber NVARCHAR(16) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'EstCode')
                                    ALTER TABLE OTHER_CASES ADD EstCode NVARCHAR(50) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'CaseTypeCode')
                                    ALTER TABLE OTHER_CASES ADD CaseTypeCode NVARCHAR(20) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'OtherCourtDetails')
                                    ALTER TABLE OTHER_CASES ADD OtherCourtDetails NVARCHAR(200) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'LastNapixSyncAt')
                                    ALTER TABLE OTHER_CASES ADD LastNapixSyncAt DATETIME2 NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'LastNapixSyncStatus')
                                    ALTER TABLE OTHER_CASES ADD LastNapixSyncStatus NVARCHAR(100) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'LastNapixSyncError')
                                    ALTER TABLE OTHER_CASES ADD LastNapixSyncError NVARCHAR(MAX) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'NapixSyncAttemptCount')
                                    ALTER TABLE OTHER_CASES ADD NapixSyncAttemptCount INT NOT NULL DEFAULT 0;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'NapixDataHash')
                                    ALTER TABLE OTHER_CASES ADD NapixDataHash NVARCHAR(64) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'PendDispStatus')
                                    ALTER TABLE OTHER_CASES ADD PendDispStatus NVARCHAR(10) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'EstName')
                                    ALTER TABLE OTHER_CASES ADD EstName NVARCHAR(200) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'ECourtsStage')
                                    ALTER TABLE OTHER_CASES ADD ECourtsStage NVARCHAR(200) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'ECourtsCourtNo')
                                    ALTER TABLE OTHER_CASES ADD ECourtsCourtNo NVARCHAR(50) NULL;
                                IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'ECourtsJudge')
                                    ALTER TABLE OTHER_CASES ADD ECourtsJudge NVARCHAR(200) NULL;

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OTHER_CASES_CNR')
                                    CREATE NONCLUSTERED INDEX IX_OTHER_CASES_CNR ON OTHER_CASES(CNRNumber) WHERE CNRNumber IS NOT NULL;

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OTHER_CASES_DIV_TYPE')
                                BEGIN
                                    IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'DivisionID')
                                       AND EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'CaseType')
                                       AND EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('OTHER_CASES') AND name = 'LitigantType')
                                    BEGIN
                                        CREATE NONCLUSTERED INDEX IX_OTHER_CASES_DIV_TYPE ON OTHER_CASES(DivisionID, CaseType, LitigantType);
                                    END
                                END
                            END

                            -- Gratuity Performance Indexes (Table is GRA_CASES)
                            IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'GRA_CASES')
                            BEGIN
                                IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('GRA_CASES') AND name = 'DivisionCode')
                                   AND EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('GRA_CASES') AND name = 'CaseStatus')
                                BEGIN
                                    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_GRA_CASES_DIV_STATUS')
                                        CREATE NONCLUSTERED INDEX IX_GRA_CASES_DIV_STATUS ON GRA_CASES(DivisionCode, CaseStatus);
                                END
                                ELSE IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('GRA_CASES') AND name = 'DivisionID')
                                   AND EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('GRA_CASES') AND name = 'CaseStatus')
                                BEGIN
                                    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_GRA_CASES_DIV_STATUS')
                                        CREATE NONCLUSTERED INDEX IX_GRA_CASES_DIV_STATUS ON GRA_CASES(DivisionID, CaseStatus);
                                END

                                IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('GRA_CASES') AND name = 'NextHearingDate')
                                BEGIN
                                    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_GRA_CASES_HEARING')
                                        CREATE NONCLUSTERED INDEX IX_GRA_CASES_HEARING ON GRA_CASES(NextHearingDate);
                                END
                            END
                        ";

                        using (var schemaCmd = new SqlCommand(otherCourtsSchemaSql, conn))
                        {
                            schemaCmd.CommandTimeout = 120;
                            schemaCmd.ExecuteNonQuery();
                        }

                        // Deploy 3-Module Quota Summary Sproc (MVC + Labour + OtherCourts)
                        string dropSql = "IF OBJECT_ID('dbo.usp_GetNapixQuotaSummary', 'P') IS NOT NULL DROP PROCEDURE dbo.usp_GetNapixQuotaSummary;";
                        using (var dropCmd = new SqlCommand(dropSql, conn))
                        {
                            dropCmd.ExecuteNonQuery();
                        }

                        string sprocSql = @"
                            CREATE PROCEDURE dbo.usp_GetNapixQuotaSummary
                            AS
                            BEGIN
                                SET NOCOUNT ON;
                                DECLARE @HourStart DATETIME2 = DATEADD(HOUR, -1, SYSUTCDATETIME());

                                -- 1. Combined System Quota across 3 apps (3000 total capacity)
                                SELECT
                                    COUNT(*) AS TotalCallsThisHour,
                                    ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessfulCalls,
                                    ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls,
                                    3000 AS HourlyQuota,
                                    3000 - COUNT(*) AS RemainingQuota,
                                    CAST(COUNT(*) * 100.0 / 3000 AS DECIMAL(5,1)) AS UsedPercent
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= @HourStart;

                                -- 2. Per-Module Breakdown (MVC, Labour, OtherCourts - 1000 each)
                                SELECT
                                    m.ModuleName AS Module,
                                    ISNULL(c.TotalCalls, 0) AS TotalCallsThisHour,
                                    ISNULL(c.SuccessfulCalls, 0) AS SuccessfulCalls,
                                    ISNULL(c.FailedCalls, 0) AS FailedCalls,
                                    1000 AS HourlyQuota,
                                    1000 - ISNULL(c.TotalCalls, 0) AS RemainingQuota,
                                    CAST(ISNULL(c.TotalCalls, 0) * 100.0 / 1000 AS DECIMAL(5,1)) AS UsedPercent
                                FROM (VALUES ('MVC'), ('Labour'), ('OtherCourts')) AS m(ModuleName)
                                LEFT JOIN (
                                    SELECT
                                        CASE 
                                            WHEN UPPER(Module) LIKE '%OTHER%' OR UPPER(Module) IN ('OS','PSC','CC','CONSUMER','LAC','ECA') THEN 'OtherCourts'
                                            WHEN UPPER(Module) LIKE '%LABOUR%' THEN 'Labour'
                                            ELSE 'MVC'
                                        END AS ModuleName,
                                        COUNT(*) AS TotalCalls,
                                        ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessfulCalls,
                                        ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls
                                    FROM dbo.NAPIX_API_CALLS
                                    WHERE CalledAt >= @HourStart
                                    GROUP BY 
                                        CASE 
                                            WHEN UPPER(Module) LIKE '%OTHER%' OR UPPER(Module) IN ('OS','PSC','CC','CONSUMER','LAC','ECA') THEN 'OtherCourts'
                                            WHEN UPPER(Module) LIKE '%LABOUR%' THEN 'Labour'
                                            ELSE 'MVC'
                                        END
                                ) c ON m.ModuleName = c.ModuleName;

                                -- 3. Per-endpoint breakdown
                                SELECT
                                    Endpoint,
                                    Module,
                                    COUNT(*) AS TotalCalls,
                                    ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessCalls,
                                    ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls,
                                    ISNULL(AVG(DurationMs), 0) AS AvgDurationMs
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= @HourStart
                                GROUP BY Endpoint, Module
                                ORDER BY TotalCalls DESC;

                                -- 4. Per-minute trend
                                SELECT
                                    DATEPART(MINUTE, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS MinuteIST,
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS HourIST,
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE) AS DateIST,
                                    COUNT(*) AS CallCount
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= @HourStart
                                GROUP BY
                                    DATEPART(MINUTE, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE)
                                ORDER BY DateIST, HourIST, MinuteIST;

                                -- 5. Hourly trend
                                SELECT
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS HourIST,
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE) AS DateIST,
                                    COUNT(*) AS CallCount
                                FROM dbo.NAPIX_API_CALLS
                                WHERE CalledAt >= DATEADD(HOUR,-24,SYSUTCDATETIME())
                                GROUP BY
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                    DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                    CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE)
                                ORDER BY DateIST, HourIST;

                                -- 6. Recent 50 calls
                                SELECT TOP 50
                                    CallID,
                                    Module,
                                    DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS CalledAtIST,
                                    Endpoint, HttpStatus, IsSuccess, Username, CNRNumber, DurationMs
                                FROM dbo.NAPIX_API_CALLS
                                ORDER BY CallID DESC;
                            END;";

                        using (var createCmd = new SqlCommand(sprocSql, conn))
                        {
                            createCmd.ExecuteNonQuery();
                        }

                        migTimer8.Stop();

                        string recordSql9 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd9 = new SqlCommand(recordSql9, conn))
                        {
                            recordCmd9.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_7_OtherCourtsMigrationId });
                            recordCmd9.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Other Courts NAPIX integration schema, GRA_CASES performance indexes, and 3-module quota summary sproc" });
                            recordCmd9.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer8.ElapsedMilliseconds });
                            recordCmd9.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_1_7_OtherCourtsMigrationId, migTimer8.ElapsedMilliseconds);
                    }

                    // 11. Versioned Migration: V1_1_8_Labour_Connected_Cases_And_Enclosed_Docs_Schema
                    const string v1_1_8_LabourSchemaMigrationId = "V1_1_8_Labour_Connected_Cases_And_Enclosed_Docs_Schema";
                    bool isV118Applied = false;
                    using (var checkCmd9 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd9.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_8_LabourSchemaMigrationId });
                        isV118Applied = (int)(checkCmd9.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV118Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_1_8_LabourSchemaMigrationId);
                        var migTimer9 = Stopwatch.StartNew();

                        string labourSchemaSql = @"
                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CONNECTED_CASES') AND name = 'CaseType')
                                ALTER TABLE LABOUR_CONNECTED_CASES ADD CaseType NVARCHAR(100) NULL;

                            IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('LABOUR_CASES') AND name = 'IsReinstatementViewed')
                                ALTER TABLE LABOUR_CASES ADD IsReinstatementViewed BIT NOT NULL DEFAULT 0;

                            IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'LABOUR_ENCLOSED_DOCS')
                                CREATE TABLE LABOUR_ENCLOSED_DOCS (
                                    DocID INT PRIMARY KEY IDENTITY(1,1),
                                    CaseID INT NOT NULL,
                                    DocName NVARCHAR(500) NULL,
                                    PageCount INT NULL
                                );

                            -- Self-healing data repair: normalize CaseStatus and preserve CurrentStage
                            IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'LABOUR_CASES')
                            BEGIN
                                UPDATE LABOUR_CASES 
                                SET CurrentStage = CASE WHEN (CurrentStage IS NULL OR CurrentStage = '') THEN CaseStatus ELSE CurrentStage END,
                                    CaseStatus = CASE 
                                        WHEN UPPER(LTRIM(RTRIM(CaseStatus))) IN ('DISPOSED', 'DISMISSED', 'CLOSED', 'DECIDED') THEN 'Disposed'
                                        ELSE 'Pending'
                                    END
                                WHERE CaseStatus NOT IN ('Pending', 'Disposed', 'DNP', 'Ex-parte') 
                                  AND CaseStatus IS NOT NULL AND CaseStatus <> '';
                            END
                        ";

                        using (var schemaCmd = new SqlCommand(labourSchemaSql, conn))
                        {
                            schemaCmd.CommandTimeout = 120;
                            schemaCmd.ExecuteNonQuery();
                        }

                        migTimer9.Stop();

                        string recordSql10 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd10 = new SqlCommand(recordSql10, conn))
                        {
                            recordCmd10.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_8_LabourSchemaMigrationId });
                            recordCmd10.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Labour connected cases schema, enclosed docs table, and status normalization" });
                            recordCmd10.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer9.ElapsedMilliseconds });
                            recordCmd10.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_1_8_LabourSchemaMigrationId, migTimer9.ElapsedMilliseconds);
                    }

                    // -------------------------------------------------------------
                    // MIGRATION V1.1.9: Nyaya Patha AI Assistant Schema
                    // Isolated AI tables for conversations, messages, and audit logs.
                    // Does NOT alter or affect existing business tables.
                    // -------------------------------------------------------------
                    string v1_1_9_NyayaPathaAIMigrationId = "V1_1_9_Nyaya_Patha_AI_Assistant_Schema";
                    bool v1_1_9_Applied = false;

                    using (var checkCmd = new SqlCommand("SELECT COUNT(1) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_9_NyayaPathaAIMigrationId });
                        v1_1_9_Applied = (int)checkCmd.ExecuteScalar() > 0;
                    }

                    if (!v1_1_9_Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_1_9_NyayaPathaAIMigrationId);
                        var migTimer10 = System.Diagnostics.Stopwatch.StartNew();

                        string aiSchemaSql = @"
                            IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'AI_CONVERSATIONS')
                            BEGIN
                                CREATE TABLE AI_CONVERSATIONS (
                                    ConversationID INT PRIMARY KEY IDENTITY(1,1),
                                    UserID INT NOT NULL,
                                    CaseType NVARCHAR(50) NULL,
                                    CaseID INT NULL,
                                    Title NVARCHAR(255) NOT NULL,
                                    CreatedAt DATETIME NOT NULL DEFAULT GETDATE(),
                                    UpdatedAt DATETIME NOT NULL DEFAULT GETDATE(),
                                    IsActive BIT NOT NULL DEFAULT 1
                                );
                                CREATE INDEX IX_AI_CONVERSATIONS_UserID ON AI_CONVERSATIONS (UserID, IsActive, UpdatedAt DESC);
                            END

                            IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'AI_MESSAGES')
                            BEGIN
                                CREATE TABLE AI_MESSAGES (
                                    MessageID INT PRIMARY KEY IDENTITY(1,1),
                                    ConversationID INT NOT NULL,
                                    Role NVARCHAR(20) NOT NULL,
                                    MessageText NVARCHAR(MAX) NOT NULL,
                                    Model NVARCHAR(100) NULL,
                                    CreatedAt DATETIME NOT NULL DEFAULT GETDATE()
                                );
                                CREATE INDEX IX_AI_MESSAGES_ConversationID ON AI_MESSAGES (ConversationID, MessageID ASC);
                            END

                            IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'AI_AUDIT_LOGS')
                            BEGIN
                                CREATE TABLE AI_AUDIT_LOGS (
                                    AuditID INT PRIMARY KEY IDENTITY(1,1),
                                    UserID INT NOT NULL,
                                    Role NVARCHAR(50) NULL,
                                    DivisionID INT NOT NULL,
                                    ConversationID INT NULL,
                                    CaseType NVARCHAR(50) NULL,
                                    CaseID INT NULL,
                                    Question NVARCHAR(MAX) NULL,
                                    RetrievedSources NVARCHAR(MAX) NULL,
                                    Model NVARCHAR(100) NULL,
                                    ExecutionTimeMs INT NOT NULL DEFAULT 0,
                                    Status NVARCHAR(50) NOT NULL DEFAULT 'SUCCESS',
                                    ErrorMessage NVARCHAR(MAX) NULL,
                                    CreatedAt DATETIME NOT NULL DEFAULT GETDATE()
                                );
                                CREATE INDEX IX_AI_AUDIT_LOGS_UserID_Date ON AI_AUDIT_LOGS (UserID, CreatedAt DESC);
                                CREATE INDEX IX_AI_AUDIT_LOGS_Case ON AI_AUDIT_LOGS (CaseType, CaseID);
                            END
                        ";

                        using (var schemaCmd = new SqlCommand(aiSchemaSql, conn))
                        {
                            schemaCmd.CommandTimeout = 120;
                            schemaCmd.ExecuteNonQuery();
                        }

                        migTimer10.Stop();

                        string recordSql11 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd11 = new SqlCommand(recordSql11, conn))
                        {
                            recordCmd11.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_1_9_NyayaPathaAIMigrationId });
                            recordCmd11.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Nyaya Patha AI Assistant Schema: AI_CONVERSATIONS, AI_MESSAGES, AI_AUDIT_LOGS" });
                            recordCmd11.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer10.ElapsedMilliseconds });
                            recordCmd11.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_1_9_NyayaPathaAIMigrationId, migTimer10.ElapsedMilliseconds);
                    }

                    // 15. Migration: CASE_ACTIVITY_LOGS (User & Case Audit Activity Log Sheet)
                    const string v1_2_0_CaseActivityLogsMigrationId = "20261009_v1_2_0_Case_Activity_Logs";
                    bool isV120Applied = false;
                    using (var checkCmd = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_0_CaseActivityLogsMigrationId });
                        isV120Applied = (int)(checkCmd.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV120Applied)
                    {
                        var migTimer11 = Stopwatch.StartNew();
                        logger.LogInformation("Applying migration: {MigrationId} (Enterprise Case Activity & Audit Log Sheet)...", v1_2_0_CaseActivityLogsMigrationId);

                        string activityLogSql = @"
                            IF NOT EXISTS (SELECT 1 FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE t.name = 'CASE_ACTIVITY_LOGS' AND s.name = 'dbo')
                            BEGIN
                                CREATE TABLE [dbo].[CASE_ACTIVITY_LOGS] (
                                    [LogID] BIGINT IDENTITY(1,1) NOT NULL,
                                    [Timestamp] DATETIME NOT NULL CONSTRAINT [DF_CASE_ACTIVITY_LOGS_Timestamp] DEFAULT (GETDATE()),
                                    [UserID] INT NULL,
                                    [Username] NVARCHAR(100) NOT NULL,
                                    [UserFullName] NVARCHAR(150) NULL,
                                    [UserRole] NVARCHAR(50) NULL,
                                    [DivisionID] INT NULL,
                                    [DivisionName] NVARCHAR(100) NULL,
                                    [IpAddress] NVARCHAR(50) NULL,
                                    [Module] NVARCHAR(30) NOT NULL,
                                    [CaseID] INT NULL,
                                    [CaseNumber] NVARCHAR(100) NOT NULL,
                                    [VehicleNo] NVARCHAR(50) NULL,
                                    [CourtName] NVARCHAR(150) NULL,
                                    [ActionType] NVARCHAR(30) NOT NULL,
                                    [ActionSummary] NVARCHAR(500) NOT NULL,
                                    [ChangedFieldsSummary] NVARCHAR(MAX) NULL,
                                    [OldValuesJson] NVARCHAR(MAX) NULL,
                                    [NewValuesJson] NVARCHAR(MAX) NULL,
                                    CONSTRAINT [PK_CASE_ACTIVITY_LOGS] PRIMARY KEY CLUSTERED ([LogID])
                                );

                                CREATE NONCLUSTERED INDEX [IX_ACTIVITY_LOGS_Timestamp] ON [dbo].[CASE_ACTIVITY_LOGS] ([Timestamp] DESC);
                                CREATE NONCLUSTERED INDEX [IX_ACTIVITY_LOGS_Division_Action] ON [dbo].[CASE_ACTIVITY_LOGS] ([DivisionID], [ActionType], [Timestamp] DESC);
                                CREATE NONCLUSTERED INDEX [IX_ACTIVITY_LOGS_CaseNumber] ON [dbo].[CASE_ACTIVITY_LOGS] ([CaseNumber]);
                                CREATE NONCLUSTERED INDEX [IX_ACTIVITY_LOGS_Module_Date] ON [dbo].[CASE_ACTIVITY_LOGS] ([Module], [Timestamp] DESC);
                            END;
                        ";

                        using (var schemaCmd = new SqlCommand(activityLogSql, conn))
                        {
                            schemaCmd.CommandTimeout = 120;
                            schemaCmd.ExecuteNonQuery();
                        }

                        // Seed baseline historical events from existing cases if table has fewer than 10 records
                        string seedSql = @"
                            IF (SELECT COUNT(*) FROM [dbo].[CASE_ACTIVITY_LOGS]) < 10
                            BEGIN
                                INSERT INTO [dbo].[CASE_ACTIVITY_LOGS] (
                                    [Timestamp], [UserID], [Username], [UserFullName], [UserRole],
                                    [DivisionID], [DivisionName], [IpAddress], [Module], [CaseID],
                                    [CaseNumber], [VehicleNo], [CourtName], [ActionType], [ActionSummary],
                                    [ChangedFieldsSummary]
                                )
                                SELECT TOP 150
                                    COALESCE(c.UpdatedAt, c.CreatedAt, c.AccidentDate, GETDATE()) AS [Timestamp],
                                    c.ModifiedBy AS [UserID],
                                    COALESCE(u.Username, 'law_div_user') AS [Username],
                                    COALESCE(u.FullName, 'Division Legal Officer') AS [UserFullName],
                                    'Division User' AS [UserRole],
                                    c.DivisionID,
                                    d.DivisionNameEnglish AS [DivisionName],
                                    '127.0.0.1' AS [IpAddress],
                                    'MVC' AS [Module],
                                    c.CaseID,
                                    CONCAT('MVC ', c.MVCNo, '/', c.MVCYear) AS [CaseNumber],
                                    c.VehicleNo,
                                    COALESCE(c.CourtHall, m.MACTName, 'MACT Court') AS [CourtName],
                                    'CREATED' AS [ActionType],
                                    CONCAT('Case registered: MVC No. ', c.MVCNo, '/', c.MVCYear, ' (Vehicle: ', ISNULL(c.VehicleNo, 'N/A'), ', Stage: ', ISNULL(c.CurrentStage, 'Pending'), ')') AS [ActionSummary],
                                    'Initial Case Registration' AS [ChangedFieldsSummary]
                                FROM MVC_CASES c
                                LEFT JOIN USERS u ON c.ModifiedBy = u.UserID
                                LEFT JOIN DIVISION_MASTER d ON c.DivisionID = d.DivisionID
                                LEFT JOIN MACT_MASTER m ON c.MACTID = m.MACTID
                                ORDER BY c.CaseID DESC;

                                INSERT INTO [dbo].[CASE_ACTIVITY_LOGS] (
                                    [Timestamp], [UserID], [Username], [UserFullName], [UserRole],
                                    [DivisionID], [DivisionName], [IpAddress], [Module], [CaseID],
                                    [CaseNumber], [VehicleNo], [CourtName], [ActionType], [ActionSummary],
                                    [ChangedFieldsSummary]
                                )
                                SELECT TOP 150
                                    COALESCE(l.ModifiedDate, l.CreatedDate, GETDATE()) AS [Timestamp],
                                    l.CreatedBy AS [UserID],
                                    COALESCE(u.Username, 'labour_user') AS [Username],
                                    COALESCE(u.FullName, 'Labour Section In-Charge') AS [UserFullName],
                                    'Division User' AS [UserRole],
                                    l.DivisionID,
                                    d.DivisionNameEnglish AS [DivisionName],
                                    '127.0.0.1' AS [IpAddress],
                                    'LABOUR' AS [Module],
                                    l.CaseID,
                                    l.CaseNumber,
                                    NULL AS [VehicleNo],
                                    COALESCE(l.OtherCourtDetails, 'Labour Court') AS [CourtName],
                                    'CREATED' AS [ActionType],
                                    CONCAT('Labour case registered: ', l.CaseNumber, ' (Petitioner: ', ISNULL(l.PetitionerName, 'Workman'), ', Stage: ', ISNULL(l.CurrentStage, 'Pending'), ')') AS [ActionSummary],
                                    'Initial Case Registration' AS [ChangedFieldsSummary]
                                FROM LABOUR_CASES l
                                LEFT JOIN USERS u ON l.CreatedBy = u.UserID
                                LEFT JOIN DIVISION_MASTER d ON l.DivisionID = d.DivisionID
                                ORDER BY l.CaseID DESC;
                            END";
                        using (var seedCmd = new SqlCommand(seedSql, conn))
                        {
                            seedCmd.CommandTimeout = 120;
                            seedCmd.ExecuteNonQuery();
                        }

                        migTimer11.Stop();

                        string recordSql12 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd12 = new SqlCommand(recordSql12, conn))
                        {
                            recordCmd12.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_0_CaseActivityLogsMigrationId });
                            recordCmd12.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Enterprise Case Activity & Audit Log Sheet: CASE_ACTIVITY_LOGS" });
                            recordCmd12.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer11.ElapsedMilliseconds });
                            recordCmd12.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_2_0_CaseActivityLogsMigrationId, migTimer11.ElapsedMilliseconds);
                    }

                    // 16. Migration: DOCUMENT_CHUNKS, AI_MESSAGE_FEEDBACK & Telemetry
                    const string v1_2_1_IndexedRAGMigrationId = "20261012_v1_2_1_NyayaPatha_Indexed_RAG_And_Telemetry";
                    bool isV121Applied = false;
                    using (var checkCmd = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_1_IndexedRAGMigrationId });
                        isV121Applied = (int)(checkCmd.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV121Applied)
                    {
                        var migTimer12 = Stopwatch.StartNew();
                        logger.LogInformation("Applying migration: {MigrationId} (Nyaya Patha Indexed RAG & Feedback)...", v1_2_1_IndexedRAGMigrationId);

                        string indexedRagSql = @"
                            IF NOT EXISTS (SELECT 1 FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE t.name = 'DOCUMENT_CHUNKS' AND s.name = 'dbo')
                            BEGIN
                                CREATE TABLE [dbo].[DOCUMENT_CHUNKS] (
                                    [ChunkID] BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                    [CaseType] NVARCHAR(50) NOT NULL,
                                    [CaseID] INT NOT NULL,
                                    [DocumentName] NVARCHAR(255) NOT NULL,
                                    [DocumentHash] NVARCHAR(64) NOT NULL,
                                    [PageNumber] INT NOT NULL CONSTRAINT [DF_DOCUMENT_CHUNKS_PageNumber] DEFAULT ((1)),
                                    [ChunkIndex] INT NOT NULL CONSTRAINT [DF_DOCUMENT_CHUNKS_ChunkIndex] DEFAULT ((1)),
                                    [Section] NVARCHAR(100) NULL,
                                    [ChunkText] NVARCHAR(MAX) NOT NULL,
                                    [TokenCount] INT NOT NULL CONSTRAINT [DF_DOCUMENT_CHUNKS_TokenCount] DEFAULT ((0)),
                                    [CreatedAt] DATETIME NOT NULL CONSTRAINT [DF_DOCUMENT_CHUNKS_CreatedAt] DEFAULT (GETDATE())
                                );
                                CREATE INDEX [IX_DOCUMENT_CHUNKS_Case] ON [dbo].[DOCUMENT_CHUNKS] ([CaseType], [CaseID]);
                                CREATE INDEX [IX_DOCUMENT_CHUNKS_Hash] ON [dbo].[DOCUMENT_CHUNKS] ([DocumentHash]);
                                CREATE INDEX [IX_DOCUMENT_CHUNKS_Created] ON [dbo].[DOCUMENT_CHUNKS] ([CreatedAt] DESC);
                            END;

                            IF NOT EXISTS (SELECT 1 FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE t.name = 'AI_MESSAGE_FEEDBACK' AND s.name = 'dbo')
                            BEGIN
                                CREATE TABLE [dbo].[AI_MESSAGE_FEEDBACK] (
                                    [FeedbackID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                    [MessageID] INT NOT NULL,
                                    [UserID] INT NOT NULL,
                                    [Rating] INT NOT NULL,
                                    [Category] NVARCHAR(50) NULL,
                                    [UserComment] NVARCHAR(MAX) NULL,
                                    [CreatedAt] DATETIME NOT NULL CONSTRAINT [DF_AI_FEEDBACK_CreatedAt] DEFAULT (GETDATE())
                                );
                                CREATE INDEX [IX_AI_FEEDBACK_Message] ON [dbo].[AI_MESSAGE_FEEDBACK] ([MessageID]);
                            END;

                            IF NOT EXISTS (SELECT 1 FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE t.name = 'AI_MESSAGES' AND s.name = 'dbo')
                            BEGIN
                                CREATE TABLE [dbo].[AI_MESSAGES] (
                                    [MessageID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                    [ConversationID] INT NOT NULL,
                                    [Role] NVARCHAR(20) NOT NULL,
                                    [MessageText] NVARCHAR(MAX) NOT NULL,
                                    [Model] NVARCHAR(100) NULL,
                                    [CreatedAt] DATETIME NOT NULL CONSTRAINT [DF_AI_MESSAGES_CreatedAt] DEFAULT (GETDATE())
                                );
                                CREATE INDEX [IX_AI_MESSAGES_ConversationID] ON [dbo].[AI_MESSAGES] ([ConversationID], [MessageID] ASC);
                            END;

                            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('[dbo].[AI_MESSAGES]') AND name = 'CitationsJson')
                            BEGIN
                                ALTER TABLE [dbo].[AI_MESSAGES] ADD [CitationsJson] NVARCHAR(MAX) NULL;
                            END;

                            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('[dbo].[AI_MESSAGES]') AND name = 'ExecutionTimeMs')
                            BEGIN
                                ALTER TABLE [dbo].[AI_MESSAGES] ADD [ExecutionTimeMs] INT NULL;
                            END;

                            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('[dbo].[AI_MESSAGES]') AND name = 'PromptTokens')
                            BEGIN
                                ALTER TABLE [dbo].[AI_MESSAGES] ADD [PromptTokens] INT NULL;
                            END;

                            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('[dbo].[AI_MESSAGES]') AND name = 'CompletionTokens')
                            BEGIN
                                ALTER TABLE [dbo].[AI_MESSAGES] ADD [CompletionTokens] INT NULL;
                            END;

                            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('[dbo].[AI_MESSAGES]') AND name = 'VerificationResultJson')
                            BEGIN
                                ALTER TABLE [dbo].[AI_MESSAGES] ADD [VerificationResultJson] NVARCHAR(MAX) NULL;
                            END;
                        ";

                        using (var schemaCmd = new SqlCommand(indexedRagSql, conn))
                        {
                            schemaCmd.CommandTimeout = 120;
                            schemaCmd.ExecuteNonQuery();
                        }

                        migTimer12.Stop();

                        string recordSql13 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd13 = new SqlCommand(recordSql13, conn))
                        {
                            recordCmd13.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_1_IndexedRAGMigrationId });
                            recordCmd13.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Nyaya Patha Indexed RAG Schema: DOCUMENT_CHUNKS, AI_MESSAGE_FEEDBACK & Telemetry" });
                            recordCmd13.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer12.ElapsedMilliseconds });
                            recordCmd13.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_2_1_IndexedRAGMigrationId, migTimer12.ElapsedMilliseconds);
                    }

                    // 14. Versioned Migration: V1_2_2_Add_Division_Controller_Role_And_Users
                    const string v1_2_2_DivisionControllerMigrationId = "V1_2_2_Add_Division_Controller_Role_And_Users";
                    bool isV122Applied = false;
                    using (var checkCmd14 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd14.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_2_DivisionControllerMigrationId });
                        isV122Applied = (int)(checkCmd14.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV122Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_2_2_DivisionControllerMigrationId);
                        var migTimer14 = Stopwatch.StartNew();

                        string dcSeedSql = @"
                            -- Ensure 'Division Controller' Role exists in ROLE_MASTER
                            IF NOT EXISTS (SELECT 1 FROM ROLE_MASTER WHERE RoleName = 'Division Controller')
                            BEGIN
                                INSERT INTO ROLE_MASTER (RoleName, IsActive) VALUES ('Division Controller', 1);
                            END;

                            DECLARE @DcRoleID INT = (SELECT RoleID FROM ROLE_MASTER WHERE RoleName = 'Division Controller');
                            DECLARE @DefaultPwd NVARCHAR(256) = '8D969EEF6ECAD3C29A3A629280E686CF0C3F5D5A86AFF3CA12020C923ADC6C92'; -- Standard default 123456

                            -- Seed DC accounts for all 10 operating divisions
                            -- 1. Bagalkot (Division 1)
                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'DC_BGK')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('DC_BGK', @DefaultPwd, 'Division Controller (Bagalkot)', 'dc_bgk@nwkrtc.in', '9800000001', @DcRoleID, 1, 1, GETDATE());

                            -- 2. Belagavi (Division 2)
                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'DC_BGM')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('DC_BGM', @DefaultPwd, 'Division Controller (Belagavi)', 'dc_bgm@nwkrtc.in', '9800000002', @DcRoleID, 2, 1, GETDATE());

                            -- 3. Chikkodi (Division 4)
                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'DC_CKD')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('DC_CKD', @DefaultPwd, 'Division Controller (Chikkodi)', 'dc_ckd@nwkrtc.in', '9800000004', @DcRoleID, 4, 1, GETDATE());

                            -- 4. Dharwad Rural (Division 6)
                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'DC_DWR')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('DC_DWR', @DefaultPwd, 'Division Controller (Dharwad)', 'dc_dwr@nwkrtc.in', '9800000006', @DcRoleID, 6, 1, GETDATE());

                            -- 5. Gadag (Division 7)
                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'DC_GDG')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('DC_GDG', @DefaultPwd, 'Division Controller (Gadag)', 'dc_gdg@nwkrtc.in', '9800000007', @DcRoleID, 7, 1, GETDATE());

                            -- 6. Hubballi Rural (Division 8)
                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'DC_HBL')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('DC_HBL', @DefaultPwd, 'Division Controller (Hubballi Rural)', 'dc_hbl@nwkrtc.in', '9800000008', @DcRoleID, 8, 1, GETDATE());

                            -- 7. Hubballi-Dharwad City (Division 9)
                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'DC_HDC')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('DC_HDC', @DefaultPwd, 'Division Controller (HD City)', 'dc_hdc@nwkrtc.in', '9800000009', @DcRoleID, 9, 1, GETDATE());

                            -- 8. Haveri (Division 10)
                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'DC_HVR')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('DC_HVR', @DefaultPwd, 'Division Controller (Haveri)', 'dc_hvr@nwkrtc.in', '9800000010', @DcRoleID, 10, 1, GETDATE());

                            -- 9. Uttara Kannada / Karwar (Division 11)
                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'DC_NKD')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('DC_NKD', @DefaultPwd, 'Division Controller (Uttara Kannada)', 'dc_nkd@nwkrtc.in', '9800000011', @DcRoleID, 11, 1, GETDATE());

                            -- 10. Regional Workshop Hubballi (Division 12)
                            IF NOT EXISTS (SELECT 1 FROM USERS WHERE Username = 'DC_RWH')
                                INSERT INTO USERS (Username, PasswordHash, FullName, Email, Mobile, RoleID, DivisionID, IsActive, CreatedDate)
                                VALUES ('DC_RWH', @DefaultPwd, 'Division Controller (Regional Workshop)', 'dc_rwh@nwkrtc.in', '9800000012', @DcRoleID, 12, 1, GETDATE());
                        ";

                        using (var dcCmd = new SqlCommand(dcSeedSql, conn))
                        {
                            dcCmd.CommandTimeout = 60;
                            dcCmd.ExecuteNonQuery();
                        }

                        migTimer14.Stop();

                        string recordSql14 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd14 = new SqlCommand(recordSql14, conn))
                        {
                            recordCmd14.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_2_DivisionControllerMigrationId });
                            recordCmd14.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Add Division Controller role to ROLE_MASTER and seed divisional DC accounts (DC_HBL, DC_BGM, etc.)" });
                            recordCmd14.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer14.ElapsedMilliseconds });
                            recordCmd14.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_2_2_DivisionControllerMigrationId, migTimer14.ElapsedMilliseconds);
                    }

                    // 19. Migration: CASE_ACTIVITY_LOGS MacAddress column
                    const string v1_2_3_MacAddressMigrationId = "20261016_v1_2_3_Case_Activity_Logs_MacAddress";
                    bool isV123Applied = false;
                    using (var checkCmd15 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd15.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_3_MacAddressMigrationId });
                        isV123Applied = (int)(checkCmd15.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV123Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_2_3_MacAddressMigrationId);
                        var migTimer15 = Stopwatch.StartNew();

                        string alterSql = @"
                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'CASE_ACTIVITY_LOGS' AND COLUMN_NAME = 'MacAddress')
                            BEGIN
                                ALTER TABLE [dbo].[CASE_ACTIVITY_LOGS] ADD [MacAddress] NVARCHAR(50) NULL;
                            END";

                        using (var alterCmd = new SqlCommand(alterSql, conn))
                        {
                            alterCmd.CommandTimeout = 60;
                            alterCmd.ExecuteNonQuery();
                        }

                        migTimer15.Stop();

                        string recordSql15 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd15 = new SqlCommand(recordSql15, conn))
                        {
                            recordCmd15.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_3_MacAddressMigrationId });
                            recordCmd15.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Add MacAddress column to CASE_ACTIVITY_LOGS for client hardware network tracking" });
                            recordCmd15.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer15.ElapsedMilliseconds });
                            recordCmd15.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_2_3_MacAddressMigrationId, migTimer15.ElapsedMilliseconds);
                    }

                    // 20. Migration: ORGANIZATION_SETTINGS table and baseline seed for configurable branding
                    const string v1_2_4_OrgSettingsMigrationId = "20261028_v1_2_4_Organization_Settings_Branding";
                    bool isV124Applied = false;
                    using (var checkCmd16 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd16.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_4_OrgSettingsMigrationId });
                        isV124Applied = (int)(checkCmd16.ExecuteScalar() ?? 0) > 0;
                    }

                    if (!isV124Applied)
                    {
                        logger.LogInformation("Applying migration {MigrationId}...", v1_2_4_OrgSettingsMigrationId);
                        var migTimer16 = Stopwatch.StartNew();

                        string orgSettingsSql = @"
                            IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 'ORGANIZATION_SETTINGS')
                            BEGIN
                                CREATE TABLE [dbo].[ORGANIZATION_SETTINGS] (
                                    [Id] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                    [OrganizationNameEnglish] NVARCHAR(250) NOT NULL,
                                    [OrganizationNameKannada] NVARCHAR(250) NOT NULL,
                                    [OrganizationShortName] NVARCHAR(50) NOT NULL,
                                    [LogoPath] NVARCHAR(500) NOT NULL DEFAULT '/images/logo.jpg',
                                    [FaviconPath] NVARCHAR(500) NULL DEFAULT '/favicon.ico',
                                    [Address] NVARCHAR(500) NULL,
                                    [ContactEmail] NVARCHAR(150) NULL,
                                    [ContactPhone] NVARCHAR(50) NULL,
                                    [UpdatedAt] DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                                    [UpdatedBy] NVARCHAR(100) NULL,
                                    [RowVersion] ROWVERSION NOT NULL
                                );
                            END

                            IF NOT EXISTS (SELECT 1 FROM [dbo].[ORGANIZATION_SETTINGS])
                            BEGIN
                                INSERT INTO [dbo].[ORGANIZATION_SETTINGS] (
                                    [OrganizationNameEnglish],
                                    [OrganizationNameKannada],
                                    [OrganizationShortName],
                                    [LogoPath],
                                    [FaviconPath],
                                    [Address],
                                    [ContactEmail],
                                    [ContactPhone],
                                    [UpdatedAt],
                                    [UpdatedBy]
                                )
                                VALUES (
                                    N'North Western Karnataka Road Transport Corporation',
                                    N'ವಾಯವ್ಯ ಕರ್ನಾಟಕ ರಸ್ತೆ ಸಾರಿಗೆ ಸಂಸ್ಥೆ',
                                    N'NWKRTC',
                                    N'/images/logo.jpg',
                                    N'/favicon.ico',
                                    N'Central Office, Gokul Road, Hubballi - 580030',
                                    N'clo@nwkrtc.in',
                                    N'0836-2237200',
                                    SYSUTCDATETIME(),
                                    N'SYSTEM_INITIAL_SEED'
                                );
                            END";

                        using (var orgCmd = new SqlCommand(orgSettingsSql, conn))
                        {
                            orgCmd.CommandTimeout = 60;
                            orgCmd.ExecuteNonQuery();
                        }

                        migTimer16.Stop();

                        string recordSql16 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd16 = new SqlCommand(recordSql16, conn))
                        {
                            recordCmd16.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_4_OrgSettingsMigrationId });
                            recordCmd16.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Create ORGANIZATION_SETTINGS table with Unicode Kannada support and seed default NWKRTC branding" });
                            recordCmd16.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer16.ElapsedMilliseconds });
                            recordCmd16.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_2_4_OrgSettingsMigrationId, migTimer16.ElapsedMilliseconds);
                    }

                    // 17. Filtered Indexes for Active Hearings and High Court listings (V017)
                    const string v1_2_5_ActiveHearingsIndexesMigrationId = "20261029_v1_2_5_Active_Hearings_Filtered_Indexes";
                    bool applyMig17 = false;
                    using (var checkCmd17 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd17.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_5_ActiveHearingsIndexesMigrationId });
                        applyMig17 = ((int?)checkCmd17.ExecuteScalar() ?? 0) == 0;
                    }

                    if (applyMig17)
                    {
                        var migTimer17 = Stopwatch.StartNew();
                        logger.LogInformation("Applying migration {MigrationId}...", v1_2_5_ActiveHearingsIndexesMigrationId);

                        string mig17Sql = @"
                            -- Filtered index on MVC_CASES for fast Active Cases and Hearing Date queries
                            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MVC_CASES_ActiveHearings' AND object_id = OBJECT_ID('dbo.MVC_CASES'))
                            BEGIN
                                CREATE NONCLUSTERED INDEX IX_MVC_CASES_ActiveHearings
                                ON dbo.MVC_CASES (PendDispStatus, NextHearingDate)
                                INCLUDE (CaseID, CNRNumber, MVCNo, MVCYear, CourtHall, EstCode)
                                WHERE (PendDispStatus IS NULL OR PendDispStatus <> 'D');
                            END

                            -- Filtered index on LABOUR_CASES for fast Active Cases, Writs, and Hearing Date queries
                            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LABOUR_CASES_ActiveHearings' AND object_id = OBJECT_ID('dbo.LABOUR_CASES'))
                            BEGIN
                                CREATE NONCLUSTERED INDEX IX_LABOUR_CASES_ActiveHearings
                                ON dbo.LABOUR_CASES (PendDispStatus, NextHearingDate)
                                INCLUDE (CaseID, CNRNumber, CO_WP_CNRNumber, CO_WA_CNRNumber, CaseNumber, EstName)
                                WHERE (PendDispStatus IS NULL OR PendDispStatus <> 'D');
                            END

                            -- Index on APPEAL_DETAILS for fast CNR cross-referencing and live cause list updates
                            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_APPEAL_DETAILS_Cnrs' AND object_id = OBJECT_ID('dbo.APPEAL_DETAILS'))
                            BEGIN
                                CREATE NONCLUSTERED INDEX IX_APPEAL_DETAILS_Cnrs
                                ON dbo.APPEAL_DETAILS (CorpMFACNRNumber, ClaimantMFACNRNumber)
                                INCLUDE (AppealID, CaseID, HighCourtBench, CourtHall, CorpMFANextHearingDate, ClaimantMFANextHearingDate);
                            END
                        ";

                        using (var migCmd17 = new SqlCommand(mig17Sql, conn))
                        {
                            migCmd17.CommandTimeout = 180;
                            migCmd17.ExecuteNonQuery();
                        }

                        string recordSql17 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd17 = new SqlCommand(recordSql17, conn))
                        {
                            recordCmd17.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_5_ActiveHearingsIndexesMigrationId });
                            recordCmd17.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Create filtered indexes for active hearings on MVC_CASES, LABOUR_CASES and APPEAL_DETAILS" });
                            recordCmd17.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer17.ElapsedMilliseconds });
                            recordCmd17.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_2_5_ActiveHearingsIndexesMigrationId, migTimer17.ElapsedMilliseconds);
                    }

                    // 18. Deduplicate LABOUR_CASES, repoint child tables, and add unique filtered index (V1_2_6)
                    const string v1_2_6_DeduplicateLabourCasesMigrationId = "20261107_v1_2_6_Deduplicate_Labour_Cases_And_Add_Unique_Index";
                    bool applyMig18 = false;
                    using (var checkCmd18 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd18.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_6_DeduplicateLabourCasesMigrationId });
                        applyMig18 = ((int?)checkCmd18.ExecuteScalar() ?? 0) == 0;
                    }

                    if (applyMig18)
                    {
                        var migTimer18 = Stopwatch.StartNew();
                        logger.LogInformation("Applying migration {MigrationId}...", v1_2_6_DeduplicateLabourCasesMigrationId);

                        string mig18Sql = @"
                            -- Step 1: Create a staging table for duplicate mapping (DupCaseID -> MasterCaseID)
                            IF OBJECT_ID('tempdb..#LabourDups') IS NOT NULL DROP TABLE #LabourDups;

                            CREATE TABLE #LabourDups (
                                DupCaseID INT NOT NULL PRIMARY KEY,
                                MasterCaseID INT NOT NULL,
                                DivisionID INT,
                                CaseNumber NVARCHAR(100),
                                CaseYear INT
                            );

                            -- Identify duplicate records partitioned by DivisionID, CourtID, CaseYear, and normalized CaseNumber
                            ;WITH CleanCases AS (
                                SELECT 
                                    CaseID,
                                    DivisionID,
                                    CourtID,
                                    CaseYear,
                                    CaseNumber,
                                    CNRNumber,
                                    CreatedDate,
                                    ROW_NUMBER() OVER (
                                        PARTITION BY DivisionID, CourtID, CaseYear, REPLACE(LTRIM(RTRIM(CaseNumber)), ' ', '')
                                        ORDER BY 
                                            CASE WHEN CNRNumber IS NOT NULL AND LTRIM(RTRIM(CNRNumber)) <> '' THEN 0 ELSE 1 END,
                                            CreatedDate DESC, 
                                            CaseID DESC
                                    ) AS RowNum,
                                    FIRST_VALUE(CaseID) OVER (
                                        PARTITION BY DivisionID, CourtID, CaseYear, REPLACE(LTRIM(RTRIM(CaseNumber)), ' ', '')
                                        ORDER BY 
                                            CASE WHEN CNRNumber IS NOT NULL AND LTRIM(RTRIM(CNRNumber)) <> '' THEN 0 ELSE 1 END,
                                            CreatedDate DESC, 
                                            CaseID DESC
                                    ) AS MasterID
                                FROM LABOUR_CASES
                                WHERE CaseNumber IS NOT NULL 
                                  AND LTRIM(RTRIM(CaseNumber)) <> ''
                                  AND CourtID IS NOT NULL
                                  AND CaseYear IS NOT NULL
                            )
                            INSERT INTO #LabourDups (DupCaseID, MasterCaseID, DivisionID, CaseNumber, CaseYear)
                            SELECT CaseID, MasterID, DivisionID, CaseNumber, CaseYear
                            FROM CleanCases
                            WHERE RowNum > 1;

                            -- Also detect duplicates with identical CNRNumber within the same Division
                            ;WITH CnrCases AS (
                                SELECT 
                                    CaseID,
                                    DivisionID,
                                    CaseNumber,
                                    CaseYear,
                                    CNRNumber,
                                    ROW_NUMBER() OVER (
                                        PARTITION BY DivisionID, UPPER(LTRIM(RTRIM(CNRNumber)))
                                        ORDER BY CreatedDate DESC, CaseID DESC
                                    ) AS RowNum,
                                    FIRST_VALUE(CaseID) OVER (
                                        PARTITION BY DivisionID, UPPER(LTRIM(RTRIM(CNRNumber)))
                                        ORDER BY CreatedDate DESC, CaseID DESC
                                    ) AS MasterID
                                FROM LABOUR_CASES
                                WHERE CNRNumber IS NOT NULL 
                                  AND LEN(LTRIM(RTRIM(CNRNumber))) = 16
                                  AND CaseID NOT IN (SELECT DupCaseID FROM #LabourDups)
                            )
                            INSERT INTO #LabourDups (DupCaseID, MasterCaseID, DivisionID, CaseNumber, CaseYear)
                            SELECT c.CaseID, c.MasterID, c.DivisionID, c.CaseNumber, c.CaseYear
                            FROM CnrCases c
                            WHERE c.RowNum > 1
                              AND c.CaseID NOT IN (SELECT DupCaseID FROM #LabourDups);

                            -- Step 2: Repoint all dependent child tables from duplicate CaseIDs to MasterCaseIDs
                            IF EXISTS (SELECT 1 FROM #LabourDups)
                            BEGIN
                                -- 2.1 Clean/repoint LABOUR_CASE_VIEW_TRACKING
                                IF OBJECT_ID('LABOUR_CASE_VIEW_TRACKING', 'U') IS NOT NULL
                                BEGIN
                                    DELETE vt
                                    FROM LABOUR_CASE_VIEW_TRACKING vt
                                    INNER JOIN #LabourDups d ON vt.CaseID = d.DupCaseID
                                    WHERE EXISTS (
                                        SELECT 1 FROM LABOUR_CASE_VIEW_TRACKING m 
                                        WHERE m.CaseID = d.MasterCaseID
                                    );

                                    UPDATE vt
                                    SET vt.CaseID = d.MasterCaseID
                                    FROM LABOUR_CASE_VIEW_TRACKING vt
                                    INNER JOIN #LabourDups d ON vt.CaseID = d.DupCaseID;
                                END

                                -- 2.2 Repoint LABOUR_SERVICE_MATTERS
                                IF OBJECT_ID('LABOUR_SERVICE_MATTERS', 'U') IS NOT NULL
                                BEGIN
                                    UPDATE s
                                    SET s.CaseID = d.MasterCaseID
                                    FROM LABOUR_SERVICE_MATTERS s
                                    INNER JOIN #LabourDups d ON s.CaseID = d.DupCaseID;
                                END

                                -- 2.3 Repoint LABOUR_EP_DETAILS
                                IF OBJECT_ID('LABOUR_EP_DETAILS', 'U') IS NOT NULL
                                BEGIN
                                    UPDATE ep
                                    SET ep.CaseID = d.MasterCaseID
                                    FROM LABOUR_EP_DETAILS ep
                                    INNER JOIN #LabourDups d ON ep.CaseID = d.DupCaseID;
                                END

                                -- 2.4 Repoint LABOUR_ARISING_APPLICATIONS
                                IF OBJECT_ID('LABOUR_ARISING_APPLICATIONS', 'U') IS NOT NULL
                                BEGIN
                                    UPDATE a
                                    SET a.ParentCaseID = d.MasterCaseID
                                    FROM LABOUR_ARISING_APPLICATIONS a
                                    INNER JOIN #LabourDups d ON a.ParentCaseID = d.DupCaseID;
                                END

                                -- 2.5 Repoint LABOUR_CASE_HISTORY
                                IF OBJECT_ID('LABOUR_CASE_HISTORY', 'U') IS NOT NULL
                                BEGIN
                                    UPDATE h
                                    SET h.CaseID = d.MasterCaseID
                                    FROM LABOUR_CASE_HISTORY h
                                    INNER JOIN #LabourDups d ON h.CaseID = d.DupCaseID;
                                END

                                -- 2.6 Repoint LABOUR_CASE_EVIDENCE
                                IF OBJECT_ID('LABOUR_CASE_EVIDENCE', 'U') IS NOT NULL
                                BEGIN
                                    UPDATE e
                                    SET e.CaseID = d.MasterCaseID
                                    FROM LABOUR_CASE_EVIDENCE e
                                    INNER JOIN #LabourDups d ON e.CaseID = d.DupCaseID;
                                END

                                -- 2.7 Repoint LABOUR_CONNECTED_CASES
                                IF OBJECT_ID('LABOUR_CONNECTED_CASES', 'U') IS NOT NULL
                                BEGIN
                                    UPDATE cc
                                    SET cc.CaseID = d.MasterCaseID
                                    FROM LABOUR_CONNECTED_CASES cc
                                    INNER JOIN #LabourDups d ON cc.CaseID = d.DupCaseID;
                                END

                                -- 2.8 Repoint LABOUR_REINSTATED_DOCUMENTS
                                IF OBJECT_ID('LABOUR_REINSTATED_DOCUMENTS', 'U') IS NOT NULL
                                BEGIN
                                    UPDATE rd
                                    SET rd.CaseID = d.MasterCaseID
                                    FROM LABOUR_REINSTATED_DOCUMENTS rd
                                    INNER JOIN #LabourDups d ON rd.CaseID = d.DupCaseID;
                                END

                                -- 2.9 Repoint LABOUR_ENCLOSED_DOCS
                                IF OBJECT_ID('LABOUR_ENCLOSED_DOCS', 'U') IS NOT NULL
                                BEGIN
                                    UPDATE ed
                                    SET ed.CaseID = d.MasterCaseID
                                    FROM LABOUR_ENCLOSED_DOCS ed
                                    INNER JOIN #LabourDups d ON ed.CaseID = d.DupCaseID;
                                END

                                -- 2.10 Repoint CASE_NOTINGS
                                IF OBJECT_ID('CASE_NOTINGS', 'U') IS NOT NULL
                                BEGIN
                                    UPDATE cn
                                    SET cn.CaseID = d.MasterCaseID
                                    FROM CASE_NOTINGS cn
                                    INNER JOIN #LabourDups d ON cn.CaseType = 'LABOUR' AND cn.CaseID = d.DupCaseID;
                                END

                                -- Step 3: Delete the redundant duplicate cases from LABOUR_CASES
                                DELETE c
                                FROM LABOUR_CASES c
                                INNER JOIN #LabourDups d ON c.CaseID = d.DupCaseID;
                            END

                            IF OBJECT_ID('tempdb..#LabourDups') IS NOT NULL DROP TABLE #LabourDups;

                            -- Step 4: Add Unique Filtered Index on (DivisionID, CourtID, CaseYear, CaseNumber)
                            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_LABOUR_CASES_Div_Court_Year_Num' AND object_id = OBJECT_ID('LABOUR_CASES'))
                            BEGIN
                                CREATE UNIQUE NONCLUSTERED INDEX UX_LABOUR_CASES_Div_Court_Year_Num
                                ON LABOUR_CASES (DivisionID, CourtID, CaseYear, CaseNumber)
                                WHERE CaseNumber IS NOT NULL AND CourtID IS NOT NULL AND CaseYear IS NOT NULL;
                            END
                        ";

                        using (var migCmd18 = new SqlCommand(mig18Sql, conn))
                        {
                            migCmd18.CommandTimeout = 180;
                            migCmd18.ExecuteNonQuery();
                        }

                        string recordSql18 = @"
                            INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                            VALUES (@id, @desc, @time)";
                        using (var recordCmd18 = new SqlCommand(recordSql18, conn))
                        {
                            recordCmd18.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_6_DeduplicateLabourCasesMigrationId });
                            recordCmd18.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Deduplicate existing LABOUR_CASES, repoint child tables, and create unique filtered index on (DivisionID, CourtID, CaseYear, CaseNumber)" });
                            recordCmd18.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer18.ElapsedMilliseconds });
                            recordCmd18.ExecuteNonQuery();
                        }
                        logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_2_6_DeduplicateLabourCasesMigrationId, migTimer18.ElapsedMilliseconds);
                    }

                    // 19. Migration: Create MVC_CASE_DOCUMENTS table
                    const string v1_2_7_MvcCaseDocumentsMigrationId = "20261112_v1_2_7_Create_MVC_CASE_DOCUMENTS_Table";
                    using (var checkCmd19 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd19.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_7_MvcCaseDocumentsMigrationId });
                        bool isMig19Applied = ((int?)checkCmd19.ExecuteScalar() ?? 0) > 0;

                        if (!isMig19Applied)
                        {
                            logger.LogInformation("Applying migration {MigrationId}: Create MVC_CASE_DOCUMENTS table...", v1_2_7_MvcCaseDocumentsMigrationId);
                            var migTimer19 = Stopwatch.StartNew();

                            string mig19Sql = @"
                                IF OBJECT_ID('MVC_CASE_DOCUMENTS', 'U') IS NULL
                                BEGIN
                                    CREATE TABLE MVC_CASE_DOCUMENTS (
                                        DocumentID INT IDENTITY(1,1) PRIMARY KEY,
                                        CaseID INT NOT NULL,
                                        DocumentName NVARCHAR(500) NOT NULL,
                                        DocumentPath NVARCHAR(1000) NOT NULL,
                                        UploadedDate DATETIME NOT NULL DEFAULT GETDATE(),
                                        UploadedBy INT NULL,
                                        Remarks NVARCHAR(MAX) NULL,
                                        CONSTRAINT FK_MVC_CaseDocs_CaseID FOREIGN KEY (CaseID) REFERENCES MVC_CASES(CaseID) ON DELETE CASCADE
                                    );
                                    CREATE NONCLUSTERED INDEX IX_MVC_CASE_DOCUMENTS_CaseID ON MVC_CASE_DOCUMENTS (CaseID);
                                END
                            ";

                            using (var migCmd19 = new SqlCommand(mig19Sql, conn))
                            {
                                migCmd19.CommandTimeout = 120;
                                migCmd19.ExecuteNonQuery();
                            }

                            string recordSql19 = @"
                                INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                                VALUES (@id, @desc, @time)";
                            using (var recordCmd19 = new SqlCommand(recordSql19, conn))
                            {
                                recordCmd19.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_7_MvcCaseDocumentsMigrationId });
                                recordCmd19.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Create MVC_CASE_DOCUMENTS table for user uploaded supplementary case files" });
                                recordCmd19.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer19.ElapsedMilliseconds });
                                recordCmd19.ExecuteNonQuery();
                            }
                            logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_2_7_MvcCaseDocumentsMigrationId, migTimer19.ElapsedMilliseconds);
                        }
                    }

                    // 20. Migration: Covering Nonclustered Indexes for Dashboard, Hearings, and Case Queries
                    const string v1_2_8_CoveringIndexesMigrationId = "20261121_v1_2_8_Dashboard_And_Case_Query_Covering_Indexes";
                    using (var checkCmd20 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd20.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_8_CoveringIndexesMigrationId });
                        bool isMig20Applied = ((int?)checkCmd20.ExecuteScalar() ?? 0) > 0;

                        if (!isMig20Applied)
                        {
                            logger.LogInformation("Applying migration {MigrationId}: Creating dashboard and query covering indexes...", v1_2_8_CoveringIndexesMigrationId);
                            var migTimer20 = Stopwatch.StartNew();

                            string mig20Sql = @"
                                SET QUOTED_IDENTIFIER ON;
                                SET ANSI_NULLS ON;

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MVC_CASES_Division_NextHearing' AND object_id = OBJECT_ID('MVC_CASES'))
                                    CREATE NONCLUSTERED INDEX IX_MVC_CASES_Division_NextHearing ON MVC_CASES (DivisionID, NextHearingDate)
                                    INCLUDE (CaseID, MVCNo, MVCYear, MACTID, DisposalResult, CreatedAt, CNRNumber, CurrentStage);

                                IF EXISTS (
                                    SELECT 1 FROM sys.indexes i 
                                    WHERE i.name = 'IX_MVC_CASES_ThirdParty_Division' 
                                      AND i.object_id = OBJECT_ID('dbo.MVC_CASES')
                                      AND NOT EXISTS (
                                          SELECT 1 FROM sys.index_columns ic 
                                          JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
                                          WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND c.name = 'CreatedAt' AND ic.is_included_column = 1
                                      )
                                )
                                    DROP INDEX [IX_MVC_CASES_ThirdParty_Division] ON [dbo].[MVC_CASES];

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MVC_CASES_ThirdParty_Division' AND object_id = OBJECT_ID('MVC_CASES'))
                                    CREATE NONCLUSTERED INDEX IX_MVC_CASES_ThirdParty_Division ON MVC_CASES (ThirdPartyFlag, DivisionID)
                                    INCLUDE (CaseID, MVCNo, MVCYear, VehicleNo, ClaimAmount, AdvocateName, DisposalResult, DisposalStatus, NextHearingDate, CreatedAt, MACTID);

                                IF EXISTS (
                                    SELECT 1 FROM sys.indexes i 
                                    WHERE i.name = 'IX_MVC_CASES_Transfers' 
                                      AND i.object_id = OBJECT_ID('dbo.MVC_CASES')
                                      AND NOT EXISTS (
                                          SELECT 1 FROM sys.index_columns ic 
                                          JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
                                          WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND c.name = 'MVCYear' AND ic.is_included_column = 1
                                      )
                                )
                                    DROP INDEX [IX_MVC_CASES_Transfers] ON [dbo].[MVC_CASES];

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MVC_CASES_Transfers' AND object_id = OBJECT_ID('MVC_CASES'))
                                    CREATE NONCLUSTERED INDEX IX_MVC_CASES_Transfers ON MVC_CASES (DivisionID, IsTransferViewed, TransferredFromDivisionID)
                                    INCLUDE (TransferDate, CaseID, MVCNo, MVCYear);

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LABOUR_CASES_Division_NextHearing' AND object_id = OBJECT_ID('LABOUR_CASES'))
                                    CREATE NONCLUSTERED INDEX IX_LABOUR_CASES_Division_NextHearing ON LABOUR_CASES (DivisionID, NextHearingDate)
                                    INCLUDE (CaseID, CaseType, CaseNumber, CaseYear, CourtID, DisposalResult, CreatedDate, CNRNumber, CurrentStage, CO_StayComplianceDate, DisposalDate, OtherCourtDetails, CaseStatus);

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_GRA_CASES_Division_NextHearing' AND object_id = OBJECT_ID('GRA_CASES'))
                                    CREATE NONCLUSTERED INDEX IX_GRA_CASES_Division_NextHearing ON GRA_CASES (DivisionCode, NextHearingDate)
                                    INCLUDE (CaseID, PGANumber, CourtType, DisposalResult, CreatedDate, CurrentStage, StayComplianceDate, DisposalDate, ClaimantName);

                                IF EXISTS (
                                    SELECT 1 FROM sys.indexes i 
                                    WHERE i.name = 'IX_MVC_CASE_ADVERSE_Forwarding_AwardDate' 
                                      AND i.object_id = OBJECT_ID('dbo.MVC_CASE_ADVERSE_DETAILS')
                                      AND NOT EXISTS (
                                          SELECT 1 FROM sys.index_columns ic 
                                          JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
                                          WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND c.name = 'AwardAmount' AND ic.is_included_column = 1
                                      )
                                )
                                    DROP INDEX [IX_MVC_CASE_ADVERSE_Forwarding_AwardDate] ON [dbo].[MVC_CASE_ADVERSE_DETAILS];

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MVC_CASE_ADVERSE_Forwarding_AwardDate' AND object_id = OBJECT_ID('MVC_CASE_ADVERSE_DETAILS'))
                                    CREATE NONCLUSTERED INDEX IX_MVC_CASE_ADVERSE_Forwarding_AwardDate ON MVC_CASE_ADVERSE_DETAILS (ForwardingStatus, AwardDate)
                                    INCLUDE (CaseID, AwardAmount);

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_APPEAL_DETAILS_Compliance_Status' AND object_id = OBJECT_ID('APPEAL_DETAILS'))
                                    CREATE NONCLUSTERED INDEX IX_APPEAL_DETAILS_Compliance_Status ON APPEAL_DETAILS (FinalComplianceDate)
                                    INCLUDE (CaseID, InitialAction, CorpSCStatus, CorpSCNumber, ClaimantSCStatus, ClaimantSCNumber);

                                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OTHER_CASES_Division_Hearing' AND object_id = OBJECT_ID('OTHER_CASES'))
                                    CREATE NONCLUSTERED INDEX IX_OTHER_CASES_Division_Hearing ON OTHER_CASES (DivisionID, NextDateOfHearing)
                                    INCLUDE (CaseID, CaseType, CaseNumber, CaseYear, Court, DisposalStatus, CreatedDate, CaseStage);
                            ";

                            using (var migCmd20 = new SqlCommand(mig20Sql, conn))
                            {
                                migCmd20.CommandTimeout = 180;
                                migCmd20.ExecuteNonQuery();
                            }

                            string recordSql20 = @"
                                INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                                VALUES (@id, @desc, @time)";
                            using (var recordCmd20 = new SqlCommand(recordSql20, conn))
                            {
                                recordCmd20.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_8_CoveringIndexesMigrationId });
                                recordCmd20.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Create targeted covering nonclustered indexes for dashboard, hearings, transfers, adverse awards, and appeal queries" });
                                recordCmd20.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer20.ElapsedMilliseconds });
                                recordCmd20.ExecuteNonQuery();
                            }
                            logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_2_8_CoveringIndexesMigrationId, migTimer20.ElapsedMilliseconds);
                        }
                    }

                    // 21. Migration: Ensure MVC_CASES.TransferRemarks exists for CaseRepository.TransferCase
                    const string v1_2_9_TransferRemarksMigrationId = "20261217_v1_2_9_MVC_CASES_TransferRemarks";
                    using (var checkCmd21 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd21.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_9_TransferRemarksMigrationId });
                        bool isMig21Applied = ((int?)checkCmd21.ExecuteScalar() ?? 0) > 0;

                        if (!isMig21Applied)
                        {
                            var migTimer21 = Stopwatch.StartNew();
                            string mig21Sql = @"
                                IF EXISTS (SELECT 1 FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE t.name = 'MVC_CASES' AND s.name = 'dbo')
                                   AND NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'MVC_CASES' AND COLUMN_NAME = 'TransferRemarks')
                                BEGIN
                                    ALTER TABLE [dbo].[MVC_CASES] ADD [TransferRemarks] NVARCHAR(500) NULL;
                                END;";

                            using (var migCmd21 = new SqlCommand(mig21Sql, conn))
                            {
                                migCmd21.CommandTimeout = 120;
                                migCmd21.ExecuteNonQuery();
                            }

                            string recordSql21 = @"
                                INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                                VALUES (@id, @desc, @time)";
                            using (var recordCmd21 = new SqlCommand(recordSql21, conn))
                            {
                                recordCmd21.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_2_9_TransferRemarksMigrationId });
                                recordCmd21.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Add TransferRemarks column to MVC_CASES for division transfer remarks" });
                                recordCmd21.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer21.ElapsedMilliseconds });
                                recordCmd21.ExecuteNonQuery();
                            }
                            logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_2_9_TransferRemarksMigrationId, migTimer21.ElapsedMilliseconds);
                        }
                    }

                    // 22. Migration: Category A Schema Parity (MVC_CASES.FavorJudgmentPath, CASE_ORDERS, ECOURTS_TRACKED_CASES, CASE_HEARINGS_HISTORY, GRA_INTEREST_PAYMENTS)
                    const string v1_3_0_CategoryASchemaParityMigrationId = "20261217_v1_3_0_CategoryA_Schema_Parity";
                    using (var checkCmd22 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd22.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_3_0_CategoryASchemaParityMigrationId });
                        bool isMig22Applied = ((int?)checkCmd22.ExecuteScalar() ?? 0) > 0;

                        if (!isMig22Applied)
                        {
                            var migTimer22 = Stopwatch.StartNew();
                            string mig22Sql = @"
                                -- A8: Retain MVC_CASES.FavorJudgmentPath if dropped by legacy cleanup script
                                IF EXISTS (SELECT 1 FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE t.name = 'MVC_CASES' AND s.name = 'dbo')
                                   AND NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'MVC_CASES' AND COLUMN_NAME = 'FavorJudgmentPath')
                                BEGIN
                                    ALTER TABLE [dbo].[MVC_CASES] ADD [FavorJudgmentPath] NVARCHAR(500) NULL;
                                END;

                                -- A9: CASE_ORDERS parity between OrderPdfUrl/FetchedDate and ExternalUrl/CreatedDate
                                IF EXISTS (SELECT 1 FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE t.name = 'CASE_ORDERS' AND s.name = 'dbo')
                                BEGIN
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'CASE_ORDERS' AND COLUMN_NAME = 'OrderPdfUrl')
                                        ALTER TABLE [dbo].[CASE_ORDERS] ADD [OrderPdfUrl] NVARCHAR(500) NULL;
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'CASE_ORDERS' AND COLUMN_NAME = 'ExternalUrl')
                                        ALTER TABLE [dbo].[CASE_ORDERS] ADD [ExternalUrl] NVARCHAR(MAX) NULL;
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'CASE_ORDERS' AND COLUMN_NAME = 'FetchedDate')
                                        ALTER TABLE [dbo].[CASE_ORDERS] ADD [FetchedDate] DATETIME NULL CONSTRAINT [DF_CASE_ORDERS_FetchedDate] DEFAULT (GETDATE());
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'CASE_ORDERS' AND COLUMN_NAME = 'CreatedDate')
                                        ALTER TABLE [dbo].[CASE_ORDERS] ADD [CreatedDate] DATETIME NULL CONSTRAINT [DF_CASE_ORDERS_CreatedDate] DEFAULT (GETDATE());
                                END;

                                -- A10: CASE_HEARINGS_HISTORY bootstrap on fresh/unpatched DBs
                                IF NOT EXISTS (SELECT 1 FROM sys.tables t WHERE t.name = 'CASE_HEARINGS_HISTORY')
                                BEGIN
                                    CREATE TABLE [dbo].[CASE_HEARINGS_HISTORY] (
                                        [HearingID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                        [CNRNumber] NVARCHAR(50) NOT NULL,
                                        [HearingDate] DATE NOT NULL,
                                        [BusinessTransacted] NVARCHAR(MAX) NULL,
                                        [NextHearingDate] DATE NULL,
                                        [NextStage] NVARCHAR(255) NULL,
                                        [CreatedDate] DATETIME NULL CONSTRAINT [DF_CASE_HEARINGS_HISTORY_CreatedDate] DEFAULT (GETDATE())
                                    );
                                    CREATE NONCLUSTERED INDEX [IX_CASE_HEARINGS_HISTORY_CNR_Date] ON [dbo].[CASE_HEARINGS_HISTORY] ([CNRNumber], [HearingDate] DESC);
                                END;

                                -- A10: GRA_INTEREST_PAYMENTS parity when initialized via DBMigration.cs baseline
                                IF EXISTS (SELECT 1 FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE t.name = 'GRA_INTEREST_PAYMENTS' AND s.name = 'dbo')
                                BEGIN
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'GRA_INTEREST_PAYMENTS' AND COLUMN_NAME = 'InterestRate')
                                        ALTER TABLE [dbo].[GRA_INTEREST_PAYMENTS] ADD [InterestRate] DECIMAL(18, 2) NULL;
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'GRA_INTEREST_PAYMENTS' AND COLUMN_NAME = 'FromDate')
                                        ALTER TABLE [dbo].[GRA_INTEREST_PAYMENTS] ADD [FromDate] DATE NULL;
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'GRA_INTEREST_PAYMENTS' AND COLUMN_NAME = 'ToDate')
                                        ALTER TABLE [dbo].[GRA_INTEREST_PAYMENTS] ADD [ToDate] DATE NULL;
                                END;

                                -- A10: ECOURTS_TRACKED_CASES runtime columns across dbo and/or admin_Law schemas
                                DECLARE @TrackedSchema SYSNAME;
                                DECLARE tracked_schema_cursor CURSOR LOCAL FAST_FORWARD FOR
                                    SELECT s.name FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE t.name = 'ECOURTS_TRACKED_CASES';
                                OPEN tracked_schema_cursor;
                                FETCH NEXT FROM tracked_schema_cursor INTO @TrackedSchema;
                                WHILE @@FETCH_STATUS = 0
                                BEGIN
                                    DECLARE @QuotedTable NVARCHAR(300) = QUOTENAME(@TrackedSchema) + N'.[ECOURTS_TRACKED_CASES]';
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @TrackedSchema AND TABLE_NAME = 'ECOURTS_TRACKED_CASES' AND COLUMN_NAME = 'RawJson')
                                        EXEC(N'ALTER TABLE ' + @QuotedTable + N' ADD [RawJson] NVARCHAR(MAX) NULL;');
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @TrackedSchema AND TABLE_NAME = 'ECOURTS_TRACKED_CASES' AND COLUMN_NAME = 'Remarks')
                                        EXEC(N'ALTER TABLE ' + @QuotedTable + N' ADD [Remarks] NVARCHAR(MAX) NULL;');
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @TrackedSchema AND TABLE_NAME = 'ECOURTS_TRACKED_CASES' AND COLUMN_NAME = 'RemarkUpdatedDate')
                                        EXEC(N'ALTER TABLE ' + @QuotedTable + N' ADD [RemarkUpdatedDate] DATETIME NULL;');
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @TrackedSchema AND TABLE_NAME = 'ECOURTS_TRACKED_CASES' AND COLUMN_NAME = 'RemarkUpdatedBy')
                                        EXEC(N'ALTER TABLE ' + @QuotedTable + N' ADD [RemarkUpdatedBy] NVARCHAR(150) NULL;');
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @TrackedSchema AND TABLE_NAME = 'ECOURTS_TRACKED_CASES' AND COLUMN_NAME = 'CauseListNo')
                                        EXEC(N'ALTER TABLE ' + @QuotedTable + N' ADD [CauseListNo] NVARCHAR(100) NULL;');
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @TrackedSchema AND TABLE_NAME = 'ECOURTS_TRACKED_CASES' AND COLUMN_NAME = 'CauseListItemNo')
                                        EXEC(N'ALTER TABLE ' + @QuotedTable + N' ADD [CauseListItemNo] NVARCHAR(100) NULL;');
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @TrackedSchema AND TABLE_NAME = 'ECOURTS_TRACKED_CASES' AND COLUMN_NAME = 'AddedBy')
                                        EXEC(N'ALTER TABLE ' + @QuotedTable + N' ADD [AddedBy] NVARCHAR(150) NULL;');
                                    IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @TrackedSchema AND TABLE_NAME = 'ECOURTS_TRACKED_CASES' AND COLUMN_NAME = 'LastHearingDate')
                                        EXEC(N'ALTER TABLE ' + @QuotedTable + N' ADD [LastHearingDate] DATE NULL;');
                                    FETCH NEXT FROM tracked_schema_cursor INTO @TrackedSchema;
                                END;
                                CLOSE tracked_schema_cursor;
                                DEALLOCATE tracked_schema_cursor;";

                            using (var migCmd22 = new SqlCommand(mig22Sql, conn))
                            {
                                migCmd22.CommandTimeout = 180;
                                migCmd22.ExecuteNonQuery();
                            }

                            string recordSql22 = @"
                                INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs)
                                VALUES (@id, @desc, @time)";
                            using (var recordCmd22 = new SqlCommand(recordSql22, conn))
                            {
                                recordCmd22.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_3_0_CategoryASchemaParityMigrationId });
                                recordCmd22.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Ensure schema parity for MVC_CASES.FavorJudgmentPath, CASE_ORDERS, ECOURTS_TRACKED_CASES, CASE_HEARINGS_HISTORY, and GRA_INTEREST_PAYMENTS" });
                                recordCmd22.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer22.ElapsedMilliseconds });
                                recordCmd22.ExecuteNonQuery();
                            }
                            logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_3_0_CategoryASchemaParityMigrationId, migTimer22.ElapsedMilliseconds);
                        }
                    }

                    // 23. Migration: Deploy dbo.usp_GetNapixQuotaSummary (3-module 3,000/hr quota summary)
                    const string v1_3_1_NapixQuotaSprocMigrationId = "20261217_v1_3_1_Napix_Quota_Summary_Sproc";
                    using (var checkCmd23 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd23.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_3_1_NapixQuotaSprocMigrationId });
                        bool isMig23Applied = ((int?)checkCmd23.ExecuteScalar() ?? 0) > 0;

                        if (!isMig23Applied)
                        {
                            var migTimer23 = Stopwatch.StartNew();
                            using (var dropCmd = new SqlCommand("IF OBJECT_ID('dbo.usp_GetNapixQuotaSummary', 'P') IS NOT NULL DROP PROCEDURE dbo.usp_GetNapixQuotaSummary;", conn))
                            {
                                dropCmd.ExecuteNonQuery();
                            }

                            const string sprocSql23 = @"
                                CREATE PROCEDURE dbo.usp_GetNapixQuotaSummary
                                AS
                                BEGIN
                                    SET NOCOUNT ON;
                                    DECLARE @HourStart DATETIME2 = DATEADD(HOUR, -1, SYSUTCDATETIME());

                                    SELECT
                                        COUNT(*) AS TotalCallsThisHour,
                                        ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessfulCalls,
                                        ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls,
                                        3000 AS HourlyQuota,
                                        3000 - COUNT(*) AS RemainingQuota,
                                        CAST(COUNT(*) * 100.0 / 3000 AS DECIMAL(5,1)) AS UsedPercent
                                    FROM dbo.NAPIX_API_CALLS
                                    WHERE CalledAt >= @HourStart;

                                    SELECT
                                        m.ModuleName AS Module,
                                        ISNULL(c.TotalCalls, 0) AS TotalCallsThisHour,
                                        ISNULL(c.SuccessfulCalls, 0) AS SuccessfulCalls,
                                        ISNULL(c.FailedCalls, 0) AS FailedCalls,
                                        1000 AS HourlyQuota,
                                        1000 - ISNULL(c.TotalCalls, 0) AS RemainingQuota,
                                        CAST(ISNULL(c.TotalCalls, 0) * 100.0 / 1000 AS DECIMAL(5,1)) AS UsedPercent
                                    FROM (VALUES ('MVC'), ('Labour'), ('OtherCourts')) AS m(ModuleName)
                                    LEFT JOIN (
                                        SELECT
                                            CASE
                                                WHEN UPPER(Module) LIKE '%OTHER%' OR UPPER(Module) IN ('OS','PSC','CC','CONSUMER','LAC','ECA') THEN 'OtherCourts'
                                                WHEN UPPER(Module) LIKE '%LABOUR%' THEN 'Labour'
                                                ELSE 'MVC'
                                            END AS ModuleName,
                                            COUNT(*) AS TotalCalls,
                                            ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessfulCalls,
                                            ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls
                                        FROM dbo.NAPIX_API_CALLS
                                        WHERE CalledAt >= @HourStart
                                        GROUP BY
                                            CASE
                                                WHEN UPPER(Module) LIKE '%OTHER%' OR UPPER(Module) IN ('OS','PSC','CC','CONSUMER','LAC','ECA') THEN 'OtherCourts'
                                                WHEN UPPER(Module) LIKE '%LABOUR%' THEN 'Labour'
                                                ELSE 'MVC'
                                            END
                                    ) c ON m.ModuleName = c.ModuleName;

                                    SELECT Endpoint, Module, COUNT(*) AS TotalCalls,
                                           ISNULL(SUM(CASE WHEN IsSuccess=1 THEN 1 ELSE 0 END), 0) AS SuccessCalls,
                                           ISNULL(SUM(CASE WHEN IsSuccess=0 THEN 1 ELSE 0 END), 0) AS FailedCalls,
                                           ISNULL(AVG(DurationMs), 0) AS AvgDurationMs
                                    FROM dbo.NAPIX_API_CALLS WHERE CalledAt >= @HourStart
                                    GROUP BY Endpoint, Module ORDER BY TotalCalls DESC;

                                    SELECT DATEPART(MINUTE, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS MinuteIST,
                                           DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS HourIST,
                                           CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE) AS DateIST,
                                           COUNT(*) AS CallCount
                                    FROM dbo.NAPIX_API_CALLS WHERE CalledAt >= @HourStart
                                    GROUP BY DATEPART(MINUTE, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                             DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                             CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE)
                                    ORDER BY DateIST, HourIST, MinuteIST;

                                    SELECT DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))) AS HourIST,
                                           CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE) AS DateIST,
                                           COUNT(*) AS CallCount
                                    FROM dbo.NAPIX_API_CALLS WHERE CalledAt >= DATEADD(HOUR,-24,SYSUTCDATETIME())
                                    GROUP BY DATEPART(HOUR, DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt))),
                                             CAST(DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS DATE)
                                    ORDER BY DateIST, HourIST;

                                    SELECT TOP 50 CallID, Module,
                                           DATEADD(HOUR,5,DATEADD(MINUTE,30,CalledAt)) AS CalledAtIST,
                                           Endpoint, HttpStatus, IsSuccess, Username, CNRNumber, DurationMs
                                    FROM dbo.NAPIX_API_CALLS ORDER BY CallID DESC;
                                END;";

                            using (var createCmd = new SqlCommand(sprocSql23, conn))
                            {
                                createCmd.CommandTimeout = 120;
                                createCmd.ExecuteNonQuery();
                            }

                            using (var recordCmd23 = new SqlCommand("INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs) VALUES (@id, @desc, @time)", conn))
                            {
                                recordCmd23.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_3_1_NapixQuotaSprocMigrationId });
                                recordCmd23.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Deploy dbo.usp_GetNapixQuotaSummary via migration instead of HTTP GET handler" });
                                recordCmd23.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer23.ElapsedMilliseconds });
                                recordCmd23.ExecuteNonQuery();
                            }
                            logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_3_1_NapixQuotaSprocMigrationId, migTimer23.ElapsedMilliseconds);
                        }
                    }

                    // 24. Migration: Fix sp_ReserveNapixQuotaSlot retry delay when usage exceeds MaxCallsPerHour
                    const string v1_3_2_NapixQuotaBackoffFixId = "20261217_v1_3_2_Napix_Quota_Backoff_Fix";
                    using (var checkCmd24 = new SqlCommand("SELECT COUNT(*) FROM SCHEMA_MIGRATIONS WHERE MigrationID = @id", conn))
                    {
                        checkCmd24.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_3_2_NapixQuotaBackoffFixId });
                        bool isMig24Applied = ((int?)checkCmd24.ExecuteScalar() ?? 0) > 0;

                        if (!isMig24Applied)
                        {
                            var migTimer24 = Stopwatch.StartNew();
                            using (var dropCmd = new SqlCommand("IF OBJECT_ID('dbo.sp_ReserveNapixQuotaSlot', 'P') IS NOT NULL DROP PROCEDURE dbo.sp_ReserveNapixQuotaSlot;", conn))
                            {
                                dropCmd.ExecuteNonQuery();
                            }

                            const string reserveQuotaFixSql = @"
                                CREATE PROCEDURE dbo.sp_ReserveNapixQuotaSlot
                                    @Module NVARCHAR(20),
                                    @MaxCallsPerHour INT,
                                    @Reserved BIT OUTPUT,
                                    @CurrentUsage INT OUTPUT,
                                    @RetryAfterSeconds INT OUTPUT
                                AS
                                BEGIN
                                    SET NOCOUNT ON;
                                    SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
                                    BEGIN TRANSACTION;

                                    DECLARE @WindowStart DATETIME2 = DATEADD(MINUTE, -60, SYSUTCDATETIME());

                                    SELECT @CurrentUsage = COUNT(*)
                                    FROM dbo.NAPIX_API_CALLS WITH (UPDLOCK, HOLDLOCK)
                                    WHERE CalledAt >= @WindowStart
                                      AND (Module = @Module OR (@Module = 'MVC' AND Module IS NULL));

                                    DECLARE @InFlight INT = 0;
                                    SELECT @InFlight = COUNT(*)
                                    FROM dbo.NAPIX_SYNC_QUEUE WITH (UPDLOCK, HOLDLOCK)
                                    WHERE Module = @Module AND Status = 'Processing' AND LockedUntil > SYSUTCDATETIME();

                                    SET @CurrentUsage = @CurrentUsage + @InFlight;

                                    IF @CurrentUsage < @MaxCallsPerHour
                                    BEGIN
                                        SET @Reserved = 1;
                                        SET @RetryAfterSeconds = 0;
                                        COMMIT TRANSACTION;
                                    END
                                    ELSE
                                    BEGIN
                                        SET @Reserved = 0;
                                        ;WITH OrderedCalls AS (
                                            SELECT CalledAt, ROW_NUMBER() OVER (ORDER BY CalledAt DESC) AS rn
                                            FROM dbo.NAPIX_API_CALLS WITH (NOLOCK)
                                            WHERE CalledAt >= @WindowStart
                                              AND (Module = @Module OR (@Module = 'MVC' AND Module IS NULL))
                                        )
                                        SELECT @RetryAfterSeconds = DATEDIFF(SECOND, SYSUTCDATETIME(), DATEADD(MINUTE, 60, CalledAt)) + 2
                                        FROM OrderedCalls
                                        WHERE rn = @MaxCallsPerHour;

                                        IF @RetryAfterSeconds IS NULL OR @RetryAfterSeconds < 60
                                            SET @RetryAfterSeconds = 60;
                                        IF @RetryAfterSeconds > 3600
                                            SET @RetryAfterSeconds = 3600;
                                        COMMIT TRANSACTION;
                                    END
                                END;";

                            using (var createCmd = new SqlCommand(reserveQuotaFixSql, conn))
                            {
                                createCmd.CommandTimeout = 120;
                                createCmd.ExecuteNonQuery();
                            }

                            using (var recordCmd24 = new SqlCommand("INSERT INTO SCHEMA_MIGRATIONS (MigrationID, Description, ExecutionTimeMs) VALUES (@id, @desc, @time)", conn))
                            {
                                recordCmd24.Parameters.Add(new SqlParameter("@id", SqlDbType.NVarChar, 200) { Value = v1_3_2_NapixQuotaBackoffFixId });
                                recordCmd24.Parameters.Add(new SqlParameter("@desc", SqlDbType.NVarChar, 500) { Value = "Fix sp_ReserveNapixQuotaSlot RetryAfterSeconds window calculation when usage exceeds cap" });
                                recordCmd24.Parameters.Add(new SqlParameter("@time", SqlDbType.Int) { Value = (int)migTimer24.ElapsedMilliseconds });
                                recordCmd24.ExecuteNonQuery();
                            }
                            logger.LogInformation("Migration {MigrationId} applied successfully in {Elapsed}ms.", v1_3_2_NapixQuotaBackoffFixId, migTimer24.ElapsedMilliseconds);
                        }
                    }
                }
                finally
                {
                    if (lockAcquired)
                    {
                        try
                        {
                            using var releaseCmd = new SqlCommand("sp_releaseapplock", conn);
                            releaseCmd.CommandType = CommandType.StoredProcedure;
                            releaseCmd.Parameters.AddWithValue("@Resource", "LawProject_Database_Migration_Lock");
                            releaseCmd.Parameters.AddWithValue("@LockOwner", "Session");
                            releaseCmd.ExecuteNonQuery();
                        }
                        catch { /* non-critical cleanup */ }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Database migration runner encountered an error: {Message}", ex.Message);
                throw;
            }
        }
    }
}
