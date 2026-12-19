using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Data.SqlClient;
using MVCCaseManagement.Services.Storage;
using MVCCaseManagement.Utils;

namespace MVCCaseManagement.Controllers
{
    [Authorize]
    public class UploadsController : Controller
    {
        private readonly IWebHostEnvironment _environment;
        private readonly IConfiguration _configuration;
        private readonly ILogger<UploadsController> _logger;
        private readonly IFileStorageService _fileStorageService;

        private static readonly string[] AllowedExtensions = new[]
        {
            ".pdf", ".jpg", ".jpeg", ".png", ".gif", ".doc", ".docx", ".txt", ".tiff", ".bmp"
        };

        public UploadsController(
            IWebHostEnvironment environment,
            IConfiguration configuration,
            ILogger<UploadsController> logger,
            IFileStorageService fileStorageService)
        {
            _environment = environment;
            _configuration = configuration;
            _logger = logger;
            _fileStorageService = fileStorageService;
        }

        [Route("uploads/{*filePath}")]
        public IActionResult GetUploadFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return NotFound();
            }

            // Decode URL characters (e.g. %20 -> space)
            string decodedPath = Uri.UnescapeDataString(filePath).TrimStart('/', '\\');

            // Security prevention against path traversal
            if (decodedPath.Contains("..") || Path.IsPathRooted(decodedPath))
            {
                return BadRequest("Invalid file path.");
            }

            string ext = Path.GetExtension(decodedPath).ToLowerInvariant();
            if (!AllowedExtensions.Contains(ext))
            {
                return BadRequest("File extension not permitted.");
            }

            string fileName = Path.GetFileName(decodedPath);
            string canonicalContentUploads = Path.GetFullPath(Path.Combine(_environment.ContentRootPath, "uploads"));
            string canonicalWebUploads = Path.GetFullPath(Path.Combine(_environment.WebRootPath, "uploads"));

            // 1. Enforce Division Ownership and Cross-Tenant Access Control (IDOR Prevention)
            int userDivId = User.GetDivisionId();
            bool isCentral = User.IsCentralOffice();

            int attachedCaseId = 0;
            int attachedCaseDivId = 0;
            bool isSharedDoc = false;
            string attachedMvcNo = "";
            int attachedMvcYr = 0;

