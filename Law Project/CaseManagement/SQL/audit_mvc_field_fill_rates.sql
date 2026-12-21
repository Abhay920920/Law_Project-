-- =============================================================================
-- Read-Only MVC Field Fill-Rate & Mapping Integrity Profiler
-- Target: Admin_Law (SQL Server 2012 Express compatible)
-- Safety: 100% READ-ONLY (SELECT only; zero INSERT/UPDATE/DELETE/DDL on user tables)
-- Note: Uses table variable / temp table only if needed? Even cleaner: pure SELECT + dynamic SELECT via sp_executesql.
-- =============================================================================
SET NOCOUNT ON;

-- -----------------------------------------------------------------------------
-- 1. Overall Case Counts & Breakdown
-- -----------------------------------------------------------------------------
SELECT
    COUNT(*) AS TotalCases,
    SUM(CASE WHEN ISNULL(ThirdPartyFlag, 0) = 0 THEN 1 ELSE 0 END) AS CorporationCases,
    SUM(CASE WHEN ISNULL(ThirdPartyFlag, 0) = 1 THEN 1 ELSE 0 END) AS ThirdPartyCases,
    SUM(CASE WHEN ISNULL(DisposalStatus, '') = 'Disposed' THEN 1 ELSE 0 END) AS DisposedCases,
    SUM(CASE WHEN ISNULL(DisposalStatus, '') <> 'Disposed' THEN 1 ELSE 0 END) AS PendingCases,
    SUM(CASE WHEN ISNULL(DisposalStatus, '') = 'Disposed' AND ISNULL(DisposalResult, '') = 'Against' THEN 1 ELSE 0 END) AS DisposedAgainstCases,
    SUM(CASE WHEN ISNULL(DisposalStatus, '') = 'Disposed' AND ISNULL(DisposalResult, '') = 'Favor' THEN 1 ELSE 0 END) AS DisposedFavorCases,
    SUM(CASE WHEN ISNULL(DisposalStatus, '') = 'Disposed' AND ISNULL(DisposalResult, '') NOT IN ('Against','Favor','') THEN 1 ELSE 0 END) AS DisposedOtherResultCases,
    SUM(CASE WHEN CreatedAt >= '2026-01-01' AND CreatedAt < '2027-01-01' THEN 1 ELSE 0 END) AS EnteredIn2026Cases
FROM dbo.MVC_CASES;

-- -----------------------------------------------------------------------------
-- 2. MVC_CASES Column-by-Column Fill Rate (All Cases)
-- -----------------------------------------------------------------------------
DECLARE @sqlMvc NVARCHAR(MAX) = N'';
SELECT @sqlMvc = @sqlMvc +
    CASE WHEN @sqlMvc = N'' THEN N'' ELSE N' UNION ALL ' END +
    N'SELECT ''MVC_CASES'' AS TableName, N''' + c.name + N''' AS ColumnName, ' +
    N'N''' + t.name + N''' AS DataType, ' +
    N'COUNT(*) AS TotalRows, ' +
    CASE
        WHEN t.name IN ('varchar','nvarchar','char','nchar','text','ntext') THEN
            N'SUM(CASE WHEN NULLIF(LTRIM(RTRIM(CAST([' + c.name + N'] AS NVARCHAR(MAX)))), '''') IS NOT NULL THEN 1 ELSE 0 END) AS PopulatedRows '
        WHEN t.name = 'bit' THEN
            N'SUM(CASE WHEN [' + c.name + N'] IS NOT NULL THEN 1 ELSE 0 END) AS PopulatedRows '
        ELSE
            N'SUM(CASE WHEN [' + c.name + N'] IS NOT NULL THEN 1 ELSE 0 END) AS PopulatedRows '
    END +
    N'FROM dbo.MVC_CASES'
FROM sys.columns c
INNER JOIN sys.types t ON c.user_type_id = t.user_type_id
WHERE c.object_id = OBJECT_ID(N'dbo.MVC_CASES')
ORDER BY c.column_id;

