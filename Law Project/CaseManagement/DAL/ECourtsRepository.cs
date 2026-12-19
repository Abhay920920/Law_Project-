using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;

namespace MVCCaseManagement.DAL
{
    public class ECourtsRepository : IECourtsRepository
    {
        private readonly DBHelper _db;

        public ECourtsRepository(DBHelper db)
        {
            _db = db;
        }

        public async Task<int> SaveTrackedCaseAsync(TrackedCaseModel model)
        {
            using var conn = _db.GetConnection();
            await conn.OpenAsync();
            using var tran = conn.BeginTransaction(IsolationLevel.ReadCommitted);

            try
            {
                string sqlCheck = @"SELECT TOP 1 TrackedCaseID FROM TRACKED_CASES 
                                   WHERE (CNRNumber = @CNRNumber AND @CNRNumber IS NOT NULL AND @CNRNumber != '')
                                      OR (EstCode = @EstCode AND CaseTypeCode = @CaseTypeCode AND RegNo = @RegNo AND RegYear = @RegYear)";
                int existingId = await conn.ExecuteScalarAsync<int>(sqlCheck, model, tran);

                if (existingId > 0)
                {
                    string sqlUpdate = @"
                        UPDATE TRACKED_CASES SET
                            CNRNumber = COALESCE(@CNRNumber, CNRNumber),
                            PetitionerName = COALESCE(@PetitionerName, PetitionerName),
                            RespondentName = COALESCE(@RespondentName, RespondentName),
                            CurrentStage = COALESCE(@CurrentStage, CurrentStage),
                            NextHearingDate = COALESCE(@NextHearingDate, NextHearingDate),
                            CourtNo = COALESCE(@CourtNo, CourtNo),
                            JudgeName = COALESCE(@JudgeName, JudgeName),
                            IsHighCourt = @IsHighCourt,
                            LastSyncedDate = GETDATE()
                        WHERE TrackedCaseID = @existingId";

                    await conn.ExecuteAsync(sqlUpdate, new {
                        model.CNRNumber,
                        model.PetitionerName,
                        model.RespondentName,
                        model.CurrentStage,
                        model.NextHearingDate,
                        model.CourtNo,
                        model.JudgeName,
                        model.IsHighCourt,
                        existingId
                    }, tran);

                    tran.Commit();
                    return existingId;
                }
                else
                {
                    string sqlInsert = @"
                        INSERT INTO TRACKED_CASES (
                            CNRNumber, EstCode, CaseTypeCode, RegNo, RegYear,
                            PetitionerName, RespondentName, CurrentStage, NextHearingDate,
                            CourtNo, JudgeName, IsHighCourt, LastSyncedDate, CreatedDate
                        ) VALUES (
                            @CNRNumber, @EstCode, @CaseTypeCode, @RegNo, @RegYear,
                            @PetitionerName, @RespondentName, @CurrentStage, @NextHearingDate,
                            @CourtNo, @JudgeName, @IsHighCourt, GETDATE(), GETDATE()
                        );
                        SELECT CAST(SCOPE_IDENTITY() as int);";

                    int newId = await conn.ExecuteScalarAsync<int>(sqlInsert, model, tran);
                    tran.Commit();
                    return newId;
                }
            }
            catch
            {
                tran.Rollback();
                throw;
            }
        }

        public async Task<TrackedCaseModel?> GetTrackedCaseByCnrAsync(string cnrNumber)
        {
            using var conn = _db.GetConnection();
            const string sql = @"
                IF OBJECT_ID('ECOURTS_TRACKED_CASES', 'U') IS NOT NULL
                    SELECT TOP 1
                        TrackedID AS TrackedCaseID,
                        CNRNumber,
                        ISNULL(EstCode, '') AS EstCode,
                        ISNULL(CaseTypeCode, '') AS CaseTypeCode,
                        ISNULL(CaseNumber, '') AS RegNo,
                        ISNULL(CaseYear, 0) AS RegYear,
                        Petitioner AS PetitionerName,
                        Respondent AS RespondentName,
                        StagePurpose AS CurrentStage,
                        NextHearingDate,
                        CourtNo,
                        JudgeDesignation AS JudgeName,
                        CASE WHEN CNRNumber LIKE 'KAHC%' OR EstCode LIKE 'KAHC%' THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsHighCourt,
                        RelatedModule,
                        ISNULL(LastSyncedAt, ISNULL(CreatedDate, GETDATE())) AS LastSyncedDate
                    FROM ECOURTS_TRACKED_CASES
                    WHERE CNRNumber = @cnrNumber;
                ELSE IF OBJECT_ID('TRACKED_CASES', 'U') IS NOT NULL
                    SELECT TOP 1 * FROM TRACKED_CASES WHERE CNRNumber = @cnrNumber;";
            return await conn.QueryFirstOrDefaultAsync<TrackedCaseModel>(sql, new { cnrNumber });
        }

