-- ============================================================================
-- Migration / Runbook 76: NAPIX District Court Recovery Backup & Safe Requeue
-- Target DB: Admin_Law (SQL Server 2012+ compatible, zero destructive deletes)
-- ============================================================================
-- Preserves all case rows, CASE_HEARINGS_HISTORY, and ECOURTS_TRACKED_CASES.
-- Execute Step 1 (Backups) and Step 2 (Dry Run) before running Step 3 (Recovery).

-- ── STEP 1: Non-destructive snapshots before any recovery operation ─────────
IF OBJECT_ID('dbo.MVC_CASES_BACKUP_20261218', 'U') IS NULL
    SELECT * INTO dbo.MVC_CASES_BACKUP_20261218 FROM dbo.MVC_CASES;

IF OBJECT_ID('admin_Law.LABOUR_CASES_BACKUP_20261218', 'U') IS NULL
    SELECT * INTO admin_Law.LABOUR_CASES_BACKUP_20261218 FROM admin_Law.LABOUR_CASES;

IF OBJECT_ID('admin_Law.OTHER_CASES_BACKUP_20261218', 'U') IS NULL
    SELECT * INTO admin_Law.OTHER_CASES_BACKUP_20261218 FROM admin_Law.OTHER_CASES;

IF OBJECT_ID('dbo.NAPIX_SYNC_QUEUE_BACKUP_20261218', 'U') IS NULL
    SELECT * INTO dbo.NAPIX_SYNC_QUEUE_BACKUP_20261218 FROM dbo.NAPIX_SYNC_QUEUE;

-- ── STEP 2: Dry-Run Preview of Exact Affected Valid 16-Char District CNRs ───
SELECT 'MVC_CASES' AS TargetTable, COUNT(*) AS AffectedRows
FROM dbo.MVC_CASES WITH (NOLOCK)
WHERE CNRNumber IS NOT NULL
  AND LEN(LTRIM(RTRIM(CNRNumber))) = 16
  AND LTRIM(RTRIM(CNRNumber)) NOT LIKE 'HC%'
  AND SUBSTRING(LTRIM(RTRIM(CNRNumber)), 3, 2) <> 'HC'
  AND LastNapixSyncStatus IN ('Failed_Permanent', 'Failed_Transient_MaxAttempts', 'Failed_Transient')
UNION ALL
SELECT 'LABOUR_CASES', COUNT(*)
FROM admin_Law.LABOUR_CASES WITH (NOLOCK)
WHERE CNRNumber IS NOT NULL
  AND LEN(LTRIM(RTRIM(CNRNumber))) = 16
  AND LTRIM(RTRIM(CNRNumber)) NOT LIKE 'HC%'
  AND SUBSTRING(LTRIM(RTRIM(CNRNumber)), 3, 2) <> 'HC'
  AND LastNapixSyncStatus IN ('Failed_Permanent', 'Failed_Transient_MaxAttempts', 'Failed_Transient')
UNION ALL
SELECT 'OTHER_CASES', COUNT(*)
FROM admin_Law.OTHER_CASES WITH (NOLOCK)
WHERE CNRNumber IS NOT NULL
  AND LEN(LTRIM(RTRIM(CNRNumber))) = 16
  AND LTRIM(RTRIM(CNRNumber)) NOT LIKE 'HC%'
  AND SUBSTRING(LTRIM(RTRIM(CNRNumber)), 3, 2) <> 'HC'
  AND LastNapixSyncStatus IN ('Failed_Permanent', 'Failed_Transient_MaxAttempts', 'Failed_Transient');

-- ── STEP 3: Safe Recovery UPDATE (Run ONLY after NIC District CIS & deploy) ─
/*
BEGIN TRANSACTION;

UPDATE dbo.MVC_CASES
SET LastNapixSyncStatus = 'Queued',
    LastNapixSyncError  = NULL,
    NapixSyncAttemptCount = 0
WHERE CNRNumber IS NOT NULL
  AND LEN(LTRIM(RTRIM(CNRNumber))) = 16
  AND LTRIM(RTRIM(CNRNumber)) NOT LIKE 'HC%'
  AND SUBSTRING(LTRIM(RTRIM(CNRNumber)), 3, 2) <> 'HC'
  AND LastNapixSyncStatus IN ('Failed_Permanent', 'Failed_Transient_MaxAttempts');

UPDATE admin_Law.LABOUR_CASES
SET LastNapixSyncStatus = 'Queued',
    LastNapixSyncError  = NULL,
    NapixSyncAttemptCount = 0
WHERE CNRNumber IS NOT NULL
  AND LEN(LTRIM(RTRIM(CNRNumber))) = 16
  AND LTRIM(RTRIM(CNRNumber)) NOT LIKE 'HC%'
  AND SUBSTRING(LTRIM(RTRIM(CNRNumber)), 3, 2) <> 'HC'
  AND LastNapixSyncStatus IN ('Failed_Permanent', 'Failed_Transient_MaxAttempts');

UPDATE admin_Law.OTHER_CASES
SET LastNapixSyncStatus = 'Queued',
    LastNapixSyncError  = NULL,
    NapixSyncAttemptCount = 0
WHERE CNRNumber IS NOT NULL
  AND LEN(LTRIM(RTRIM(CNRNumber))) = 16
  AND LTRIM(RTRIM(CNRNumber)) NOT LIKE 'HC%'
  AND SUBSTRING(LTRIM(RTRIM(CNRNumber)), 3, 2) <> 'HC'
  AND LastNapixSyncStatus IN ('Failed_Permanent', 'Failed_Transient_MaxAttempts');

COMMIT TRANSACTION;
*/