SET @sqlMvc = N'SELECT TableName, ColumnName, DataType, TotalRows, PopulatedRows, (TotalRows - PopulatedRows) AS EmptyOrNullRows, ' +
              N'CAST(CASE WHEN TotalRows = 0 THEN 0 ELSE (PopulatedRows * 100.0 / TotalRows) END AS DECIMAL(5,2)) AS FillPct ' +
              N'FROM (' + @sqlMvc + N') x ORDER BY FillPct ASC, ColumnName ASC;';
EXEC sp_executesql @sqlMvc;

-- -----------------------------------------------------------------------------
-- 3. MVC_CASE_ADVERSE_DETAILS Column-by-Column Fill Rate (Disposed-Against Cases)
-- -----------------------------------------------------------------------------
DECLARE @sqlAdv NVARCHAR(MAX) = N'';
SELECT @sqlAdv = @sqlAdv +
    CASE WHEN @sqlAdv = N'' THEN N'' ELSE N' UNION ALL ' END +
    N'SELECT ''MVC_CASE_ADVERSE_DETAILS'' AS TableName, N''' + c.name + N''' AS ColumnName, ' +
    N'N''' + t.name + N''' AS DataType, ' +
    N'COUNT(*) AS TotalRows, ' +
    CASE
        WHEN t.name IN ('varchar','nvarchar','char','nchar','text','ntext') THEN
            N'SUM(CASE WHEN NULLIF(LTRIM(RTRIM(CAST(a.[' + c.name + N'] AS NVARCHAR(MAX)))), '''') IS NOT NULL THEN 1 ELSE 0 END) AS PopulatedRows '
        ELSE
            N'SUM(CASE WHEN a.[' + c.name + N'] IS NOT NULL THEN 1 ELSE 0 END) AS PopulatedRows '
    END +
    N'FROM dbo.MVC_CASE_ADVERSE_DETAILS a INNER JOIN dbo.MVC_CASES c ON c.CaseID = a.CaseID WHERE c.DisposalResult = ''Against'''
FROM sys.columns c
INNER JOIN sys.types t ON c.user_type_id = t.user_type_id
WHERE c.object_id = OBJECT_ID(N'dbo.MVC_CASE_ADVERSE_DETAILS')
ORDER BY c.column_id;

SET @sqlAdv = N'SELECT TableName, ColumnName, DataType, TotalRows, PopulatedRows, (TotalRows - PopulatedRows) AS EmptyOrNullRows, ' +
              N'CAST(CASE WHEN TotalRows = 0 THEN 0 ELSE (PopulatedRows * 100.0 / TotalRows) END AS DECIMAL(5,2)) AS FillPct ' +
              N'FROM (' + @sqlAdv + N') x ORDER BY FillPct ASC, ColumnName ASC;';
EXEC sp_executesql @sqlAdv;

-- -----------------------------------------------------------------------------
-- 4. Child Table Population Rates (guarded for missing tables in live DB)
-- -----------------------------------------------------------------------------
DECLARE @totalCases INT = (SELECT COUNT(*) FROM dbo.MVC_CASES);
DECLARE @againstCases INT = (SELECT COUNT(*) FROM dbo.MVC_CASES WHERE DisposalResult = 'Against');

DECLARE @childSql NVARCHAR(MAX) = N'';

IF OBJECT_ID(N'dbo.MVC_CASE_PETITIONERS', N'U') IS NOT NULL
    SET @childSql = @childSql + CASE WHEN @childSql = N'' THEN N'' ELSE N' UNION ALL ' END +
        N'SELECT ''MVC_CASE_PETITIONERS'' AS ChildTable, 1 AS ExistsInDB, COUNT(*) AS TotalChildRows, COUNT(DISTINCT CaseID) AS CasesWithRows, ' +
        CAST(@totalCases AS NVARCHAR(20)) + N' AS DenominatorCases, CAST(COUNT(DISTINCT CaseID) * 100.0 / NULLIF(' + CAST(@totalCases AS NVARCHAR(20)) + N', 0) AS DECIMAL(5,2)) AS CaseCoveragePct FROM dbo.MVC_CASE_PETITIONERS';