        public async Task<IEnumerable<TrackedCaseModel>> GetAllTrackedCasesAsync()
        {
            using var conn = _db.GetConnection();
            const string sql = @"
                IF OBJECT_ID('ECOURTS_TRACKED_CASES', 'U') IS NOT NULL
                    SELECT
                        TrackedID AS TrackedCaseID,
                        CNRNumber,
                        ISNULL(EstCode, '') AS EstCode,
                        ISNULL(CaseTypeCode, '') AS CaseTypeCode,
                        ISNULL(CaseNumber, '') AS RegNo,
                        ISNULL(CaseYear, 0) AS RegYear,
                        Petitioner AS PetitionerName,
                        Respondent AS RespondentName,
                        StagePurpose AS CurrentStage,
                        NextHearingDate,
                        CourtNo,
                        JudgeDesignation AS JudgeName,
                        CASE WHEN CNRNumber LIKE 'KAHC%' OR EstCode LIKE 'KAHC%' THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsHighCourt,
                        RelatedModule,
                        ISNULL(LastSyncedAt, ISNULL(CreatedDate, GETDATE())) AS LastSyncedDate
                    FROM ECOURTS_TRACKED_CASES
                    ORDER BY CreatedDate DESC;
                ELSE IF OBJECT_ID('TRACKED_CASES', 'U') IS NOT NULL
                    SELECT * FROM TRACKED_CASES ORDER BY CreatedDate DESC;";
            return await conn.QueryAsync<TrackedCaseModel>(sql);
        }

                public async Task<bool> UpdateCaseCnrLinkAsync(string table, string primaryKeyCol, int id, string cnrNumber)
        {
            var allowedTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "MVC_CASES", "LABOUR_CASES", "LABOUR_SERVICE_MATTERS", "APPEAL_DETAILS"
            };

            var allowedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CaseID", "AppealID", "ServiceMatterID", "LabourCaseID"
            };

            if (!allowedTables.Contains(table))
            {
                throw new ArgumentException("Invalid table name specified for CNR linking.", nameof(table));
            }

            if (!allowedColumns.Contains(primaryKeyCol))
            {
                throw new ArgumentException("Invalid primary key column specified for CNR linking.", nameof(primaryKeyCol));
            }