            try
            {
                string connStr = _configuration.GetConnectionString("MVCCaseDB") ?? "";
                if (!string.IsNullOrEmpty(connStr))
                {
                    using (var conn = new SqlConnection(connStr))
                    {
                        conn.Open();
                        string sql = @"
                            SELECT DISTINCT TOP 2 DivisionID, IsShared FROM (
                                -- 1. MVC Case Adverse Details
                                SELECT a.CaseID, ISNULL(m.DivisionID, 0) AS DivisionID, 0 AS IsShared
                                FROM MVC_CASE_ADVERSE_DETAILS a
                                INNER JOIN MVC_CASES m ON a.CaseID = m.CaseID
                                WHERE REPLACE(a.GovIDProofUploadPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR a.GovIDProofUploadPath = @fileName
                                   OR REPLACE(a.TR18UploadPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR a.TR18UploadPath = @fileName
                                   OR REPLACE(a.PunishmentOrderUploadPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR a.PunishmentOrderUploadPath = @fileName
                                   OR REPLACE(a.SecurityUploadPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR a.SecurityUploadPath = @fileName
                                   OR REPLACE(a.AdverseJudgmentUploadPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR a.AdverseJudgmentUploadPath = @fileName
                                   OR REPLACE(a.DelayApplicationPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR a.DelayApplicationPath = @fileName
                                   OR REPLACE(a.DelayCondonedOrderPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR a.DelayCondonedOrderPath = @fileName
                                   OR REPLACE(a.AgeProofUploadPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR a.AgeProofUploadPath = @fileName

                                UNION ALL

                                -- 2. MVC Direct Cases
                                SELECT CaseID, ISNULL(DivisionID, 0) AS DivisionID, 0 AS IsShared
                                FROM MVC_CASES
                                WHERE REPLACE(InterimOrderFilePath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR InterimOrderFilePath = @fileName
                                   OR REPLACE(FavorJudgmentPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR FavorJudgmentPath = @fileName

                                UNION ALL

                                -- 3. MVC High Court Appeals
                                SELECT ap.CaseID, ISNULL(m.DivisionID, 0) AS DivisionID, 0 AS IsShared
                                FROM APPEAL_DETAILS ap
                                INNER JOIN MVC_CASES m ON ap.CaseID = m.CaseID
                                WHERE REPLACE(ap.ApprovalCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ap.ApprovalCopyPath = @fileName
                                   OR REPLACE(ap.InitialActionPath1, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ap.InitialActionPath1 = @fileName
                                   OR REPLACE(ap.InitialActionPath2, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ap.InitialActionPath2 = @fileName
                                   OR REPLACE(ap.StayOrderPath1, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ap.StayOrderPath1 = @fileName
                                   OR REPLACE(ap.StayOrderPath2, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ap.StayOrderPath2 = @fileName
                                   OR REPLACE(ap.MFAJudgmentCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ap.MFAJudgmentCopyPath = @fileName
                                   OR REPLACE(ap.ComplianceLetterPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ap.ComplianceLetterPath = @fileName
                                   OR REPLACE(ap.CorpMFAActionTakenPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ap.CorpMFAActionTakenPath = @fileName
                                   OR REPLACE(ap.ClaimantSCJudgmentPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ap.ClaimantSCJudgmentPath = @fileName

                                UNION ALL

                                -- 4. Labour Court Cases
                                SELECT CaseID, ISNULL(DivisionID, 0) AS DivisionID, 0 AS IsShared
                                FROM LABOUR_CASES
                                WHERE REPLACE(Against_PunishmentCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR Against_PunishmentCopyPath = @fileName
                                   OR REPLACE(ClaimPetitionPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ClaimPetitionPath = @fileName
                                   OR REPLACE(JudgmentCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR JudgmentCopyPath = @fileName
                                   OR REPLACE(JudgmentCopyPath2, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR JudgmentCopyPath2 = @fileName
                                   OR REPLACE(LokAdalatDocumentPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR LokAdalatDocumentPath = @fileName
                                   OR REPLACE(CO_WP_JudgmentCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_WP_JudgmentCopyPath = @fileName
                                   OR REPLACE(CO_WA_StayOrderPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_WA_StayOrderPath = @fileName
                                   OR REPLACE(CO_WP_StayOrderPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_WP_StayOrderPath = @fileName
                                   OR REPLACE(CO_StayComplianceFilePath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_StayComplianceFilePath = @fileName
                                   OR REPLACE(CO_ClosedDocumentPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_ClosedDocumentPath = @fileName
                                   OR REPLACE(DE_HistorySheetPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR DE_HistorySheetPath = @fileName
                                   OR REPLACE(CO_Claimant_PetitionCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_Claimant_PetitionCopyPath = @fileName
                                   OR REPLACE(CO_Service_PetitionCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_Service_PetitionCopyPath = @fileName
                                   OR REPLACE(CO_Service_ApprovalCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_Service_ApprovalCopyPath = @fileName
                                   OR REPLACE(CO_Reinstatement_StayOrderPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_Reinstatement_StayOrderPath = @fileName
                                   OR REPLACE(CO_Reinstatement_ApprovalCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_Reinstatement_ApprovalCopyPath = @fileName

                                UNION ALL

                                -- 4b. Labour Reinstated / User Uploaded Documents
                                SELECT r.CaseID, ISNULL(lc.DivisionID, 0) AS DivisionID, 0 AS IsShared
                                FROM LABOUR_REINSTATED_DOCUMENTS r
                                INNER JOIN LABOUR_CASES lc ON r.CaseID = lc.CaseID
                                WHERE REPLACE(r.DocumentPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR r.DocumentPath = @fileName

                                UNION ALL

                                -- 5. Labour Arising Applications (Section 33-C(2))
                                SELECT ArisingID AS CaseID, ISNULL(DivisionID, 0) AS DivisionID, 0 AS IsShared
                                FROM LABOUR_ARISING_APPLICATIONS
                                WHERE REPLACE(JudgmentCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR JudgmentCopyPath = @fileName
                                   OR REPLACE(LokAdalatDocumentPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR LokAdalatDocumentPath = @fileName
                                   OR REPLACE(CO_WP_JudgmentCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR CO_WP_JudgmentCopyPath = @fileName
                                   OR REPLACE(ClaimPetitionPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR ClaimPetitionPath = @fileName
                                   OR REPLACE(DE_HistorySheetPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR DE_HistorySheetPath = @fileName

                                UNION ALL

                                -- 6. Gratuity Claims (CA / AA)
                                SELECT CaseID, ISNULL(DivisionCode, 0) AS DivisionID, 0 AS IsShared
                                FROM GRA_CASES
                                WHERE REPLACE(AdverseJudgmentPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR AdverseJudgmentPath = @fileName
                                   OR REPLACE(AppealJudgmentPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR AppealJudgmentPath = @fileName
                                   OR REPLACE(InitialActionPath1, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR InitialActionPath1 = @fileName
                                   OR REPLACE(InitialActionPath2, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR InitialActionPath2 = @fileName
                                   OR REPLACE(StayOrderPath1, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR StayOrderPath1 = @fileName
                                   OR REPLACE(StayOrderPath2, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR StayOrderPath2 = @fileName

                                UNION ALL

                                -- 7. Other Courts
                                SELECT CaseID, ISNULL(DivisionID, 0) AS DivisionID, 0 AS IsShared
                                FROM OTHER_CASES
                                WHERE REPLACE(InterimOrderFilePath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR InterimOrderFilePath = @fileName
                                   OR REPLACE(FinalJudgmentFilePath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR FinalJudgmentFilePath = @fileName
                                   OR REPLACE(AppealJudgmentCopyPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR AppealJudgmentCopyPath = @fileName

                                UNION ALL

                                -- 8. Organization Judgments / Circulars (Shared Corp-Wide)
                                SELECT JudgementID AS CaseID, 0 AS DivisionID, 1 AS IsShared
                                FROM JUDGEMENT_REPO
                                WHERE REPLACE(FilePath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR FilePath = @fileName

                                UNION ALL

                                -- 9. e-Courts Orders (Shared Corp-Wide)
                                SELECT OrderID AS CaseID, 0 AS DivisionID, 1 AS IsShared
                                FROM CASE_ORDERS
                                WHERE REPLACE(LocalPdfPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR LocalPdfPath = @fileName

                                UNION ALL

                                -- 10. MVC Case User-Uploaded Documents
                                SELECT md.CaseID, ISNULL(m.DivisionID, 0) AS DivisionID, 0 AS IsShared
                                FROM MVC_CASE_DOCUMENTS md
                                INNER JOIN MVC_CASES m ON md.CaseID = m.CaseID
                                WHERE REPLACE(md.DocumentPath, '\', '/') LIKE '%/' + @likeFileName ESCAPE '\' OR md.DocumentPath = @fileName
                            ) AS AllAttachments
                            ORDER BY IsShared ASC";

                        string escapedLikeFileName = fileName
                            .Replace("\\", "\\\\")
                            .Replace("%", "\\%")
                            .Replace("_", "\\_")
                            .Replace("[", "\\[");

                        using (var cmd = new SqlCommand(sql, conn))
                        {
                            cmd.Parameters.Add(new SqlParameter("@fileName", System.Data.SqlDbType.NVarChar, 255) { Value = fileName });
                            cmd.Parameters.Add(new SqlParameter("@likeFileName", System.Data.SqlDbType.NVarChar, 510) { Value = escapedLikeFileName });
                            using (var r = cmd.ExecuteReader())
                            {
                                bool first = true;
                                while (r.Read())
                                {
                                    int rowDivId = r.IsDBNull(0) ? 0 : Convert.ToInt32(r.GetValue(0));
                                    bool rowShared = !r.IsDBNull(1) && Convert.ToInt32(r.GetValue(1)) == 1;
                                    if (first)
                                    {
                                        attachedCaseDivId = rowDivId;
                                        isSharedDoc = rowShared;
                                        first = false;
                                    }
                                    else if (!rowShared && !isSharedDoc && rowDivId != attachedCaseDivId)
                                    {
                                        // Ambiguous ownership across multiple private divisions: fail closed
                                        attachedCaseDivId = -1;
                                        isSharedDoc = false;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking DB for upload file division ownership for {FileName}", fileName);
            }

            // Zero-trust enforcement: Non-central office users can only download documents verified to belong to their assigned division
            if (!isCentral)
            {
                // Corporation-wide shared documents (precedent circulars, e-Courts cause lists) are accessible by all authenticated users
                if (isSharedDoc
                    || decodedPath.StartsWith("judgments/", StringComparison.OrdinalIgnoreCase)
                    || decodedPath.StartsWith("judgements/", StringComparison.OrdinalIgnoreCase))
                {
                    // Allowed
                }
                else if (attachedCaseDivId <= 0 || !User.CanAccessDivision(attachedCaseDivId))
                {
                    _logger.LogWarning("Cross-tenant or unverified download forbidden: User Division {UserDiv} tried accessing document {FileName} (Resolved Division: {CaseDiv})", userDivId, fileName, attachedCaseDivId);
                    return Forbid();
                }
            }

            string safeHeaderFileName = fileName.Replace("\"", "").Replace("\r", "").Replace("\n", "");

            // 2. Locate and stream physical file: Check persistent storage vault first via IFileStorageService
            string? vaultPhysicalPath = _fileStorageService.LocatePhysicalFile(decodedPath);
            if (!string.IsNullOrEmpty(vaultPhysicalPath) && System.IO.File.Exists(vaultPhysicalPath))
            {
                Response.Headers.Append("Content-Disposition", $"inline; filename=\"{safeHeaderFileName}\"");
                return PhysicalFile(vaultPhysicalPath, GetContentType(vaultPhysicalPath));
            }

            // 3. Fallback: Locate physical file from legacy canonical boundaries
            var candidatePaths = new[]
            {
                Path.Combine(_environment.ContentRootPath, "uploads", decodedPath),
                Path.Combine(_environment.WebRootPath, "uploads", decodedPath),
                Path.Combine(_environment.ContentRootPath, "uploads", fileName),
                Path.Combine(_environment.WebRootPath, "uploads", fileName)
            };

            string contentPrefix = canonicalContentUploads.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string webPrefix = canonicalWebUploads.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            foreach (var candidate in candidatePaths)
            {
                string fullCandidate = Path.GetFullPath(candidate);
                if (fullCandidate.StartsWith(contentPrefix, StringComparison.OrdinalIgnoreCase) ||
                    fullCandidate.StartsWith(webPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    if (System.IO.File.Exists(fullCandidate))
                    {
                        Response.Headers.Append("Content-Disposition", $"inline; filename=\"{safeHeaderFileName}\"");
                        return PhysicalFile(fullCandidate, GetContentType(fullCandidate));
                    }
                }
            }

            // Deep search inside uploads root directory only for full filenames (minimum 6 characters, no glob wildcards)
            if (fileName.Length >= 6 && !fileName.Contains('*') && !fileName.Contains('?'))
            {
                if (Directory.Exists(canonicalContentUploads))
                {
                    var matchingFiles = Directory.GetFiles(canonicalContentUploads, fileName, SearchOption.AllDirectories);
                    if (matchingFiles.Length > 0 && System.IO.File.Exists(matchingFiles[0]))
                    {
                        Response.Headers.Append("Content-Disposition", $"inline; filename=\"{safeHeaderFileName}\"");
                        return PhysicalFile(matchingFiles[0], GetContentType(matchingFiles[0]));
                    }
                }

                if (Directory.Exists(canonicalWebUploads))
                {
                    var matchingFiles = Directory.GetFiles(canonicalWebUploads, fileName, SearchOption.AllDirectories);
                    if (matchingFiles.Length > 0 && System.IO.File.Exists(matchingFiles[0]))
                    {
                        Response.Headers.Append("Content-Disposition", $"inline; filename=\"{safeHeaderFileName}\"");
                        return PhysicalFile(matchingFiles[0], GetContentType(matchingFiles[0]));
                    }
                }
            }

            _logger.LogWarning("Requested upload file not found on disk: {FilePath}", filePath);

            ViewBag.FileName = fileName;
            ViewBag.RequestedPath = filePath;
            ViewBag.CaseInfo = attachedCaseId > 0 ? $"MVC No. {attachedMvcNo}/{attachedMvcYr} (Case ID: {attachedCaseId})" : null;
            ViewBag.CaseID = attachedCaseId > 0 ? (int?)attachedCaseId : null;

            return View("~/Views/Shared/FileNotFound.cshtml");
        }

        private static string GetContentType(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext switch
            {
                ".pdf" => "application/pdf",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".doc" => "application/msword",
                ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                ".txt" => "text/plain",
                _ => "application/octet-stream"
            };
        }
    }
}