ELSE
    SET @childSql = @childSql + CASE WHEN @childSql = N'' THEN N'' ELSE N' UNION ALL ' END +
        N'SELECT ''MVC_CASE_PETITIONERS'', 0, 0, 0, ' + CAST(@totalCases AS NVARCHAR(20)) + N', 0.00';

IF OBJECT_ID(N'dbo.MVC_CASE_RESPONDENTS', N'U') IS NOT NULL
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_RESPONDENTS'', 1, COUNT(*), COUNT(DISTINCT CaseID), ' +
        CAST(@totalCases AS NVARCHAR(20)) + N', CAST(COUNT(DISTINCT CaseID) * 100.0 / NULLIF(' + CAST(@totalCases AS NVARCHAR(20)) + N', 0) AS DECIMAL(5,2)) FROM dbo.MVC_CASE_RESPONDENTS';
ELSE
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_RESPONDENTS'', 0, 0, 0, ' + CAST(@totalCases AS NVARCHAR(20)) + N', 0.00';

IF OBJECT_ID(N'dbo.MVC_CASE_CONNECTED', N'U') IS NOT NULL
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_CONNECTED'', 1, COUNT(*), COUNT(DISTINCT CaseID), ' +
        CAST(@totalCases AS NVARCHAR(20)) + N', CAST(COUNT(DISTINCT CaseID) * 100.0 / NULLIF(' + CAST(@totalCases AS NVARCHAR(20)) + N', 0) AS DECIMAL(5,2)) FROM dbo.MVC_CASE_CONNECTED';
ELSE
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_CONNECTED'', 0, 0, 0, ' + CAST(@totalCases AS NVARCHAR(20)) + N', 0.00';

IF OBJECT_ID(N'dbo.MVC_CASE_OPPOSITE_VEHICLES', N'U') IS NOT NULL
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_OPPOSITE_VEHICLES'', 1, COUNT(*), COUNT(DISTINCT CaseID), ' +
        CAST(@totalCases AS NVARCHAR(20)) + N', CAST(COUNT(DISTINCT CaseID) * 100.0 / NULLIF(' + CAST(@totalCases AS NVARCHAR(20)) + N', 0) AS DECIMAL(5,2)) FROM dbo.MVC_CASE_OPPOSITE_VEHICLES';
ELSE
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_OPPOSITE_VEHICLES'', 0, 0, 0, ' + CAST(@totalCases AS NVARCHAR(20)) + N', 0.00';

IF OBJECT_ID(N'dbo.MVC_CASE_ADVERSE_PW', N'U') IS NOT NULL
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_ADVERSE_PW'', 1, COUNT(*), COUNT(DISTINCT CaseID), ' +
        CAST(@againstCases AS NVARCHAR(20)) + N', CAST(COUNT(DISTINCT CaseID) * 100.0 / NULLIF(' + CAST(@againstCases AS NVARCHAR(20)) + N', 0) AS DECIMAL(5,2)) FROM dbo.MVC_CASE_ADVERSE_PW';
ELSE
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_ADVERSE_PW'', 0, 0, 0, ' + CAST(@againstCases AS NVARCHAR(20)) + N', 0.00';

IF OBJECT_ID(N'dbo.MVC_CASE_ADVERSE_RW', N'U') IS NOT NULL
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_ADVERSE_RW'', 1, COUNT(*), COUNT(DISTINCT CaseID), ' +
        CAST(@againstCases AS NVARCHAR(20)) + N', CAST(COUNT(DISTINCT CaseID) * 100.0 / NULLIF(' + CAST(@againstCases AS NVARCHAR(20)) + N', 0) AS DECIMAL(5,2)) FROM dbo.MVC_CASE_ADVERSE_RW';
ELSE
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_ADVERSE_RW'', 0, 0, 0, ' + CAST(@againstCases AS NVARCHAR(20)) + N', 0.00';