            using var conn = _db.GetConnection();
            string sql = $"UPDATE [{table}] SET CNRNumber = @cnrNumber WHERE [{primaryKeyCol}] = @id";
            int rows = await conn.ExecuteAsync(sql, new { cnrNumber, id });
            return rows > 0;
        }

        public async Task<CauselistHeaderModel?> GetCauselistAsync(string estCode, string courtNo, DateTime date, string type = "civil")
        {
            using var conn = _db.GetConnection();
            string sqlHeader = @"
                IF COL_LENGTH('DAILY_CAUSELISTS', 'ListID') IS NOT NULL SELECT ListID AS CauselistID, EstCode, CourtNo, CauseListDate AS CauselistDate, ListType AS CauselistType, TotalCases, CorpCasesCount AS CorporationCasesCount FROM DAILY_CAUSELISTS WHERE EstCode = @estCode AND CourtNo = @courtNo AND CauseListDate = @date AND ListType = @type ELSE SELECT * FROM DAILY_CAUSELISTS 
                WHERE EstCode = @estCode AND CourtNo = @courtNo 
                  AND CauselistDate = @date AND CauselistType = @type";

            var header = await conn.QueryFirstOrDefaultAsync<CauselistHeaderModel>(sqlHeader, new { estCode, courtNo, date, type });
            if (header != null)
            {
                string sqlItems = @"
                    IF COL_LENGTH('CAUSELIST_ITEMS', 'ListID') IS NOT NULL
                        SELECT ItemID, ListID AS CauselistID, ItemNo AS SrNo, CNRNumber, CaseNumber,
                               LTRIM(RTRIM(ISNULL(Petitioner, '') + CASE WHEN Respondent IS NOT NULL AND Respondent <> '' THEN ' vs ' + Respondent ELSE '' END)) AS PartyDetails,
                               AdvocateName AS AdvocateDetails, Stage, IsCorpCase AS IsCorporationCase
                        FROM CAUSELIST_ITEMS WHERE ListID = @CauselistID ORDER BY ItemNo ASC
                    ELSE
                        SELECT * FROM CAUSELIST_ITEMS WHERE CauselistID = @CauselistID ORDER BY SrNo ASC";
                var items = await conn.QueryAsync<CauselistItemModel>(sqlItems, new { header.CauselistID });
                header.Items = new List<CauselistItemModel>(items);
            }

            return header;
        }

        public async Task<IEnumerable<MVCCaseManagement.Models.HighCourtCauseListItem>> GetHighCourtCauseListAsync()
        {
            using var conn = _db.GetConnection();
            string sql = @"
                SELECT 
                    a.AppealID,
                    a.CaseID,
                    'Corporation MFA' AS AppealType,
                    a.CorpMFANumber AS MFANumber,
                    a.CorpMFAYear AS MFAYear,
                    a.CorpMFACNRNumber AS CNRNumber,
                    CASE 
                        WHEN a.ClaimantMFACNRNumber LIKE 'KAHC01%' OR a.CorpMFACNRNumber LIKE 'KAHC01%' THEN 'Principal Bench (Bengaluru)'
                        WHEN a.ClaimantMFACNRNumber LIKE 'KAHC03%' OR a.CorpMFACNRNumber LIKE 'KAHC03%' THEN 'Kalaburagi Bench'
                        WHEN a.ClaimantMFACNRNumber LIKE 'KAHC02%' OR a.CorpMFACNRNumber LIKE 'KAHC02%' THEN 'Dharwad Bench'
                        WHEN a.HighCourtBench IS NOT NULL AND a.HighCourtBench <> '' THEN a.HighCourtBench
                        ELSE 'Dharwad Bench'
                    END AS HighCourtBench,
                    NULLIF(a.CourtHall, '') AS CourtHall,
                    c.MVCNo AS ArisingMVCNo,
                    c.MVCYear AS ArisingMVCYear,
                    d.DivisionNameEnglish AS DivisionName,
                    m.MACTName,
                    a.CorpMFANextHearingDate AS NextHearingDate,
                    a.CorpMFAStage AS CaseStage,
                    'The Managing Director, NWKRTC' AS PetitionerName,
                    ISNULL((SELECT TOP 1 PetitionerName FROM MVC_CASE_PETITIONERS WHERE CaseID = c.CaseID AND PetitionerName IS NOT NULL AND PetitionerName <> ''), 'Claimant / Respondent') AS RespondentName,
                    'With NWKRTC' AS NwkrtcRole,
                    'MVC Appeal' AS CaseCategory,
                    'MVC' AS ModuleSource
                FROM APPEAL_DETAILS a
                INNER JOIN MVC_CASES c ON a.CaseID = c.CaseID
                LEFT JOIN DIVISION_MASTER d ON c.DivisionID = d.DivisionID
                LEFT JOIN MACT_MASTER m ON c.MACTID = m.MACTID
                WHERE (a.CorpMFANumber IS NOT NULL AND a.CorpMFANumber <> '') OR (a.CorpMFACNRNumber IS NOT NULL AND a.CorpMFACNRNumber <> '')

                UNION ALL

                SELECT 
                    a.AppealID,
                    a.CaseID,
                    'Claimant MFA' AS AppealType,
                    a.ClaimantMFANumber AS MFANumber,
                    a.ClaimantMFAYear AS MFAYear,
                    a.ClaimantMFACNRNumber AS CNRNumber,
                    CASE 
                        WHEN a.ClaimantMFACNRNumber LIKE 'KAHC01%' OR a.CorpMFACNRNumber LIKE 'KAHC01%' THEN 'Principal Bench (Bengaluru)'
                        WHEN a.ClaimantMFACNRNumber LIKE 'KAHC03%' OR a.CorpMFACNRNumber LIKE 'KAHC03%' THEN 'Kalaburagi Bench'
                        WHEN a.ClaimantMFACNRNumber LIKE 'KAHC02%' OR a.CorpMFACNRNumber LIKE 'KAHC02%' THEN 'Dharwad Bench'
                        WHEN a.HighCourtBench IS NOT NULL AND a.HighCourtBench <> '' THEN a.HighCourtBench
                        ELSE 'Dharwad Bench'
                    END AS HighCourtBench,
                    NULLIF(a.CourtHall, '') AS CourtHall,
                    ISNULL(a.ClaimantMVCNumber, c.MVCNo) AS ArisingMVCNo,
                    ISNULL(a.ClaimantMVCYear, c.MVCYear) AS ArisingMVCYear,
                    d.DivisionNameEnglish AS DivisionName,
                    m.MACTName,
                    a.ClaimantMFANextHearingDate AS NextHearingDate,
                    ISNULL(NULLIF(a.ClaimantMFAStage, ''), a.ClaimantMFAStatus) AS CaseStage,
                    ISNULL((SELECT TOP 1 PetitionerName FROM MVC_CASE_PETITIONERS WHERE CaseID = c.CaseID AND PetitionerName IS NOT NULL AND PetitionerName <> ''), 'Claimant / Petitioner') AS PetitionerName,
                    'The Managing Director, NWKRTC' AS RespondentName,
                    'Against NWKRTC' AS NwkrtcRole,
                    'MVC Appeal' AS CaseCategory,
                    'MVC' AS ModuleSource
                FROM APPEAL_DETAILS a
                LEFT JOIN MVC_CASES c ON a.CaseID = c.CaseID
                LEFT JOIN DIVISION_MASTER d ON ISNULL(a.ClaimantDivisionID, c.DivisionID) = d.DivisionID
                LEFT JOIN MACT_MASTER m ON c.MACTID = m.MACTID
                WHERE (a.ClaimantMFANumber IS NOT NULL AND a.ClaimantMFANumber <> '') OR (a.ClaimantMFACNRNumber IS NOT NULL AND a.ClaimantMFACNRNumber <> '')

                UNION ALL

                SELECT 
                    -l.CaseID AS AppealID,
                    l.CaseID,
                    'Corporation WP' AS AppealType,
                    l.CO_WP_CaseNumber AS MFANumber,
                    l.CO_WP_Year AS MFAYear,
                    l.CO_WP_CNRNumber AS CNRNumber,
                    CASE 
                        WHEN l.CO_WP_CNRNumber LIKE 'KAHC01%' THEN 'Principal Bench (Bengaluru)'
                        WHEN l.CO_WP_CNRNumber LIKE 'KAHC03%' THEN 'Kalaburagi Bench'
                        WHEN l.CO_WP_CNRNumber LIKE 'KAHC02%' THEN 'Dharwad Bench'
                        WHEN l.CO_WP_HighCourtBench IS NOT NULL AND l.CO_WP_HighCourtBench <> '' THEN l.CO_WP_HighCourtBench
                        ELSE 'Dharwad Bench'
                    END AS HighCourtBench,
                    NULL AS CourtHall,
                    l.CaseNumber AS ArisingMVCNo,
                    l.CaseYear AS ArisingMVCYear,
                    d.DivisionNameEnglish AS DivisionName,
                    'Labour Court / Ind. Tribunal' AS MACTName,
                    l.NextHearingDate AS NextHearingDate,
                    ISNULL(NULLIF(l.CurrentStage, ''), l.CO_WP_Status) AS CaseStage,
                    'The Managing Director, NWKRTC' AS PetitionerName,
                    ISNULL(NULLIF(l.PetitionerName, ''), 'Workman / Respondent') AS RespondentName,
                    'With NWKRTC' AS NwkrtcRole,
                    'Labour / Service Writ' AS CaseCategory,
                    'Labour' AS ModuleSource
                FROM LABOUR_CASES l
                LEFT JOIN DIVISION_MASTER d ON l.DivisionID = d.DivisionID
                WHERE (l.CO_WP_CaseNumber IS NOT NULL AND l.CO_WP_CaseNumber <> '') OR (l.CO_WP_CNRNumber IS NOT NULL AND l.CO_WP_CNRNumber <> '')

                UNION ALL

                SELECT 
                    -(100000 + l.CaseID) AS AppealID,
                    l.CaseID,
                    'Claimant WP' AS AppealType,
                    l.CO_Claimant_CaseNumber AS MFANumber,
                    l.CO_Claimant_CaseYear AS MFAYear,
                    l.CO_Claimant_CNRNumber AS CNRNumber,
                    CASE 
                        WHEN l.CO_Claimant_CNRNumber LIKE 'KAHC01%' THEN 'Principal Bench (Bengaluru)'
                        WHEN l.CO_Claimant_CNRNumber LIKE 'KAHC03%' THEN 'Kalaburagi Bench'
                        WHEN l.CO_Claimant_CNRNumber LIKE 'KAHC02%' THEN 'Dharwad Bench'
                        WHEN l.CO_Claimant_HighCourtBench IS NOT NULL AND l.CO_Claimant_HighCourtBench <> '' THEN l.CO_Claimant_HighCourtBench
                        ELSE 'Dharwad Bench'
                    END AS HighCourtBench,
                    NULL AS CourtHall,
                    l.CaseNumber AS ArisingMVCNo,
                    l.CaseYear AS ArisingMVCYear,
                    d.DivisionNameEnglish AS DivisionName,
                    'Labour Court / Ind. Tribunal' AS MACTName,
                    l.NextHearingDate AS NextHearingDate,
                    ISNULL(NULLIF(l.CurrentStage, ''), l.CO_Claimant_CaseStatus) AS CaseStage,
                    ISNULL(NULLIF(l.PetitionerName, ''), 'Workman / Claimant') AS PetitionerName,
                    'The Managing Director, NWKRTC' AS RespondentName,
                    'Against NWKRTC' AS NwkrtcRole,
                    'Labour / Service Writ' AS CaseCategory,
                    'Labour' AS ModuleSource
                FROM LABOUR_CASES l
                LEFT JOIN DIVISION_MASTER d ON l.DivisionID = d.DivisionID
                WHERE (l.CO_Claimant_CaseNumber IS NOT NULL AND l.CO_Claimant_CaseNumber <> '') OR (l.CO_Claimant_CNRNumber IS NOT NULL AND l.CO_Claimant_CNRNumber <> '')

                ORDER BY NextHearingDate ASC, AppealID DESC";

            return await conn.QueryAsync<MVCCaseManagement.Models.HighCourtCauseListItem>(sql);
        }

        public async Task UpdateAppealLiveECourtsDataAsync(string? cnrNumber, string? courtHall, DateTime? nextHearingDate, string? stage, int? appealId = null)
        {
            using var conn = _db.GetConnection();

            if (appealId.HasValue && appealId.Value > 0)
            {
                string sqlById = @"
                    UPDATE APPEAL_DETAILS 
                    SET CourtHall = ISNULL(NULLIF(@courtHall, ''), CourtHall),
                        CorpMFANextHearingDate = ISNULL(@nextHearingDate, CorpMFANextHearingDate),
                        CorpMFAStage = ISNULL(NULLIF(@stage, ''), CorpMFAStage),
                        ClaimantMFANextHearingDate = ISNULL(@nextHearingDate, ClaimantMFANextHearingDate),
                        ClaimantMFAStage = ISNULL(NULLIF(@stage, ''), ClaimantMFAStage),
                        ClaimantMFAStatus = ISNULL(NULLIF(@stage, ''), ClaimantMFAStatus)
                    WHERE AppealID = @appealId";
                await conn.ExecuteAsync(sqlById, new { appealId = appealId.Value, courtHall, nextHearingDate, stage });
            }

            if (!string.IsNullOrWhiteSpace(cnrNumber))
            {
                string cleanCnr = cnrNumber.Trim();
                string sqlCorp = @"
                    UPDATE APPEAL_DETAILS 
                    SET CourtHall = ISNULL(NULLIF(@courtHall, ''), CourtHall),
                        CorpMFANextHearingDate = ISNULL(@nextHearingDate, CorpMFANextHearingDate),
                        CorpMFAStage = ISNULL(NULLIF(@stage, ''), CorpMFAStage)
                    WHERE CorpMFACNRNumber = @cleanCnr";
                await conn.ExecuteAsync(sqlCorp, new { cleanCnr, courtHall, nextHearingDate, stage });

                string sqlClaimant = @"
                    UPDATE APPEAL_DETAILS 
                    SET CourtHall = ISNULL(NULLIF(@courtHall, ''), CourtHall),
                        ClaimantMFANextHearingDate = ISNULL(@nextHearingDate, ClaimantMFANextHearingDate),
                        ClaimantMFAStage = ISNULL(NULLIF(@stage, ''), ClaimantMFAStage),
                        ClaimantMFAStatus = ISNULL(NULLIF(@stage, ''), ClaimantMFAStatus)
                    WHERE ClaimantMFACNRNumber = @cleanCnr";
                await conn.ExecuteAsync(sqlClaimant, new { cleanCnr, courtHall, nextHearingDate, stage });
            }
        }

        public async Task UpdateTrackedCaseStatusAsync(string cnrNumber, string? status, DateTime? nextHearingDate, string? stage)
        {
            if (string.IsNullOrWhiteSpace(cnrNumber)) return;
            using var conn = _db.GetConnection();
            const string sql = @"
                IF OBJECT_ID('ECOURTS_TRACKED_CASES', 'U') IS NOT NULL
                    UPDATE ECOURTS_TRACKED_CASES SET
                        StagePurpose = COALESCE(NULLIF(@stage, ''), StagePurpose),
                        CaseStatus = COALESCE(NULLIF(@status, ''), CaseStatus),
                        NextHearingDate = COALESCE(@nextHearingDate, NextHearingDate),
                        LastSyncedAt = SYSUTCDATETIME()
                    WHERE CNRNumber = @cnrNumber;
                IF OBJECT_ID('TRACKED_CASES', 'U') IS NOT NULL
                    UPDATE TRACKED_CASES SET
                        CurrentStage = COALESCE(@stage, CurrentStage),
                        NextHearingDate = COALESCE(@nextHearingDate, NextHearingDate),
                        LastSyncedDate = GETDATE()
                    WHERE CNRNumber = @cnrNumber;";
            await conn.ExecuteAsync(sql, new { cnrNumber, status, stage, nextHearingDate });
        }

        public async Task SyncLiveCaseDataAsync(string cnrNumber, DateTime? nextHearingDate, string? stage, string? courtHall, string? caseStatus, int? caseId = null, string? module = null, int? appealId = null, DateTime? decisionDate = null, string? estName = null, int? divisionId = null, bool isCentralOffice = true)
        {
            if (string.IsNullOrWhiteSpace(cnrNumber)) return;
            // Fail-closed tenancy guard: non-central callers must pass a valid DivisionID
            if (!isCentralOffice && (!divisionId.HasValue || divisionId.Value <= 0)) return;
            string cleanCnr = cnrNumber.Trim();
            int isCO = isCentralOffice ? 1 : 0;
            int div = divisionId ?? 0;
            using var conn = _db.GetConnection();

            // 1. Update MVC_CASES
            if (string.IsNullOrEmpty(module) || module.Equals("MVC", StringComparison.OrdinalIgnoreCase))
            {
                string sqlMvc = @"
                    UPDATE MVC_CASES SET
                        CNRNumber = COALESCE(NULLIF(CNRNumber, ''), @cleanCnr),
                        NextHearingDate = COALESCE(@nextHearingDate, NextHearingDate),
                        CurrentStage = COALESCE(NULLIF(@stage, ''), CurrentStage),
                        ECourtsStage = COALESCE(NULLIF(@stage, ''), ECourtsStage),
                        CaseStatus = COALESCE(NULLIF(@caseStatus, ''), CaseStatus),
                        CourtHall = COALESCE(NULLIF(@courtHall, ''), CourtHall),
                        EstName = COALESCE(NULLIF(@estName, ''), EstName),
                        ClosureDate = COALESCE(ClosureDate, @decisionDate),
                        PendDispStatus = CASE WHEN @caseStatus = 'Disposed' OR @decisionDate IS NOT NULL THEN 'D' ELSE COALESCE(PendDispStatus, 'P') END,
                        LastNapixSyncAt = SYSUTCDATETIME(),
                        LastNapixSyncStatus = 'Success',
                        LastNapixSyncError = NULL
                    WHERE ((CaseID = @caseId AND @caseId IS NOT NULL AND @caseId > 0) OR (CNRNumber = @cleanCnr))
                      AND (@isCO = 1 OR DivisionID = @div)";
                await conn.ExecuteAsync(sqlMvc, new { cleanCnr, nextHearingDate, stage, caseStatus, courtHall, caseId, decisionDate, estName, isCO, div });
            }

            // 2. Update APPEAL_DETAILS
            await UpdateAppealLiveECourtsDataAsync(cleanCnr, courtHall, nextHearingDate, stage, appealId);

            // 3. Update LABOUR_CASES
            if (string.IsNullOrEmpty(module) || module.Equals("Labour", StringComparison.OrdinalIgnoreCase))
            {
                string sqlLabour = @"
                    UPDATE LABOUR_CASES SET
                        CNRNumber = CASE WHEN @cleanCnr NOT LIKE 'KAHC%' THEN COALESCE(NULLIF(CNRNumber, ''), @cleanCnr) ELSE CNRNumber END,
                        CO_WP_Status = CASE WHEN CO_WP_CNRNumber = @cleanCnr THEN COALESCE(NULLIF(@caseStatus, ''), CO_WP_Status) ELSE CO_WP_Status END,
                        CO_WA_Status = CASE WHEN CO_WA_CNRNumber = @cleanCnr THEN COALESCE(NULLIF(@caseStatus, ''), CO_WA_Status) ELSE CO_WA_Status END,
                        CO_Claimant_CaseStatus = CASE WHEN CO_Claimant_CNRNumber = @cleanCnr THEN COALESCE(NULLIF(@caseStatus, ''), CO_Claimant_CaseStatus) ELSE CO_Claimant_CaseStatus END,
                        NextHearingDate = COALESCE(@nextHearingDate, NextHearingDate),
                        CurrentStage = COALESCE(NULLIF(@stage, ''), CurrentStage),
                        ECourtsStage = COALESCE(NULLIF(@stage, ''), ECourtsStage),
                        EstName = COALESCE(NULLIF(@estName, ''), EstName),
                        ECourtsCourtNo = COALESCE(NULLIF(@courtHall, ''), ECourtsCourtNo),
                        CaseStatus = COALESCE(NULLIF(@caseStatus, ''), CaseStatus),
                        DisposalDate = COALESCE(DisposalDate, @decisionDate),
                        PendDispStatus = CASE WHEN @caseStatus = 'Disposed' OR @decisionDate IS NOT NULL THEN 'D' ELSE COALESCE(PendDispStatus, 'P') END,
                        LastNapixSyncAt = SYSUTCDATETIME(),
                        LastNapixSyncStatus = 'Success',
                        LastNapixSyncError = NULL
                    WHERE ((CaseID = @caseId AND @caseId IS NOT NULL AND @caseId > 0)
                           OR (CNRNumber = @cleanCnr)
                           OR (CO_WP_CNRNumber = @cleanCnr)
                           OR (CO_WA_CNRNumber = @cleanCnr)
                           OR (CO_Claimant_CNRNumber = @cleanCnr))
                      AND (@isCO = 1 OR DivisionID = @div)";
                await conn.ExecuteAsync(sqlLabour, new { cleanCnr, nextHearingDate, stage, caseStatus, courtHall, caseId, decisionDate, estName, isCO, div });
            }

            // 4. Update TRACKED_CASES
            await UpdateTrackedCaseStatusAsync(cleanCnr, caseStatus, nextHearingDate, stage);
        }
    }
}