IF OBJECT_ID(N'dbo.MVC_CASE_ADVERSE_CONNECTED', N'U') IS NOT NULL
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_ADVERSE_CONNECTED'', 1, COUNT(*), COUNT(DISTINCT CaseID), ' +
        CAST(@againstCases AS NVARCHAR(20)) + N', CAST(COUNT(DISTINCT CaseID) * 100.0 / NULLIF(' + CAST(@againstCases AS NVARCHAR(20)) + N', 0) AS DECIMAL(5,2)) FROM dbo.MVC_CASE_ADVERSE_CONNECTED';
ELSE
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_ADVERSE_CONNECTED'', 0, 0, 0, ' + CAST(@againstCases AS NVARCHAR(20)) + N', 0.00';

IF OBJECT_ID(N'dbo.MVC_CASE_ADVERSE_DOCS', N'U') IS NOT NULL
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_ADVERSE_DOCS'', 1, COUNT(*), COUNT(DISTINCT CaseID), ' +
        CAST(@againstCases AS NVARCHAR(20)) + N', CAST(COUNT(DISTINCT CaseID) * 100.0 / NULLIF(' + CAST(@againstCases AS NVARCHAR(20)) + N', 0) AS DECIMAL(5,2)) FROM dbo.MVC_CASE_ADVERSE_DOCS';
ELSE
    SET @childSql = @childSql + N' UNION ALL SELECT ''MVC_CASE_ADVERSE_DOCS'', 0, 0, 0, ' + CAST(@againstCases AS NVARCHAR(20)) + N', 0.00';

EXEC sp_executesql @childSql;

-- -----------------------------------------------------------------------------
-- 5. Division-Wise Missing Core Fields Summary
-- -----------------------------------------------------------------------------
SELECT
    ISNULL(d.DivisionNameEnglish, CAST(c.DivisionID AS NVARCHAR(20))) AS Division,
    COUNT(*) AS TotalCases,
    SUM(CASE WHEN NULLIF(LTRIM(RTRIM(c.CNRNumber)), '') IS NULL THEN 1 ELSE 0 END) AS MissingCNR,
    SUM(CASE WHEN NULLIF(LTRIM(RTRIM(c.VehicleNo)), '') IS NULL THEN 1 ELSE 0 END) AS MissingVehicleNo,
    SUM(CASE WHEN c.AccidentDate IS NULL THEN 1 ELSE 0 END) AS MissingAccidentDate,
    SUM(CASE WHEN c.ClaimAmount IS NULL THEN 1 ELSE 0 END) AS MissingClaimAmount,
    SUM(CASE WHEN NULLIF(LTRIM(RTRIM(c.AdvocateName)), '') IS NULL THEN 1 ELSE 0 END) AS MissingAdvocateName,
    SUM(CASE WHEN c.NextHearingDate IS NULL THEN 1 ELSE 0 END) AS MissingNextHearingDate,
    SUM(CASE WHEN NULLIF(LTRIM(RTRIM(c.CurrentStage)), '') IS NULL THEN 1 ELSE 0 END) AS MissingCurrentStage,
    SUM(CASE WHEN NULLIF(LTRIM(RTRIM(c.DisposalStatus)), '') IS NULL THEN 1 ELSE 0 END) AS MissingDisposalStatus
FROM dbo.MVC_CASES c
LEFT JOIN dbo.DIVISION_MASTER d ON d.DivisionID = c.DivisionID
GROUP BY ISNULL(d.DivisionNameEnglish, CAST(c.DivisionID AS NVARCHAR(20)))
ORDER BY TotalCases DESC;

-- -----------------------------------------------------------------------------
-- 6. Data Integrity Anomaly Checks
-- -----------------------------------------------------------------------------
SELECT 'AgainstCasesWithoutAdverseRow' AS Anomaly, COUNT(*) AS CaseCount
FROM dbo.MVC_CASES c
LEFT JOIN dbo.MVC_CASE_ADVERSE_DETAILS a ON a.CaseID = c.CaseID
WHERE c.DisposalResult = 'Against' AND a.CaseID IS NULL
UNION ALL
SELECT 'CasesWithoutPetitioners', COUNT(*)
FROM dbo.MVC_CASES c
WHERE NOT EXISTS (SELECT 1 FROM dbo.MVC_CASE_PETITIONERS p WHERE p.CaseID = c.CaseID);
