using Microsoft.AspNetCore.Mvc;
using MVCCaseManagement.Models;
using MVCCaseManagement.DAL;
using MVCCaseManagement.Services;
using MVCCaseManagement.Utils;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using System.Text;
using System.Net;
using Microsoft.Extensions.Logging;
using System.Linq;

namespace MVCCaseManagement.Controllers
{
    [Authorize]
    public class CaseController : Controller
    {
        private readonly IMasterRepository _masterRepo;
        private readonly ICaseRepository _caseRepo;
        private readonly ICasePaymentRepository _paymentRepo;
        private readonly IAppealRepository _appealRepo;
        private readonly IWebHostEnvironment _environment;
        private readonly ITR18Service _tr18Service;
        private readonly IECourtsNapixService _napixService;
        private readonly IECourtsRepository _ecourtsRepo;
        private readonly ICaseNotingRepository _notingRepo;
        private readonly IPettyBillRepository _pettyBillRepo;
        private readonly MVCCaseManagement.Services.Audit.ICaseActivityLogger _activityLogger;
        private readonly ILogger<CaseController> _logger;
        private readonly IOrganizationSettingsService? _orgSettings;
        private readonly MVCCaseManagement.Services.Storage.IFileStorageService? _storageService;

        public CaseController(
            IMasterRepository masterRepo,
            ICaseRepository caseRepo,
            ICasePaymentRepository paymentRepo,
            IAppealRepository appealRepo,
            IWebHostEnvironment environment,
            ITR18Service tr18Service,
            IECourtsNapixService napixService,
            IECourtsRepository ecourtsRepo,
            ICaseNotingRepository notingRepo,
            IPettyBillRepository pettyBillRepo,
            MVCCaseManagement.Services.Audit.ICaseActivityLogger activityLogger,
            ILogger<CaseController> logger,
            IOrganizationSettingsService? orgSettings = null,
            MVCCaseManagement.Services.Storage.IFileStorageService? storageService = null)
        {
            _masterRepo = masterRepo;
            _caseRepo = caseRepo;
            _paymentRepo = paymentRepo;
            _appealRepo = appealRepo;
            _environment = environment;
            _tr18Service = tr18Service;
            _napixService = napixService;
            _ecourtsRepo = ecourtsRepo;
            _notingRepo = notingRepo;
            _pettyBillRepo = pettyBillRepo;
            _activityLogger = activityLogger;
            _logger = logger;
            _orgSettings = orgSettings;
            _storageService = storageService;
        }

        [HttpGet]
        public IActionResult MyCases()
        {
            return RedirectToAction("MyCases", "ECourts", new { module = "MVC" });
        }

        public IActionResult Index(int page = 1, string search = "", string status = "all")
        {
            int pageSize = 10;
            
            bool isCentralOffice = User.IsCentralOffice();
            int divisionId = isCentralOffice ? 0 : User.GetDivisionId();

            // REQ: Differentiated default views for CLO, MD, and other CO users
            if (isCentralOffice && !string.IsNullOrEmpty(search))
            {
                status = "all";
            }
            else if (isCentralOffice && status == "all" && !Request.Query.ContainsKey("status"))
            {
                if (User.IsInRole("CLO") || User.IsInRole("Dy CLO") || User.IsInRole("DyCLO"))
                {
                    status = "PendingDecision";
                }
                else if (User.IsInRole("MD"))
                {
                    status = "PendingAtCA";
                }
                else
                {
                    status = "SentToCO";
                }
            }
            else if (isCentralOffice && status == "all")
            {
                status = "SentToCO_All";
            }

            var stats = _caseRepo.GetDashboardStats(divisionId);
            var cases = _caseRepo.GetAllCases(divisionId, page, pageSize, search, status);
            var totalCount = _caseRepo.GetTotalCaseCount(divisionId, search, status);
            var recentTransfers = _caseRepo.GetRecentTransfers(divisionId);

            ViewBag.CurrentPage = page;
            ViewBag.TotalPages = (int)Math.Ceiling((double)totalCount / pageSize);
            ViewBag.Stats = stats;
            ViewBag.RecentTransfers = recentTransfers;
            ViewBag.CurrentSearch = search;
            ViewBag.CurrentStatus = status;
            ViewBag.IsCentralOffice = isCentralOffice;

            return View(cases);
        }

        [HttpGet]
        public IActionResult ExportToExcel(string search = "", string status = "all")
        {
            bool isCentralOffice = User.IsCentralOffice();
            int divisionId = isCentralOffice ? 0 : User.GetDivisionId();

            if (isCentralOffice && !string.IsNullOrEmpty(search))
            {
                status = "all";
            }
            else if (isCentralOffice && status == "all" && !Request.Query.ContainsKey("status"))
            {
                if (User.IsInRole("CLO") || User.IsInRole("Dy CLO") || User.IsInRole("DyCLO"))
                {
                    status = "PendingDecision";
                }
                else if (User.IsInRole("MD"))
                {
                    status = "PendingAtCA";
                }
                else
                {
                    status = "SentToCO";
                }
            }
            else if (isCentralOffice && status == "all")
            {
                status = "SentToCO_All";
            }

            var cases = _caseRepo.GetAllCases(divisionId, 1, 100000, search, status);
            return ExportMvcCasesToExcel(cases, status, search, isCentralOffice);
        }

        private IActionResult ExportMvcCasesToExcel(IEnumerable<MVCCaseViewModel> cases, string status, string search, bool isCentralOffice)
        {
            var sb = new StringBuilder();
            string statusDisplay = string.IsNullOrEmpty(status) || status == "all" ? "All Cases" : status;
            string searchDisplay = string.IsNullOrEmpty(search) ? "None" : search;
            string timestamp = DateTime.Now.ToString("dd-MMM-yyyy hh:mm tt");
            int count = cases != null ? cases.Count() : 0;

            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html xmlns:o=\"urn:schemas-microsoft-com:office:office\" xmlns:x=\"urn:schemas-microsoft-com:office:excel\" xmlns=\"http://www.w3.org/TR/REC-html40\">");
            sb.AppendLine("<head>");
            sb.AppendLine("<meta http-equiv=\"Content-Type\" content=\"text/html; charset=utf-8\" />");
            sb.AppendLine("<!--[if gte mso 9]>");
            sb.AppendLine("<xml>");
            sb.AppendLine(" <x:ExcelWorkbook>");
            sb.AppendLine("  <x:ExcelWorksheets>");
            sb.AppendLine("   <x:ExcelWorksheet>");
            sb.AppendLine("    <x:Name>MVC Cases</x:Name>");
            sb.AppendLine("    <x:WorksheetOptions>");
            sb.AppendLine("      <x:DisplayGridlines/>");
            sb.AppendLine("    </x:WorksheetOptions>");
            sb.AppendLine("   </x:ExcelWorksheet>");
            sb.AppendLine("  </x:ExcelWorksheets>");
            sb.AppendLine(" </x:ExcelWorkbook>");
            sb.AppendLine("</xml>");
            sb.AppendLine("<![endif]-->");
            sb.AppendLine("<style>");
            sb.AppendLine("  body { font-family: Calibri, 'Segoe UI', Arial, sans-serif; font-size: 11pt; }");
            sb.AppendLine("  table { border-collapse: collapse; width: 100%; }");
            sb.AppendLine("  .title-header { background-color: #0369a1; color: #ffffff; font-size: 14pt; font-weight: bold; text-align: center; padding: 12px; }");
            sb.AppendLine("  .sub-header { background-color: #f1f5f9; color: #334155; font-size: 10pt; text-align: center; padding: 6px; border: 1px solid #cbd5e1; }");
            sb.AppendLine("  th { background-color: #0f172a; color: #ffffff; font-weight: bold; font-size: 10.5pt; text-align: left; padding: 8px 10px; border: 1px solid #94a3b8; }");
            sb.AppendLine("  td { font-size: 10pt; padding: 6px 10px; border: 1px solid #cbd5e1; vertical-align: top; }");
            sb.AppendLine("  .row-even { background-color: #ffffff; }");
            sb.AppendLine("  .row-odd { background-color: #f8fafc; }");
            sb.AppendLine("  .text-fmt { mso-number-format: \"\\@\"; }");
            sb.AppendLine("  .center { text-align: center; }");
            sb.AppendLine("</style>");
            sb.AppendLine("</head>");
            sb.AppendLine("<body>");

            var orgTitle = _orgSettings?.GetCurrentSettings()?.OrganizationNameEnglish ?? "NORTH WEST KARNATAKA ROAD TRANSPORT CORPORATION";
            var orgShort = _orgSettings?.GetCurrentSettings()?.OrganizationShortName ?? "NWKRTC";
            sb.AppendLine("<table>");
            sb.AppendLine($"<tr><td colspan=\"17\" class=\"title-header\">{WebUtility.HtmlEncode(orgTitle.ToUpperInvariant())} ({WebUtility.HtmlEncode(orgShort)})</td></tr>");
            sb.AppendLine($"<tr><td colspan=\"17\" class=\"sub-header\"><strong>DIGITAL MVC CASE REGISTRY</strong> | Filter: <strong>{WebUtility.HtmlEncode(statusDisplay)}</strong> | Search: <strong>{WebUtility.HtmlEncode(searchDisplay)}</strong> | Exported: <strong>{timestamp}</strong> | Total Records: <strong>{count}</strong></td></tr>");
            sb.AppendLine("<tr><td colspan=\"17\" style=\"height: 10px;\"></td></tr>");

            sb.AppendLine("<tr>");
            sb.AppendLine("<th class=\"center\" style=\"width: 45px;\">#</th>");
            sb.AppendLine("<th>Division</th>");
            sb.AppendLine("<th>MVC No / Year</th>");
            sb.AppendLine("<th>MACT Court</th>");
            sb.AppendLine("<th>CNR Number</th>");
            sb.AppendLine("<th>Corporation MFA No / Year</th>");
            sb.AppendLine("<th>Claimant MFA No / Year</th>");
            sb.AppendLine("<th>MFA Entrustment Details</th>");
            sb.AppendLine("<th>Vehicle No</th>");
            sb.AppendLine("<th>Accident Date</th>");
            sb.AppendLine("<th>Alleged Accident?</th>");
            sb.AppendLine("<th>Nature of Claim</th>");
            sb.AppendLine("<th>Case Status</th>");
            sb.AppendLine("<th>Disposal Result</th>");
            sb.AppendLine("<th>Current Stage</th>");
            sb.AppendLine("<th>Next Hearing Date</th>");
            sb.AppendLine("<th>Forwarding / Action Status</th>");
            sb.AppendLine("</tr>");

            int slNo = 1;
            if (cases != null)
            {
                foreach (var item in cases)
                {
                    string rowClass = (slNo % 2 == 0) ? "row-even" : "row-odd";
                    string corpMfa = !string.IsNullOrEmpty(item.CorpMFANo) ? $"{item.CorpMFANo}/{(item.CorpMFAYear.HasValue && item.CorpMFAYear > 0 ? item.CorpMFAYear.Value.ToString() : "-")}" : "-";
                    string claimantMfa = !string.IsNullOrEmpty(item.ClaimantMFANo) ? $"{item.ClaimantMFANo}/{(item.ClaimantMFAYear.HasValue && item.ClaimantMFAYear > 0 ? item.ClaimantMFAYear.Value.ToString() : "-")}" : "-";
                    string mfaEntrust = !string.IsNullOrEmpty(item.MFAEntrustmentNo) ? $"{item.MFAEntrustmentNo} {(item.MFAEntrustmentDate.HasValue ? "(" + item.MFAEntrustmentDate.Value.ToString("dd-MMM-yyyy") + ")" : "")}".Trim() : "-";
                    string accidentDateStr = item.AccidentDate.HasValue ? item.AccidentDate.Value.ToString("dd-MMM-yyyy") : "-";
                    string hearingDateStr = item.NextHearingDate.HasValue ? item.NextHearingDate.Value.ToString("dd-MMM-yyyy") : "-";
                    string allegedAccidentStr = item.IsAllegedAccident ? "Yes (Alleged)" : "No";

                    sb.AppendLine($"<tr class=\"{rowClass}\">");
                    sb.AppendLine($"<td class=\"center\">{slNo++}</td>");
                    sb.AppendLine($"<td>{WebUtility.HtmlEncode(item.DivisionName ?? "-")}</td>");
                    sb.AppendLine($"<td class=\"text-fmt font-monospace\">{WebUtility.HtmlEncode(item.MVCNo + "/" + item.MVCYear)}</td>");
                    sb.AppendLine($"<td>{WebUtility.HtmlEncode(item.MACTName ?? "-")}</td>");
                    sb.AppendLine($"<td class=\"text-fmt font-monospace\">{WebUtility.HtmlEncode(item.CNRNumber ?? "-")}</td>");
                    sb.AppendLine($"<td class=\"text-fmt\">{WebUtility.HtmlEncode(corpMfa)}</td>");
                    sb.AppendLine($"<td class=\"text-fmt\">{WebUtility.HtmlEncode(claimantMfa)}</td>");
                    sb.AppendLine($"<td>{WebUtility.HtmlEncode(mfaEntrust)}</td>");
                    sb.AppendLine($"<td class=\"text-fmt\">{WebUtility.HtmlEncode(item.VehicleNo ?? "-")}</td>");
                    sb.AppendLine($"<td class=\"center\">{WebUtility.HtmlEncode(accidentDateStr)}</td>");
                    sb.AppendLine($"<td>{WebUtility.HtmlEncode(allegedAccidentStr)}</td>");
                    sb.AppendLine($"<td>{WebUtility.HtmlEncode(item.ClaimType ?? "-")}</td>");
                    sb.AppendLine($"<td>{WebUtility.HtmlEncode(item.CaseStatus ?? "Pending")}</td>");
                    sb.AppendLine($"<td>{WebUtility.HtmlEncode(item.DisposalResult ?? "-")}</td>");
                    sb.AppendLine($"<td>{WebUtility.HtmlEncode(item.CurrentStage ?? "-")}</td>");
                    sb.AppendLine($"<td class=\"center\">{WebUtility.HtmlEncode(hearingDateStr)}</td>");
                    sb.AppendLine($"<td>{WebUtility.HtmlEncode(item.ForwardingStatus ?? "-")}</td>");
                    sb.AppendLine("</tr>");
                }
            }

            sb.AppendLine("</table>");
            sb.AppendLine("</body>");
            sb.AppendLine("</html>");

            string cleanStatus = string.IsNullOrEmpty(status) ? "All" : status.Replace(" ", "_");
            string fileName = $"MVC_Cases_{cleanStatus}_{DateTime.Now:yyyyMMdd_HHmmss}.xls";
            return File(Encoding.UTF8.GetBytes(sb.ToString()), "application/vnd.ms-excel", fileName);
        }

        public IActionResult RemindBack(int page = 1, string search = "")
        {
            int pageSize = 10;
            var divIdString = User.FindFirstValue("DivisionID");
            int divisionId = int.TryParse(divIdString, out int id) ? id : 0;
            
            var cases = _caseRepo.GetAllRemindBackCases(divisionId, page, pageSize, search);
            var totalCount = _caseRepo.GetTotalRemindBackCaseCount(divisionId, search);

            ViewBag.CurrentPage = page;
            ViewBag.TotalPages = (int)Math.Ceiling((double)totalCount / pageSize);
            ViewBag.CurrentSearch = search;
            ViewBag.TotalCount = totalCount; // Pass total for the stat card

            return View(cases);
        }

        [HttpGet]
        public IActionResult ThirdPartyList(int page = 1, string search = "")
        {
            int pageSize = 10;
            var divIdString = User.FindFirstValue("DivisionID");
            int divisionId = int.TryParse(divIdString, out int id) ? id : 0;

            var cases = _caseRepo.GetAllThirdPartyCases(divisionId, page, pageSize, search);
            var totalCount = _caseRepo.GetTotalThirdPartyCaseCount(divisionId, search);
            var stats = _caseRepo.GetThirdPartySummaryStats(divisionId);

            ViewBag.CurrentPage = page;
            ViewBag.TotalPages = (int)Math.Ceiling((double)totalCount / pageSize);
            ViewBag.CurrentSearch = search;
            ViewBag.TotalCount = totalCount;
            ViewBag.GlobalTotal = stats.Total;
            ViewBag.PendingCount = stats.Pending;
            ViewBag.FavorCount = stats.Favor;
            ViewBag.AgainstCount = stats.Against;
            ViewBag.IsCentralOffice = User.IsCentralOffice();

            return View(cases);
        }

        [HttpGet]
        public IActionResult RegisterThirdParty()
        {
            var divIdString = User.FindFirstValue("DivisionID");
            int divisionId = int.TryParse(divIdString, out int id) ? id : 0;
            if (User.IsInRole("Admin") && divisionId == 0) divisionId = 1;

            if (divisionId == 0 || (divisionId == 5 && !User.IsInRole("Admin"))) return Forbid();

            var divisions = _masterRepo.GetAllDivisions();
            ViewBag.Divisions = divisions;
            ViewBag.UserDivisionName = divisions.FirstOrDefault(d => d.DivisionID == divisionId)?.DivisionNameEnglish;
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllAdvocates();

            return View(new MVCCaseViewModel { DivisionID = divisionId, ThirdPartyFlag = true });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RegisterThirdParty(MVCCaseViewModel model)
        {
            var divIdString = User.FindFirstValue("DivisionID");
            int divisionId = User.GetDivisionId();
            if (!User.IsInRole("Admin") && (divisionId == 0 || divisionId == 5 || User.IsCentralOffice()))
            {
                return Forbid();
            }
            if (User.IsInRole("Admin") && (divisionId == 0 || divisionId == 5)) divisionId = model.DivisionID > 0 ? model.DivisionID : 1;
            model.DivisionID = divisionId;
            model.ThirdPartyFlag = true;

            if (model.IsPendingForFiling)
            {
                ModelState.Remove("MVCNo");
                ModelState.Remove("MVCYear");
                if (string.IsNullOrEmpty(model.MVCNo) || model.MVCNo == "0") model.MVCNo = "Pending";
                if (model.MVCYear == 0) model.MVCYear = DateTime.Now.Year;
            }

            // Extract EstCode from CNRNumber if not already set
            if (!string.IsNullOrWhiteSpace(model.CNRNumber))
            {
                model.CNRNumber = model.CNRNumber.Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(model.EstCode) && model.CNRNumber.Length >= 6)
                {
                    model.EstCode = model.CNRNumber.Substring(0, 6);
                }
            }

            model.MACTID = ResolveMactId(model.EstCode, model.MACTID);
            ModelState.Remove("MACTID");
            ModelState.Remove("EstCode");
            ModelState.Remove("CaseTypeCode");

            if (ModelState.IsValid)
            {
                var newUploadedFiles = new List<string>();
                try
                {
                    // Handle File Uploads
                    if (model.InterimOrderFile != null)
                    {
                        model.InterimOrderFilePath = await SaveFileAsync(model.InterimOrderFile, "thirdparty/interim");
                        if (!string.IsNullOrEmpty(model.InterimOrderFilePath)) newUploadedFiles.Add(model.InterimOrderFilePath);
                    }

                    if ((model.DisposalResult == "Against" || model.DisposalResult == "Favor") && model.AdverseAward?.AdverseJudgmentFile != null)
                    {
                        model.AdverseAward.AdverseJudgmentUploadPath = await SaveFileAsync(model.AdverseAward.AdverseJudgmentFile, "cases");
                        if (!string.IsNullOrEmpty(model.AdverseAward.AdverseJudgmentUploadPath)) newUploadedFiles.Add(model.AdverseAward.AdverseJudgmentUploadPath);
                    }

                    // Clean & sanitize CNR Number
                    if (!string.IsNullOrWhiteSpace(model.CNRNumber))
                    {
                        model.CNRNumber = model.CNRNumber.Trim().ToUpperInvariant();
                    }

                    // eCourts Auto-CNR Discovery Fallback
                    if (string.IsNullOrEmpty(model.CNRNumber) && !string.IsNullOrEmpty(model.EstCode))
                    {
                        try
                        {
                            string caseTypeCode = string.IsNullOrEmpty(model.CaseTypeCode) ? "83" : model.CaseTypeCode;
                            var discoveredCnr = await _napixService.DiscoverCnrAsync(model.EstCode, caseTypeCode, model.MVCNo, model.MVCYear.ToString());
                            if (!string.IsNullOrEmpty(discoveredCnr))
                            {
                                model.CNRNumber = discoveredCnr.Trim().ToUpperInvariant();
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "CNR Auto-Discovery fallback threw exception during Third Party case registration.");
                        }
                    }

                    int newCaseId = _caseRepo.SaveCase(model);
                    newUploadedFiles.Clear(); // Committed — never delete files referenced by saved row
                    if (!string.IsNullOrEmpty(model.CNRNumber))
                    {
                        try
                        {
                            await _ecourtsRepo.SaveTrackedCaseAsync(new MVCCaseManagement.DAL.TrackedCaseModel
                            {
                                CNRNumber = model.CNRNumber,
                                EstCode = model.EstCode ?? (model.CNRNumber.Length >= 5 ? model.CNRNumber.Substring(0, 5) : ""),
                                CaseTypeCode = model.CaseTypeCode ?? "83",
                                RegNo = model.MVCNo,
                                RegYear = model.MVCYear
                            });
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Post-commit SaveTrackedCaseAsync failed for Third Party CaseID {CaseID}", newCaseId);
                        }
                    }

                    _ = _activityLogger.LogCaseCreatedAsync("MVC", newCaseId, $"MVC {model.MVCNo}/{model.MVCYear}", model.VehicleNo, null, model, $"Registered new Third Party Case MVC {model.MVCNo}/{model.MVCYear}");

                    TempData["SuccessMessage"] = $"Third Party Case MVC No. {model.MVCNo}/{model.MVCYear} has been registered successfully.";
                    return RedirectToAction("ThirdPartyList");
                }
                catch (Exception ex)
                {
                    if (IsConfirmedUncommitted(ex)) foreach (var p in newUploadedFiles) TryDeleteUploadedFile(p);
                    TempData["ErrorMessage"] = "Error registering third party case. Please verify the entered details and try again.";
                    _logger.LogError(ex, "Error in RegisterThirdParty POST for Division {DivisionID}", divisionId);
                }
            }

            // Re-populate dropdowns on error
            var divisions = _masterRepo.GetAllDivisions();
            ViewBag.Divisions = divisions;
            ViewBag.UserDivisionName = divisions.FirstOrDefault(d => d.DivisionID == divisionId)?.DivisionNameEnglish;
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllAdvocates();
            return View(model);
        }

        [HttpGet]
        public IActionResult Create()
        {
            var divIdString = User.FindFirstValue("DivisionID");
            int divisionId = int.TryParse(divIdString, out int id) ? id : 0;
            if (User.IsInRole("Admin") && divisionId == 0) divisionId = 1;
            
            // Block Central Office (0 or 5)
            if (divisionId == 0 || (divisionId == 5 && !User.IsInRole("Admin")))
            {
                return Forbid(); // or RedirectToAction("Index")
            }

            // Fetch live data from Database
            var divisions = _masterRepo.GetAllDivisions();
            ViewBag.Divisions = divisions;
            var userDiv = divisions.FirstOrDefault(d => d.DivisionID == divisionId);
            ViewBag.UserDivisionName = userDiv?.DivisionNameEnglish;
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllAdvocates();

            // Pre-select Division in Model
            var model = new MVCCaseViewModel { DivisionID = divisionId, CaseType = string.Empty };
            return View(model);
        }

        [HttpGet]
        public IActionResult RemindBackEntry()
        {
            var divIdString = User.FindFirstValue("DivisionID");
            int divisionId = int.TryParse(divIdString, out int id) ? id : 0;
            if (User.IsInRole("Admin") && divisionId == 0) divisionId = 1;

            if (divisionId == 0 || (divisionId == 5 && !User.IsInRole("Admin"))) return Forbid();

            // Fetch Master Data for the view (copied from Create)
            var divisions = _masterRepo.GetAllDivisions();
            ViewBag.Divisions = divisions;
            var userDiv = divisions.FirstOrDefault(d => d.DivisionID == divisionId);
            ViewBag.UserDivisionName = userDiv?.DivisionNameEnglish;
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllAdvocates();

            var model = new MVCCaseViewModel { DivisionID = divisionId };
            return View(model);
        }

        [HttpGet]
        public IActionResult GetCaseJson(string mvcNo, int mvcYear, int mactId)
        {
             bool isCentralOffice = User.IsCentralOffice();
             int divisionId = User.GetDivisionId();
             
             var kase = isCentralOffice
                 ? _caseRepo.GetCaseByMVCDetails(mvcNo, mvcYear, mactId)
                 : _caseRepo.GetCaseByMvcDetails(divisionId, mvcNo, mvcYear, mactId);
             if (kase == null) return Json(new { success = false, message = "Case not found." });
             
             return Json(new { success = true, data = kase });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(MVCCaseViewModel model)
        {
            var divIdString = User.FindFirstValue("DivisionID");
            int divisionId = int.TryParse(divIdString, out int id) ? id : 0;
            if (User.IsInRole("Admin") && divisionId == 0) divisionId = model.DivisionID > 0 ? model.DivisionID : 1;
            model.DivisionID = divisionId;

            if (model.IsPendingForFiling)
            {
                ModelState.Remove("MVCNo");
                ModelState.Remove("MVCYear");
                if (string.IsNullOrEmpty(model.MVCNo) || model.MVCNo == "0") model.MVCNo = "Pending";
                if (model.MVCYear == 0) model.MVCYear = DateTime.Now.Year;
            }

            // Extract EstCode from CNRNumber if not already set
            if (!string.IsNullOrWhiteSpace(model.CNRNumber))
            {
                model.CNRNumber = model.CNRNumber.Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(model.EstCode) && model.CNRNumber.Length >= 6)
                {
                    model.EstCode = model.CNRNumber.Substring(0, 6);
                }
            }

            model.MACTID = ResolveMactId(model.EstCode, model.MACTID);
            ModelState.Remove("MACTID");
            ModelState.Remove("EstCode");
            ModelState.Remove("CaseTypeCode");

            if (ModelState.IsValid)
            {
                var newUploadedFiles = new List<string>();
                try
                {
                    // Handle File Uploads (Only if new files are uploaded)
                    if (model.AdverseAward == null) model.AdverseAward = new AdverseAwardViewModel();

                    if (model.AdverseAward.SecurityDocFile != null)
                    {
                        model.AdverseAward.SecurityUploadPath = await SaveFileAsync(model.AdverseAward.SecurityDocFile, "cases");
                        if (!string.IsNullOrEmpty(model.AdverseAward.SecurityUploadPath)) newUploadedFiles.Add(model.AdverseAward.SecurityUploadPath);
                    }
                    if (model.AdverseAward.IAFile != null)
                    {
                        model.AdverseAward.DelayApplicationPath = await SaveFileAsync(model.AdverseAward.IAFile, "cases");
                        if (!string.IsNullOrEmpty(model.AdverseAward.DelayApplicationPath)) newUploadedFiles.Add(model.AdverseAward.DelayApplicationPath);
                    }
                    if (model.AdverseAward.DelayOrderFile != null)
                    {
                        model.AdverseAward.DelayCondonedOrderPath = await SaveFileAsync(model.AdverseAward.DelayOrderFile, "cases");
                        if (!string.IsNullOrEmpty(model.AdverseAward.DelayCondonedOrderPath)) newUploadedFiles.Add(model.AdverseAward.DelayCondonedOrderPath);
                    }

                    if (model.DisposalResult == "Against")
                    {
                        if (model.AdverseAward.TR18File != null)
                        {
                            model.AdverseAward.TR18UploadPath = await SaveFileAsync(model.AdverseAward.TR18File, "cases");
                            if (!string.IsNullOrEmpty(model.AdverseAward.TR18UploadPath)) newUploadedFiles.Add(model.AdverseAward.TR18UploadPath);
                        }
                        if (model.AdverseAward.PunishmentOrderFile != null)
                        {
                            model.AdverseAward.PunishmentOrderUploadPath = await SaveFileAsync(model.AdverseAward.PunishmentOrderFile, "cases");
                            if (!string.IsNullOrEmpty(model.AdverseAward.PunishmentOrderUploadPath)) newUploadedFiles.Add(model.AdverseAward.PunishmentOrderUploadPath);
                        }
                        if (model.AdverseAward.GovIDProofFile != null)
                        {
                            model.AdverseAward.GovIDProofUploadPath = await SaveFileAsync(model.AdverseAward.GovIDProofFile, "cases");
                            if (!string.IsNullOrEmpty(model.AdverseAward.GovIDProofUploadPath)) newUploadedFiles.Add(model.AdverseAward.GovIDProofUploadPath);
                        }
                        if (model.AdverseAward.AdverseJudgmentFile != null)
                        {
                            model.AdverseAward.AdverseJudgmentUploadPath = await SaveFileAsync(model.AdverseAward.AdverseJudgmentFile, "cases");
                            if (!string.IsNullOrEmpty(model.AdverseAward.AdverseJudgmentUploadPath)) newUploadedFiles.Add(model.AdverseAward.AdverseJudgmentUploadPath);
                        }
                        if (model.AdverseAward.AgeProofFile != null)
                        {
                            model.AdverseAward.AgeProofUploadPath = await SaveFileAsync(model.AdverseAward.AgeProofFile, "cases");
                            if (!string.IsNullOrEmpty(model.AdverseAward.AgeProofUploadPath)) newUploadedFiles.Add(model.AdverseAward.AgeProofUploadPath);
                        }
                    }

                    // Synchronize ClaimPetitionDate and IsAllegedAccident
                    if (model.ClaimPetitionDate == null && model.AdverseAward?.ClaimPetitionDate != null)
                        model.ClaimPetitionDate = model.AdverseAward.ClaimPetitionDate;
                    else if (model.AdverseAward != null && model.AdverseAward.ClaimPetitionDate == null && model.ClaimPetitionDate != null)
                        model.AdverseAward.ClaimPetitionDate = model.ClaimPetitionDate;

                    if (model.AdverseAward != null)
                    {
                        model.AdverseAward.IsAllegedAccident = model.IsAllegedAccident || model.AdverseAward.IsAllegedAccident;
                        model.IsAllegedAccident = model.AdverseAward.IsAllegedAccident;
                    }

                    // Clean & sanitize CNR Number
                    if (!string.IsNullOrWhiteSpace(model.CNRNumber))
                    {
                        model.CNRNumber = model.CNRNumber.Trim().ToUpperInvariant();
                    }

                    // eCourts Auto-CNR Discovery Fallback if CNR not provided
                    if (string.IsNullOrEmpty(model.CNRNumber) && !string.IsNullOrEmpty(model.EstCode))
                    {
                        try
                        {
                            string caseTypeCode = string.IsNullOrEmpty(model.CaseTypeCode) ? "83" : model.CaseTypeCode;
                            var discoveredCnr = await _napixService.DiscoverCnrAsync(model.EstCode, caseTypeCode, model.MVCNo, model.MVCYear.ToString());
                            if (!string.IsNullOrEmpty(discoveredCnr))
                            {
                                model.CNRNumber = discoveredCnr.Trim().ToUpperInvariant();
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "CNR Auto-Discovery fallback threw exception during MVC case creation.");
                        }
                    }

                    int newCaseId = _caseRepo.SaveCase(model);
                    newUploadedFiles.Clear(); // Committed — never delete files referenced by saved row

                    // Register into eCourts Tracked Cases table ONLY AFTER main case commits (Atomicity)
                    if (!string.IsNullOrEmpty(model.CNRNumber))
                    {
                        try
                        {
                            string caseTypeCode = string.IsNullOrEmpty(model.CaseTypeCode) ? "83" : model.CaseTypeCode;
                            await _ecourtsRepo.SaveTrackedCaseAsync(new MVCCaseManagement.DAL.TrackedCaseModel
                            {
                                CNRNumber = model.CNRNumber,
                                EstCode = model.EstCode,
                                CaseTypeCode = caseTypeCode,
                                RegNo = model.MVCNo,
                                RegYear = model.MVCYear
                            });
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to register tracked case for CNR {CNR}", model.CNRNumber);
                        }
                    }

                    _ = _activityLogger.LogCaseCreatedAsync("MVC", newCaseId, $"MVC {model.MVCNo}/{model.MVCYear}", model.VehicleNo, null, model);

                    if (model.LinkedAppeal != null)
                    {
                        model.LinkedAppeal.CaseID = newCaseId;
                        _appealRepo.SaveAppeal(model.LinkedAppeal);
                    }

                    TempData["SuccessMessage"] = $"Case MVC No. {model.MVCNo}/{model.MVCYear} has been saved successfully.";
                    return RedirectToAction("Index");
                }
                catch (Exception ex)
                {
                    if (IsConfirmedUncommitted(ex)) foreach (var p in newUploadedFiles) TryDeleteUploadedFile(p);
                    TempData["ErrorMessage"] = "Error creating case. Please try again. " + ex.Message;
                    _logger.LogError(ex, "Error creating case for DivisionID {DivisionID}", divisionId);
                    
                    // Re-populate dropdowns on error
                    var divisions = _masterRepo.GetAllDivisions();
                    ViewBag.Divisions = divisions;
                    ViewBag.UserDivisionName = divisions.FirstOrDefault(d => d.DivisionID == divisionId)?.DivisionNameEnglish;
                    ViewBag.MACTs = _masterRepo.GetAllMACTs();
                    ViewBag.Advocates = _masterRepo.GetAllAdvocates();
                    return View(model);
                }
            }

            // Re-populate dropdowns on validation error
            var errors = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct().ToList();
            if (errors.Count > 0)
            {
                TempData["ErrorMessage"] = "Please fix the following errors before saving: " + string.Join(" | ", errors);
            }
            var valDivisions = _masterRepo.GetAllDivisions();
            ViewBag.Divisions = valDivisions;
            ViewBag.UserDivisionName = valDivisions.FirstOrDefault(d => d.DivisionID == divisionId)?.DivisionNameEnglish;
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllAdvocates();
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SaveRemindBack(MVCCaseViewModel model)
        {
             int divisionId = User.GetDivisionId();
             if (!User.IsInRole("Admin") && (divisionId == 0 || divisionId == 5 || User.IsCentralOffice()))
             {
                 return StatusCode(403, new { success = false, message = "Access Denied: Central Office users cannot register Remand Back cases." });
             }
             if (User.IsInRole("Admin") && (divisionId == 0 || divisionId == 5)) divisionId = model.DivisionID > 0 ? model.DivisionID : 1;
             model.DivisionID = divisionId;

             var newUploadedFiles = new List<string>();
             try
             {
                 // Handle File Uploads
                 if (model.DisposalResult == "Against")
                 {
                     model.AdverseAward ??= new AdverseAwardViewModel();
                     async Task<string?> TrackUpload(IFormFile? f)
                     {
                         var p = await SaveFileAsync(f, "remindback");
                         if (!string.IsNullOrEmpty(p)) newUploadedFiles.Add(p);
                         return p;
                     }
                     model.AdverseAward.TR18UploadPath = await TrackUpload(model.AdverseAward.TR18File);
                     model.AdverseAward.PunishmentOrderUploadPath = await TrackUpload(model.AdverseAward.PunishmentOrderFile);
                     model.AdverseAward.SecurityUploadPath = await TrackUpload(model.AdverseAward.SecurityDocFile);
                     model.AdverseAward.GovIDProofUploadPath = await TrackUpload(model.AdverseAward.GovIDProofFile);
                     model.AdverseAward.AdverseJudgmentUploadPath = await TrackUpload(model.AdverseAward.AdverseJudgmentFile);
                     model.AdverseAward.DelayApplicationPath = await TrackUpload(model.AdverseAward.IAFile);
                     model.AdverseAward.DelayCondonedOrderPath = await TrackUpload(model.AdverseAward.DelayOrderFile);
                     model.AdverseAward.AgeProofUploadPath = await TrackUpload(model.AdverseAward.AgeProofFile);
                 }

                 // Clean & sanitize CNR Number
                 if (!string.IsNullOrWhiteSpace(model.CNRNumber))
                 {
                     model.CNRNumber = model.CNRNumber.Trim().ToUpperInvariant();
                 }

                 // eCourts Auto-CNR Discovery Fallback
                 if (string.IsNullOrEmpty(model.CNRNumber) && !string.IsNullOrEmpty(model.EstCode))
                 {
                     try
                     {
                         string caseTypeCode = string.IsNullOrEmpty(model.CaseTypeCode) ? "83" : model.CaseTypeCode;
                         var discoveredCnr = await _napixService.DiscoverCnrAsync(model.EstCode, caseTypeCode, model.MVCNo, model.MVCYear.ToString());
                         if (!string.IsNullOrEmpty(discoveredCnr))
                         {
                             model.CNRNumber = discoveredCnr.Trim().ToUpperInvariant();
                         }
                     }
                     catch (Exception ex)
                     {
                         _logger.LogWarning(ex, "CNR Auto-Discovery fallback threw exception during Remand Back case registration.");
                     }
                 }

                 int rbId = _caseRepo.SaveRemindBackCase(model);
                 if (rbId > 0)
                 {
                     // Ensure tracked case is saved post-commit for live synchronization
                     if (!string.IsNullOrEmpty(model.CNRNumber))
                     {
                         try
                         {
                             await _ecourtsRepo.SaveTrackedCaseAsync(new MVCCaseManagement.DAL.TrackedCaseModel
                             {
                                 CNRNumber = model.CNRNumber,
                                 EstCode = model.EstCode ?? (model.CNRNumber.Length >= 5 ? model.CNRNumber.Substring(0, 5) : ""),
                                 CaseTypeCode = model.CaseTypeCode ?? "83",
                                 RegNo = model.MVCNo,
                                 RegYear = model.MVCYear
                             });
                         }
                         catch (Exception ex)
                         {
                             _logger.LogWarning(ex, "Post-commit SaveTrackedCaseAsync failed for Remand Back ID {RBID}", rbId);
                         }
                     }
                     _ = _activityLogger.LogCaseCreatedAsync("MVC", rbId, $"MVC {model.MVCNo}/{model.MVCYear}", model.VehicleNo, null, model, $"Registered Remand Back Case MVC {model.MVCNo}/{model.MVCYear}");
                     return Json(new { success = true, message = "Remand Back details saved successfully to the separate Remand Back table.", id = rbId });
                 }
                 foreach (var p in newUploadedFiles) TryDeleteUploadedFile(p);
                 return Json(new { success = false, message = "Failed to save Remand Back details." });
             }
             catch (Exception ex)
             {
                 if (IsConfirmedUncommitted(ex)) foreach (var p in newUploadedFiles) TryDeleteUploadedFile(p);
                 _logger.LogError(ex, "Error in SaveRemindBack for Division {DivisionID}", divisionId);
                 return Json(new { success = false, message = "Error saving Remand Back details. Please verify the entered data and try again." });
             }
        }

        [HttpGet]
        public async Task<IActionResult> Details(int id, bool isRemindBack = false)
        {
            var model = isRemindBack ? _caseRepo.GetRemindBackCaseById(id) : _caseRepo.GetCaseById(id);
            if (model == null) return NotFound();

            // Mark as viewed for Central Office users
            bool isCentralOffice = User.IsCentralOffice();
            int userDivId = User.GetDivisionId();
            if (!isCentralOffice && model.DivisionID != userDivId)
            {
                _logger.LogWarning("IDOR attempt: User DivisionID={UserDiv} tried to view CaseID={CaseID} (DivisionID={CaseDiv})",
                    userDivId, id, model.DivisionID);
                return Forbid();
            }
            
            ViewBag.IsCentralOffice = isCentralOffice;
            ViewBag.IsCLO = User.IsInRole("CLO") || User.IsInRole("Dy CLO") || User.IsInRole("DyCLO");
            ViewBag.IsRemindBack = isRemindBack;

            if (isCentralOffice && !isRemindBack)
            {
                _caseRepo.MarkCaseAsViewed(id);
            }

            // Fetch TR-18 Accident Details if possible
            if (!string.IsNullOrEmpty(model.VehicleNo) && model.AccidentDate.HasValue)
            {
                try
                {
                    var tr18Response = await _tr18Service.GetAccidentDetails(model.AccidentDate, model.VehicleNo);
                    if (tr18Response != null && tr18Response.Success)
                    {
                        ViewBag.TR18Data = tr18Response.Data;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "TR-18 Fetch Error for Case {CaseID}", id);
                }
            }

            ViewBag.Divisions = _masterRepo.GetAllDivisions();
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllAdvocates();
            ViewBag.CaseNotings = isCentralOffice ? _notingRepo.GetNotings("MVC", id) : new List<MVCCaseManagement.Models.CaseNoting>();
            
            var activeCnrs = new List<string>();
            if (!string.IsNullOrWhiteSpace(model.CNRNumber)) activeCnrs.Add(model.CNRNumber);
            if (!string.IsNullOrWhiteSpace(model.LinkedAppeal?.CorpMFACNRNumber)) activeCnrs.Add(model.LinkedAppeal.CorpMFACNRNumber);
            if (!string.IsNullOrWhiteSpace(model.LinkedAppeal?.ClaimantMFACNRNumber)) activeCnrs.Add(model.LinkedAppeal.ClaimantMFACNRNumber);
            ViewBag.CaseOrders = _caseRepo.GetCaseOrdersByCnrs(activeCnrs);

            try
            {
                ViewBag.PettyBills = _pettyBillRepo.GetFullPettyBillsByCaseIdOrMVC(model.CaseID, model.MVCNo, model.MVCYear);
            }
            catch (Exception exPetty)
            {
                _logger.LogWarning(exPetty, "Error loading Petty Bills for Case {CaseID} / {MVCNo}/{Year}", model.CaseID, model.MVCNo, model.MVCYear);
                ViewBag.PettyBills = new List<MVCCaseManagement.Models.PettyBillViewModel>();
            }
            return View("Details", model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult AddCaseNoting([FromBody] AddCaseNotingDto dto)
        {
            bool isCentralOffice = User.IsCentralOffice();

            if (!isCentralOffice)
            {
                return Json(new { success = false, message = "Division logins are not authorized to use case noting features." });
            }

            if (dto == null || dto.CaseID <= 0 || string.IsNullOrWhiteSpace(dto.NotingText))
            {
                return Json(new { success = false, message = "Noting text and valid Case ID are required." });
            }

            var targetCase = _caseRepo.GetCaseById(dto.CaseID);
            if (targetCase == null)
            {
                return Json(new { success = false, message = "Target case not found." });
            }

            var username = User.Identity?.Name ?? "User";
            var fullName = User.FindFirst("FullName")?.Value;
            var role = User.FindFirst(ClaimTypes.Role)?.Value ?? "Officer";
            var division = User.FindFirst("DivisionName")?.Value;

            var noting = new CaseNoting
            {
                CaseType = "MVC",
                CaseID = dto.CaseID,
                NotingText = dto.NotingText.Trim(),
                CreatedByUsername = username,
                CreatedByName = fullName,
                CreatedByRole = role,
                CreatedByDivision = division,
                CreatedDate = DateTime.Now,
                IsActive = true
            };

            int newId = _notingRepo.AddNoting(noting);
            if (newId > 0)
            {
                noting.NotingID = newId;
                _ = _activityLogger.LogSubEntityActionAsync("MVC", dto.CaseID, $"Case #{dto.CaseID}", "NOTING_ADDED", $"Added case noting: {(dto.NotingText.Length > 80 ? dto.NotingText.Substring(0, 77) + "..." : dto.NotingText)}");
                return Json(new 
                { 
                    success = true, 
                    message = "Noting saved successfully.",
                    noting = noting,
                    formattedDate = noting.CreatedDate.ToString("dd MMM yyyy, hh:mm tt")
                });
            }

            return Json(new { success = false, message = "Failed to save noting." });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeleteCaseNoting([FromBody] DeleteCaseNotingDto dto)
        {
            bool isCentralOffice = User.IsCentralOffice();

            if (!isCentralOffice)
            {
                return Json(new { success = false, message = "Division logins are not authorized to delete case notings." });
            }

            if (dto == null || dto.NotingID <= 0)
            {
                return Json(new { success = false, message = "Invalid noting ID." });
            }

            var existing = _notingRepo.GetNotingById(dto.NotingID);
            if (existing == null || !existing.IsActive || !string.Equals(existing.CaseType, "MVC", StringComparison.OrdinalIgnoreCase))
            {
                return Json(new { success = false, message = "Noting not found or already deleted." });
            }

            var currentUsername = User.Identity?.Name ?? "";

            bool isCreator = existing.CreatedByUsername.Equals(currentUsername, StringComparison.OrdinalIgnoreCase);
            bool isPrivileged = User.IsInRole("MD") || User.IsInRole("CLO") || User.IsInRole("Dy CLO") || User.IsInRole("DyCLO") || User.IsInRole("Admin");

            if (!isCreator && !isPrivileged)
            {
                return Json(new { success = false, message = "You are not authorized to delete this noting point." });
            }

            bool deleted = _notingRepo.DeleteNoting(dto.NotingID);
            if (deleted)
            {
                _ = _activityLogger.LogSubEntityActionAsync("MVC", existing.CaseID, $"Case #{existing.CaseID}", "NOTING_DELETED", $"Deleted noting #{dto.NotingID}");
            }
            return Json(new { success = deleted, message = deleted ? "Noting deleted successfully." : "Failed to delete noting." });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UploadCaseDocumentWithRemark(int caseId, string? documentName, string? remarks, IFormFile? documentFile)
        {
            string? filePath = null;
            try
            {
                if (caseId <= 0)
                {
                    return Json(new { success = false, message = "Invalid case ID." });
                }

                var kase = _caseRepo.GetCaseById(caseId);
                if (kase == null)
                {
                    return Json(new { success = false, message = "Case not found." });
                }

                bool isCentral = User.IsCentralOffice();
                int userDivId = User.GetDivisionId();

                if (!isCentral && kase.DivisionID != userDivId)
                {
                    return Json(new { success = false, message = "Access Denied: You cannot upload documents for another division's case." });
                }

                if (documentFile == null || documentFile.Length == 0)
                {
                    return Json(new { success = false, message = "Please select a document file to upload." });
                }

                string fileName = Path.GetFileNameWithoutExtension(documentFile.FileName);
                string title = !string.IsNullOrWhiteSpace(documentName) ? documentName.Trim() : fileName;
                string finalDocName = !string.IsNullOrWhiteSpace(remarks) ? $"{title} | Remark: {remarks.Trim()}" : title;

                string? uploadedPath = null;
                if (_storageService != null)
                {
                    uploadedPath = await _storageService.SaveFileAsync(documentFile, "cases/CaseDocuments");
                }
                else
                {
                    uploadedPath = SaveFile(documentFile, "cases");
                }
                filePath = uploadedPath;

                if (string.IsNullOrEmpty(filePath))
                {
                    return Json(new { success = false, message = "Failed to save file to storage vault." });
                }

                int? currentUserId = null;
                var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (int.TryParse(userIdClaim, out int uid)) currentUserId = uid;

                var doc = new MvcCaseDocument
                {
                    CaseID = caseId,
                    DocumentName = finalDocName,
                    DocumentPath = filePath,
                    UploadedDate = DateTime.Now,
                    UploadedBy = currentUserId,
                    Remarks = remarks
                };

                _caseRepo.AddCaseDocument(doc);
                _ = _activityLogger.LogSubEntityActionAsync("MVC", caseId, $"MVC #{kase.MVCNo}/{kase.MVCYear}", "DOCUMENT_UPLOADED", $"Uploaded document: {finalDocName}");

                return Json(new { success = true, message = "Document uploaded successfully.", path = filePath, name = finalDocName });
            }
            catch (Exception ex)
            {
                TryDeleteUploadedFile(filePath);
                _logger.LogError(ex, "Error uploading MVC case document for CaseID {CaseID}", caseId);
                return Json(new { success = false, message = "Error uploading document. Please try again." });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateOrReuploadCaseDocument(
            int caseId,
            string docKey,
            int? documentId,
            string? documentTitle,
            string? remarks,
            string? existingPath,
            string? cnrNumber,
            string? orderNo,
            DateTime? orderDate,
            IFormFile? documentFile)
        {
            string? newSavedPath = null;
            try
            {
                if (caseId <= 0 || string.IsNullOrWhiteSpace(docKey))
                {
                    return Json(new { success = false, message = "Invalid case ID or document key." });
                }

                var kase = _caseRepo.GetCaseById(caseId);
                if (kase == null)
                {
                    return Json(new { success = false, message = "Case not found." });
                }

                bool isCentral = User.IsCentralOffice();
                int userDivId = User.GetDivisionId();

                if (!isCentral && kase.DivisionID != userDivId)
                {
                    return Json(new { success = false, message = "Access Denied: You cannot modify documents for another division's case." });
                }

                if (documentFile != null && documentFile.Length > 0)
                {
                    string subFolder = docKey switch
                    {
                        "AdverseJudgment" => "cases/AdverseJudgments",
                        "FavorJudgment" => "cases/FavorJudgments",
                        "InterimOrder" => "cases/InterimOrders",
                        "TR18Report" => "cases/TR18Reports",
                        "PunishmentOrder" => "cases/PunishmentOrders",
                        "DelayApplication" => "cases/DelayApplications",
                        "DelayCondonedOrder" => "cases/DelayOrders",
                        "SecurityReport" => "cases/SecurityReports",
                        "GovIDProof" => "cases/GovIDProofs",
                        "AgeProof" => "cases/AgeProofs",
                        "AppealApprovalCopy" => "appeals/approval",
                        "MFAJudgmentCopy" => "appeals/judgments",
                        "StayOrder1" or "StayOrder2" => "appeals/stays",
                        "ECourtsOrder" => "cases/eCourtsOrders",
                        _ => "cases/CaseDocuments"
                    };

                    if (_storageService != null)
                    {
                        newSavedPath = await _storageService.SaveFileAsync(documentFile, subFolder, existingPath);
                    }
                    else
                    {
                        newSavedPath = SaveFile(documentFile, "cases");
                    }

                    if (string.IsNullOrEmpty(newSavedPath))
                    {
                        return Json(new { success = false, message = "Failed to store replacement document in the persistent vault." });
                    }
                }

                int? currentUserId = null;
                var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (int.TryParse(userIdClaim, out int uid)) currentUserId = uid;

                bool updated = _caseRepo.UpdateOrReuploadCaseDocument(
                    caseId,
                    docKey,
                    documentId,
                    documentTitle,
                    remarks,
                    newSavedPath,
                    cnrNumber,
                    orderNo,
                    orderDate,
                    currentUserId);

                if (!updated)
                {
                    TryDeleteUploadedFile(newSavedPath);
                    return Json(new { success = false, message = "Database update failed to commit." });
                }

                string finalPath = newSavedPath ?? existingPath ?? "";
                string actionDesc = newSavedPath != null 
                    ? $"Re-uploaded and secured in vault: {docKey} (File: {Path.GetFileName(finalPath)})" 
                    : $"Updated document metadata: {docKey} (Title: {documentTitle}, Remarks: {remarks})";

                _ = _activityLogger.LogSubEntityActionAsync("MVC", caseId, $"MVC #{kase.MVCNo}/{kase.MVCYear}", "DOCUMENT_UPDATED", actionDesc);

                return Json(new 
                { 
                    success = true, 
                    message = newSavedPath != null ? "Document successfully re-uploaded and secured in persistent vault." : "Document details updated successfully.",
                    path = finalPath,
                    isReuploaded = newSavedPath != null
                });
            }
            catch (Exception ex)
            {
                TryDeleteUploadedFile(newSavedPath);
                _logger.LogError(ex, "Error updating/reuploading document for CaseID {CaseID}, Key {DocKey}", caseId, docKey);
                return Json(new { success = false, message = "Error updating document. Please try again." });
            }
        }

        [HttpGet]
        public async Task<IActionResult> RemindBackDetails(int id)
        {
            return await Details(id, isRemindBack: true);
        }

        [HttpGet]
        public async Task<IActionResult> DetailsPartial(int id, bool isRemindBack = false)
        {
            var model = isRemindBack ? _caseRepo.GetRemindBackCaseById(id) : _caseRepo.GetCaseById(id);
            if (model == null) return NotFound();

            // Enforce tenant boundary IDOR protection
            bool isCentralOffice = User.IsCentralOffice();
            int userDivId = User.GetDivisionId();
            if (!isCentralOffice && model.DivisionID != userDivId)
            {
                _logger.LogWarning("IDOR attempt on DetailsPartial: User DivisionID={UserDiv} tried to view CaseID={CaseID} (DivisionID={CaseDiv})",
                    userDivId, id, model.DivisionID);
                return Forbid();
            }

            ViewBag.IsRemindBack = isRemindBack;

            // Fetch TR-18 Accident Details if possible
            if (!string.IsNullOrEmpty(model.VehicleNo) && model.AccidentDate.HasValue)
            {
                try
                {
                    var tr18Response = await _tr18Service.GetAccidentDetails(model.AccidentDate, model.VehicleNo);
                    if (tr18Response != null && tr18Response.Success)
                    {
                        ViewBag.TR18Data = tr18Response.Data;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "TR-18 Fetch Error (Partial) for Case {CaseID}", id);
                }
            }

            ViewData["HideActionBtn"] = true;

            var activeCnrs = new List<string>();
            if (!string.IsNullOrWhiteSpace(model.CNRNumber)) activeCnrs.Add(model.CNRNumber);
            if (!string.IsNullOrWhiteSpace(model.LinkedAppeal?.CorpMFACNRNumber)) activeCnrs.Add(model.LinkedAppeal.CorpMFACNRNumber);
            if (!string.IsNullOrWhiteSpace(model.LinkedAppeal?.ClaimantMFACNRNumber)) activeCnrs.Add(model.LinkedAppeal.ClaimantMFACNRNumber);
            ViewBag.CaseOrders = _caseRepo.GetCaseOrdersByCnrs(activeCnrs);

            try
            {
                ViewBag.PettyBills = _pettyBillRepo.GetFullPettyBillsByCaseIdOrMVC(model.CaseID, model.MVCNo, model.MVCYear);
            }
            catch (Exception exPetty)
            {
                _logger.LogWarning(exPetty, "Error loading Petty Bills in DetailsPartial for Case {CaseID}", model.CaseID);
                ViewBag.PettyBills = new List<MVCCaseManagement.Models.PettyBillViewModel>();
            }
            return PartialView("_DetailsContent", model);
        }

        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public IActionResult Edit(int id)
        {
            var model = _caseRepo.GetCaseById(id);
            if (model == null) return NotFound();

            // IDOR check: division users can only edit their own division's cases
            var divIdString = User.FindFirstValue("DivisionID");
            int userDivisionId = int.TryParse(divIdString, out int parsedId) ? parsedId : 0;
            bool isCentralOffice = User.IsCentralOffice();
            if (!isCentralOffice && model.DivisionID != userDivisionId)
            {
                _logger.LogWarning("IDOR attempt: User DivisionID={UserDiv} tried to edit CaseID={CaseID} (DivisionID={CaseDiv})",
                    userDivisionId, id, model.DivisionID);
                return Forbid();
            }

            ViewBag.Divisions = _masterRepo.GetAllDivisions();
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllAdvocates();
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(MVCCaseViewModel model)
        {
            var existingCase = _caseRepo.GetCaseById(model.CaseID);
            if (existingCase == null) return NotFound();

            // IDOR check on POST: division users can only edit their own division's cases
            var divIdString = User.FindFirstValue("DivisionID");
            int userDivisionId = int.TryParse(divIdString, out int parsedId) ? parsedId : 0;
            bool isCentralOffice = User.IsCentralOffice();
            if (!isCentralOffice && existingCase.DivisionID != userDivisionId)
            {
                _logger.LogWarning("IDOR attempt on POST: User DivisionID={UserDiv} tried to update CaseID={CaseID} (DivisionID={CaseDiv})",
                    userDivisionId, model.CaseID, existingCase.DivisionID);
                return Forbid();
            }

            if (model.IsPendingForFiling || string.Equals(model.MVCNo?.Trim(), "Pending", StringComparison.OrdinalIgnoreCase))
            {
                ModelState.Remove("MVCNo");
                ModelState.Remove("MVCYear");
                if (string.IsNullOrWhiteSpace(model.MVCNo) || model.MVCNo == "0") model.MVCNo = "Pending";
                if (model.MVCYear == 0) model.MVCYear = existingCase.MVCYear > 0 ? existingCase.MVCYear : DateTime.Now.Year;
            }

            // Allow editing legacy / Third-Party / pending cases without a CNRNumber, while validating length if provided
            if (!string.IsNullOrWhiteSpace(model.CNRNumber))
            {
                model.CNRNumber = model.CNRNumber.Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(model.EstCode) && model.CNRNumber.Length >= 6)
                {
                    model.EstCode = model.CNRNumber.Substring(0, 6);
                }
            }
            else
            {
                ModelState.Remove("CNRNumber");
            }

            if (existingCase.ThirdPartyFlag)
            {
                ModelState.Remove("PetitionFiledFor");
            }

            model.MACTID = ResolveMactId(!string.IsNullOrWhiteSpace(model.EstCode) ? model.EstCode : existingCase.EstCode, model.MACTID > 0 ? model.MACTID : existingCase.MACTID);
            ModelState.Remove("MACTID");
            ModelState.Remove("EstCode");
            ModelState.Remove("CaseTypeCode");

            if (ModelState.IsValid)
            {
                var newUploadedFiles = new List<string>();
                try
                {
                    // Capture snapshot before mutating existingCase (eliminates redundant second DB read)
                    MVCCaseViewModel? beforeSnapshot;
                    try
                    {
                        var beforeSnapshotJson = System.Text.Json.JsonSerializer.Serialize(existingCase);
                        beforeSnapshot = System.Text.Json.JsonSerializer.Deserialize<MVCCaseViewModel>(beforeSnapshotJson);
                    }
                    catch
                    {
                        beforeSnapshot = existingCase;
                    }
                    existingCase.OriginalModifiedDateToken = model.OriginalModifiedDateToken;
                    existingCase.OriginalRowVersionToken = model.OriginalRowVersionToken;

                    // Merge only posted scalar fields onto existingCase so unrendered fields are never wiped
                    var form = Request?.Form;
                    var excludedRoot = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        nameof(MVCCaseViewModel.CaseID),
                        nameof(MVCCaseViewModel.DivisionID),
                        nameof(MVCCaseViewModel.CreatedAt),
                        nameof(MVCCaseViewModel.ThirdPartyFlag),
                        nameof(MVCCaseViewModel.ModifiedBy),
                        nameof(MVCCaseViewModel.ModifiedDate),
                        nameof(MVCCaseViewModel.OriginalModifiedDateToken),
                        nameof(MVCCaseViewModel.RowVersion),
                        nameof(MVCCaseViewModel.OriginalRowVersionToken),
                        nameof(MVCCaseViewModel.InterimOrderFilePath),
                        nameof(MVCCaseViewModel.FavorJudgmentPath),
                        nameof(MVCCaseViewModel.EstCode),
                        nameof(MVCCaseViewModel.CaseTypeCode),
                        nameof(MVCCaseViewModel.MACTID),
                        nameof(MVCCaseViewModel.DivisionName),
                        nameof(MVCCaseViewModel.MACTName),
                        nameof(MVCCaseViewModel.TransferredFromDivisionID),
                        nameof(MVCCaseViewModel.TransferredFromDivisionName),
                        nameof(MVCCaseViewModel.TransferDate),
                        nameof(MVCCaseViewModel.TransferRemarks),
                        nameof(MVCCaseViewModel.IsTransferViewed)
                    };

                    if (form != null)
                    {
                        foreach (var prop in typeof(MVCCaseViewModel).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                        {
                            if (!prop.CanRead || !prop.CanWrite || excludedRoot.Contains(prop.Name)) continue;
                            var pt = prop.PropertyType;
                            if (pt == typeof(AdverseAwardViewModel) || pt == typeof(AppealViewModel) ||
                                typeof(IFormFile).IsAssignableFrom(pt) ||
                                (pt.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(pt) && pt != typeof(string)))
                                continue;

                            if (form.ContainsKey(prop.Name))
                            {
                                prop.SetValue(existingCase, prop.GetValue(model));
                            }
                        }

                        // Preserve EstCode / CaseTypeCode if cascade dropdowns were blank on Edit
                        if (!string.IsNullOrWhiteSpace(model.EstCode))
                        {
                            existingCase.EstCode = model.EstCode.Trim().ToUpperInvariant();
                        }
                        if (!string.IsNullOrWhiteSpace(model.CaseTypeCode))
                        {
                            existingCase.CaseTypeCode = model.CaseTypeCode.Trim();
                        }
                        existingCase.MACTID = model.MACTID > 0 ? model.MACTID : existingCase.MACTID;

                        // Merge posted AdverseAward scalar fields
                        existingCase.AdverseAward ??= new AdverseAwardViewModel();
                        model.AdverseAward ??= new AdverseAwardViewModel();
                        var excludedAdv = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                        {
                            nameof(AdverseAwardViewModel.TR18UploadPath),
                            nameof(AdverseAwardViewModel.PunishmentOrderUploadPath),
                            nameof(AdverseAwardViewModel.SecurityUploadPath),
                            nameof(AdverseAwardViewModel.GovIDProofUploadPath),
                            nameof(AdverseAwardViewModel.AdverseJudgmentUploadPath),
                            nameof(AdverseAwardViewModel.DelayApplicationPath),
                            nameof(AdverseAwardViewModel.DelayCondonedOrderPath),
                            nameof(AdverseAwardViewModel.AgeProofUploadPath)
                        };
                        foreach (var prop in typeof(AdverseAwardViewModel).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                        {
                            if (!prop.CanRead || !prop.CanWrite || excludedAdv.Contains(prop.Name)) continue;
                            var pt = prop.PropertyType;
                            if (typeof(IFormFile).IsAssignableFrom(pt) ||
                                (pt.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(pt) && pt != typeof(string)))
                                continue;

                            if (form.ContainsKey("AdverseAward." + prop.Name))
                            {
                                prop.SetValue(existingCase.AdverseAward, prop.GetValue(model.AdverseAward));
                            }
                        }

                        // Merge child collections only when their section marker or keys are present in Request.Form
                        if (form.ContainsKey("HasPetitionersSection") || form.Keys.Any(k => k.StartsWith("Petitioners[", StringComparison.OrdinalIgnoreCase)))
                        {
                            existingCase.Petitioners = model.Petitioners ?? new List<PetitionerViewModel>();
                        }
                        if (form.ContainsKey("HasOppositeVehiclesSection") || form.Keys.Any(k => k.StartsWith("OppositeVehicleNumbers[", StringComparison.OrdinalIgnoreCase)))
                        {
                            if (!existingCase.ThirdPartyFlag || (model.OppositeVehicleNumbers != null && model.OppositeVehicleNumbers.Any(v => !string.IsNullOrWhiteSpace(v))))
                            {
                                existingCase.OppositeVehicleNumbers = model.OppositeVehicleNumbers ?? new List<string>();
                            }
                        }
                        if (form.ContainsKey("HasConnectedCasesSection") || form.Keys.Any(k => k.StartsWith("ConnectedCases[", StringComparison.OrdinalIgnoreCase)))
                        {
                            existingCase.ConnectedCases = model.ConnectedCases ?? new List<ConnectedCaseViewModel>();
                        }
                        if (existingCase.ThirdPartyFlag && (form.ContainsKey("HasRespondentsSection") || form.Keys.Any(k => k.StartsWith("Respondents[", StringComparison.OrdinalIgnoreCase))))
                        {
                            if (model.Respondents != null && model.Respondents.Any(r => !string.IsNullOrWhiteSpace(r.RespondentName)))
                            {
                                existingCase.Respondents = model.Respondents;
                            }
                        }

                        bool adversePosted = string.Equals(form["HasAdverseWorkflowSection"].ToString(), "true", StringComparison.OrdinalIgnoreCase) && existingCase.DisposalResult == "Against";
                        if (adversePosted || form.Keys.Any(k => k.StartsWith("AdverseAward.PetitionerPWNames[", StringComparison.OrdinalIgnoreCase)))
                            existingCase.AdverseAward.PetitionerPWNames = model.AdverseAward.PetitionerPWNames ?? new List<string>();
                        if (adversePosted || form.Keys.Any(k => k.StartsWith("AdverseAward.Doctors[", StringComparison.OrdinalIgnoreCase)))
                            existingCase.AdverseAward.Doctors = model.AdverseAward.Doctors ?? new List<DoctorEvidenceViewModel>();
                        if (adversePosted || form.Keys.Any(k => k.StartsWith("AdverseAward.RWNames[", StringComparison.OrdinalIgnoreCase)))
                            existingCase.AdverseAward.RWNames = model.AdverseAward.RWNames ?? new List<string>();
                        if (adversePosted || form.Keys.Any(k => k.StartsWith("AdverseAward.RWDesignations[", StringComparison.OrdinalIgnoreCase)))
                            existingCase.AdverseAward.RWDesignations = model.AdverseAward.RWDesignations ?? new List<string>();
                        if (adversePosted || form.Keys.Any(k => k.StartsWith("AdverseAward.ConnectedCases[", StringComparison.OrdinalIgnoreCase)))
                            existingCase.AdverseAward.ConnectedCases = model.AdverseAward.ConnectedCases ?? new List<AdverseConnectedCase>();
                        if (adversePosted || form.Keys.Any(k => k.StartsWith("AdverseAward.CustomCompensationHeads[", StringComparison.OrdinalIgnoreCase)))
                            existingCase.AdverseAward.CustomCompensationHeads = model.AdverseAward.CustomCompensationHeads ?? new List<CustomCompensationHead>();
                        if (adversePosted || form.Keys.Any(k => k.StartsWith("AdverseAward.EnclosedDocuments[", StringComparison.OrdinalIgnoreCase)))
                            existingCase.AdverseAward.EnclosedDocuments = model.AdverseAward.EnclosedDocuments ?? new List<EnclosedDocument>();

                        // Only overwrite TP evidence if explicitly posted
                        existingCase.RespondentEvidence = form.Keys.Any(k => k.StartsWith("RespondentEvidence[", StringComparison.OrdinalIgnoreCase))
                            ? (model.RespondentEvidence ?? new List<RespondentEvidenceViewModel>())
                            : new List<RespondentEvidenceViewModel>();
                        existingCase.CorpEvidence = form.Keys.Any(k => k.StartsWith("CorpEvidence[", StringComparison.OrdinalIgnoreCase))
                            ? (model.CorpEvidence ?? new List<RespondentEvidenceViewModel>())
                            : new List<RespondentEvidenceViewModel>();
                    }

                    // Lock DivisionID and record ModifiedBy
                    existingCase.ModifiedBy = int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int currentUserId) ? currentUserId : existingCase.ModifiedBy;

                    // Handle Interim Order file
                    if (model.InterimOrderFile != null)
                    {
                        existingCase.InterimOrderFilePath = await SaveFileAsync(model.InterimOrderFile, "cases");
                        if (!string.IsNullOrEmpty(existingCase.InterimOrderFilePath)) newUploadedFiles.Add(existingCase.InterimOrderFilePath);
                        existingCase.HasInterimOrder = true;
                    }
                    else if (!string.IsNullOrEmpty(existingCase.InterimOrderFilePath))
                    {
                        existingCase.HasInterimOrder = true;
                    }

                    // Handle File Uploads (Only if new files are uploaded, else preserve existing)
                    existingCase.AdverseAward ??= new AdverseAwardViewModel();
                    model.AdverseAward ??= new AdverseAwardViewModel();

                    if (model.AdverseAward.SecurityDocFile != null)
                    {
                        existingCase.AdverseAward.SecurityUploadPath = await SaveFileAsync(model.AdverseAward.SecurityDocFile, "cases");
                        if (!string.IsNullOrEmpty(existingCase.AdverseAward.SecurityUploadPath)) newUploadedFiles.Add(existingCase.AdverseAward.SecurityUploadPath);
                    }
                    if (model.AdverseAward.IAFile != null)
                    {
                        existingCase.AdverseAward.DelayApplicationPath = await SaveFileAsync(model.AdverseAward.IAFile, "cases");
                        if (!string.IsNullOrEmpty(existingCase.AdverseAward.DelayApplicationPath)) newUploadedFiles.Add(existingCase.AdverseAward.DelayApplicationPath);
                    }
                    if (model.AdverseAward.DelayOrderFile != null)
                    {
                        existingCase.AdverseAward.DelayCondonedOrderPath = await SaveFileAsync(model.AdverseAward.DelayOrderFile, "cases");
                        if (!string.IsNullOrEmpty(existingCase.AdverseAward.DelayCondonedOrderPath)) newUploadedFiles.Add(existingCase.AdverseAward.DelayCondonedOrderPath);
                    }

                    if (existingCase.DisposalResult == "Against")
                    {
                        if (model.AdverseAward.TR18File != null)
                        {
                            existingCase.AdverseAward.TR18UploadPath = await SaveFileAsync(model.AdverseAward.TR18File, "cases");
                            if (!string.IsNullOrEmpty(existingCase.AdverseAward.TR18UploadPath)) newUploadedFiles.Add(existingCase.AdverseAward.TR18UploadPath);
                        }
                        if (model.AdverseAward.PunishmentOrderFile != null)
                        {
                            existingCase.AdverseAward.PunishmentOrderUploadPath = await SaveFileAsync(model.AdverseAward.PunishmentOrderFile, "cases");
                            if (!string.IsNullOrEmpty(existingCase.AdverseAward.PunishmentOrderUploadPath)) newUploadedFiles.Add(existingCase.AdverseAward.PunishmentOrderUploadPath);
                        }
                        if (model.AdverseAward.GovIDProofFile != null)
                        {
                            existingCase.AdverseAward.GovIDProofUploadPath = await SaveFileAsync(model.AdverseAward.GovIDProofFile, "cases");
                            if (!string.IsNullOrEmpty(existingCase.AdverseAward.GovIDProofUploadPath)) newUploadedFiles.Add(existingCase.AdverseAward.GovIDProofUploadPath);
                        }
                        if (model.AdverseAward.AdverseJudgmentFile != null)
                        {
                            existingCase.AdverseAward.AdverseJudgmentUploadPath = await SaveFileAsync(model.AdverseAward.AdverseJudgmentFile, "cases");
                            if (!string.IsNullOrEmpty(existingCase.AdverseAward.AdverseJudgmentUploadPath)) newUploadedFiles.Add(existingCase.AdverseAward.AdverseJudgmentUploadPath);
                        }
                        if (model.AdverseAward.AgeProofFile != null)
                        {
                            existingCase.AdverseAward.AgeProofUploadPath = await SaveFileAsync(model.AdverseAward.AgeProofFile, "cases");
                            if (!string.IsNullOrEmpty(existingCase.AdverseAward.AgeProofUploadPath)) newUploadedFiles.Add(existingCase.AdverseAward.AgeProofUploadPath);
                        }
                    }

                    // Synchronize ClaimPetitionDate and IsAllegedAccident
                    if (existingCase.ClaimPetitionDate == null && existingCase.AdverseAward.ClaimPetitionDate != null)
                        existingCase.ClaimPetitionDate = existingCase.AdverseAward.ClaimPetitionDate;
                    else if (existingCase.AdverseAward.ClaimPetitionDate == null && existingCase.ClaimPetitionDate != null)
                        existingCase.AdverseAward.ClaimPetitionDate = existingCase.ClaimPetitionDate;

                    existingCase.IsAllegedAccident = existingCase.IsAllegedAccident || existingCase.AdverseAward.IsAllegedAccident;
                    existingCase.AdverseAward.IsAllegedAccident = existingCase.IsAllegedAccident;

                    // Clean & sanitize CNR Number
                    if (!string.IsNullOrWhiteSpace(existingCase.CNRNumber))
                    {
                        existingCase.CNRNumber = existingCase.CNRNumber.Trim().ToUpperInvariant();
                    }

                    bool updated = _caseRepo.UpdateCase(existingCase);
                    if (!updated)
                    {
                        foreach (var p in newUploadedFiles) TryDeleteUploadedFile(p);
                        TempData["ErrorMessage"] = "Failed to save changes to the database. Please try again.";
                        var errDivs = _masterRepo.GetAllDivisions();
                        ViewBag.Divisions = errDivs;
                        ViewBag.UserDivisionName = errDivs.FirstOrDefault(d => d.DivisionID == existingCase.DivisionID)?.DivisionNameEnglish;
                        ViewBag.MACTs = _masterRepo.GetAllMACTs();
                        ViewBag.Advocates = _masterRepo.GetAllAdvocates();
                        return View(existingCase);
                    }
                    newUploadedFiles.Clear(); // Committed — never delete files referenced by saved row

                    // Register into eCourts Tracked Cases table ONLY AFTER main case update commits (Atomicity)
                    if (!string.IsNullOrWhiteSpace(existingCase.CNRNumber))
                    {
                        try
                        {
                            string caseTypeCode = string.IsNullOrEmpty(existingCase.CaseTypeCode) ? "83" : existingCase.CaseTypeCode;
                            await _ecourtsRepo.SaveTrackedCaseAsync(new MVCCaseManagement.DAL.TrackedCaseModel
                            {
                                CNRNumber = existingCase.CNRNumber,
                                EstCode = existingCase.EstCode,
                                CaseTypeCode = caseTypeCode,
                                RegNo = existingCase.MVCNo,
                                RegYear = existingCase.MVCYear
                            });
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to register tracked case for CNR {CNR} in Edit", existingCase.CNRNumber);
                        }
                    }

                    _ = _activityLogger.LogCaseUpdatedAsync("MVC", existingCase.CaseID, $"MVC {existingCase.MVCNo}/{existingCase.MVCYear}", existingCase.VehicleNo, null, beforeSnapshot, existingCase);

                    if (model.LinkedAppeal != null)
                    {
                        model.LinkedAppeal.CaseID = existingCase.CaseID;
                        _appealRepo.SaveAppeal(model.LinkedAppeal);
                    }
                    
                    TempData["SuccessMessage"] = "Case details updated successfully.";

                    if (existingCase.ThirdPartyFlag)
                    {
                        return RedirectToAction("ThirdPartyList");
                    }
                    return RedirectToAction("Index");
                }
                catch (System.Data.DBConcurrencyException cex)
                {
                    foreach (var p in newUploadedFiles) TryDeleteUploadedFile(p);
                    TempData["ErrorMessage"] = cex.Message;
                    _logger.LogWarning(cex, "Concurrency conflict updating case ID {CaseID}", model.CaseID);

                    // Refresh concurrency tokens & locked Division display from current DB state
                    model.DivisionID = existingCase.DivisionID;
                    model.DivisionName = existingCase.DivisionName;
                    model.ModifiedDate = existingCase.ModifiedDate;
                    model.RowVersion = existingCase.RowVersion;

                    var divisions = _masterRepo.GetAllDivisions();
                    ViewBag.Divisions = divisions;
                    ViewBag.UserDivisionName = divisions.FirstOrDefault(d => d.DivisionID == existingCase.DivisionID)?.DivisionNameEnglish;
                    ViewBag.MACTs = _masterRepo.GetAllMACTs();
                    ViewBag.Advocates = _masterRepo.GetAllAdvocates();
                    return View(model);
                }
                catch (Exception ex)
                {
                    if (IsConfirmedUncommitted(ex)) foreach (var p in newUploadedFiles) TryDeleteUploadedFile(p);
                    TempData["ErrorMessage"] = "Error updating case. Please try again. " + ex.Message;
                    _logger.LogError(ex, "Error updating case ID {CaseID}", model.CaseID);

                    // Refresh concurrency tokens & locked Division display from current DB state
                    model.DivisionID = existingCase.DivisionID;
                    model.DivisionName = existingCase.DivisionName;
                    model.ModifiedDate = existingCase.ModifiedDate;
                    model.RowVersion = existingCase.RowVersion;
                    
                    // Re-populate dropdowns on error
                    var divisions = _masterRepo.GetAllDivisions();
                    ViewBag.Divisions = divisions;
                    ViewBag.UserDivisionName = divisions.FirstOrDefault(d => d.DivisionID == existingCase.DivisionID)?.DivisionNameEnglish;
                    ViewBag.MACTs = _masterRepo.GetAllMACTs();
                    ViewBag.Advocates = _masterRepo.GetAllAdvocates();
                    return View(model);
                }
            }

            // Re-populate dropdowns on validation error and surface error message explicitly
            model.DivisionID = existingCase.DivisionID;
            model.DivisionName = existingCase.DivisionName;
            model.ModifiedDate = existingCase.ModifiedDate;
            model.RowVersion = existingCase.RowVersion;
            var editErrors = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct().ToList();
            if (editErrors.Count > 0)
            {
                TempData["ErrorMessage"] = "Please fix the following errors before updating: " + string.Join(" | ", editErrors);
            }
            var valDivisions = _masterRepo.GetAllDivisions();
            ViewBag.Divisions = valDivisions;
            ViewBag.UserDivisionName = valDivisions.FirstOrDefault(d => d.DivisionID == existingCase.DivisionID)?.DivisionNameEnglish;
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllAdvocates();
            return View(model);
        }

        [Route("/Case/Transfer")]
        [Route("/Transfer/MVC")]
        public IActionResult Transfer()
        {
            var divIdString = User.FindFirstValue("DivisionID");
            int divisionId = int.TryParse(divIdString, out int id) ? id : 0;
            var divName = User.FindFirstValue("DivisionName");

            ViewBag.Divisions = _masterRepo.GetAllDivisions();
            ViewBag.MACTs = _masterRepo.GetAllMACTs();

            var model = new TransferViewModel
            {
                FromDivisionID = divisionId,
                FromDivisionName = divName
            };

            return View(model);
        }

        [HttpGet]
        [Route("/Case/SearchTransferCase")]
        public IActionResult SearchTransferCase(string mvcNo, int year, int mactId)
        {
            var c = User.IsCentralOffice()
                ? _caseRepo.GetCaseByMVCDetails(mvcNo, year, mactId)
                : _caseRepo.GetCaseByMvcDetails(User.GetDivisionId(), mvcNo, year, mactId);

            if (c != null)
            {
                return Json(new { 
                    success = true, 
                    caseId = c.CaseID,
                    petitionerName = c.Petitioners.FirstOrDefault()?.PetitionerName ?? "N/A",
                    divisionName = c.DivisionName,
                    currentDivisionId = c.DivisionID
                });
            }

            return Json(new { success = false, message = "Case not found with the provided details." });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Route("/Case/ProcessTransfer")]
        public IActionResult ProcessTransfer(TransferViewModel model)
        {
            // CaseID is bound from hidden field
            if (model.CaseID == 0)
            {
                // Try to find the case if ID missing but details present (unlikely with proper form)
                TempData["ErrorMessage"] = "Please search and select a valid case first.";
                return RedirectToAction("Transfer");
            }

            if (model.ToDivisionID == 0)
            {
                TempData["ErrorMessage"] = "Please select a target division.";
                return RedirectToAction("Transfer");
            }

            // Verify current division of case
            var c = _caseRepo.GetCaseById(model.CaseID);
            if (c == null)
            {
                TempData["ErrorMessage"] = "Case not found.";
                return RedirectToAction("Transfer");
            }
            if (!User.CanAccessDivision(c.DivisionID))
            {
                _logger.LogWarning("Unauthorized transfer attempt by user {User} for Case {CaseID} belonging to Division {DivID}", User.Identity?.Name, model.CaseID, c.DivisionID);
                TempData["ErrorMessage"] = "Access Denied: You cannot transfer a case from another division.";
                return RedirectToAction("Transfer");
            }
            if (c.DivisionID == model.ToDivisionID)
            {
                 TempData["ErrorMessage"] = "Case is already in the target division.";
                 return RedirectToAction("Transfer");
            }
            
            var success = _caseRepo.TransferCase(model.CaseID, model.ToDivisionID, model.TransferRemarks ?? "");
            if (success)
            {
                var targetDiv = _masterRepo.GetAllDivisions().FirstOrDefault(d => d.DivisionID == model.ToDivisionID);
                var srcDiv = _masterRepo.GetAllDivisions().FirstOrDefault(d => d.DivisionID == (c != null ? c.DivisionID : 0));
                _ = _activityLogger.LogCaseTransferredAsync("MVC", model.CaseID, $"MVC {c?.MVCNo}/{c?.MVCYear}", c?.DivisionID ?? 0, model.ToDivisionID, srcDiv?.DivisionNameEnglish ?? "Source Division", targetDiv?.DivisionNameEnglish ?? "Target Division", model.TransferRemarks);
                TempData["SuccessMessage"] = $"Case successfully transferred to {targetDiv?.DivisionNameEnglish}.";
                return RedirectToAction("Transfer");
            }
            else
            {
                TempData["ErrorMessage"] = "Error occurred during transfer. Please try again.";
                return RedirectToAction("Transfer");
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Route("/Case/TransferFromDetails")]
        public IActionResult TransferFromDetails(int caseId, int toDivisionId, string? remarks)
        {
            if (caseId == 0 || toDivisionId == 0)
            {
                TempData["TransferError"] = toDivisionId == 0 ? "Please select a target division." : "Invalid case.";
                return RedirectToAction("Details", new { id = caseId });
            }

            var c = _caseRepo.GetCaseById(caseId);
            if (c == null)
            {
                TempData["TransferError"] = "Case not found.";
                return RedirectToAction("Details", new { id = caseId });
            }
            if (!User.CanAccessDivision(c.DivisionID))
            {
                _logger.LogWarning("Unauthorized transfer attempt by user {User} for Case {CaseID} belonging to Division {DivID}", User.Identity?.Name, caseId, c.DivisionID);
                TempData["TransferError"] = "Access Denied: You cannot transfer a case from another division.";
                return RedirectToAction("Details", new { id = caseId });
            }
            if (c.DivisionID == toDivisionId)
            {
                TempData["TransferError"] = "Case is already in the selected division.";
                return RedirectToAction("Details", new { id = caseId });
            }

            var success = _caseRepo.TransferCase(caseId, toDivisionId, remarks ?? "");
            if (success)
            {
                var targetDiv = _masterRepo.GetAllDivisions().FirstOrDefault(d => d.DivisionID == toDivisionId);
                var srcDiv = _masterRepo.GetAllDivisions().FirstOrDefault(d => d.DivisionID == (c != null ? c.DivisionID : 0));
                _ = _activityLogger.LogCaseTransferredAsync("MVC", caseId, $"MVC {c.MVCNo}/{c.MVCYear}", c.DivisionID, toDivisionId, srcDiv?.DivisionNameEnglish ?? "Source Division", targetDiv?.DivisionNameEnglish ?? "Target Division", remarks);
                TempData["TransferSuccess"] = $"Case MVC {c.MVCNo}/{c.MVCYear} successfully transferred to {targetDiv?.DivisionNameEnglish}.";
            }
            else
            {
                TempData["TransferError"] = "Transfer failed. Please try again.";
            }
            return RedirectToAction("Details", new { id = caseId });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Route("/Case/DismissTransferNotification")]
        public IActionResult DismissTransferNotification(int caseId)
        {
            if (caseId <= 0) return Json(new { success = false, message = "Invalid case ID." });
            var c = _caseRepo.GetCaseById(caseId);
            if (c == null || !User.CanAccessDivision(c.DivisionID))
            {
                return StatusCode(403, new { success = false, message = "Access Denied." });
            }
            _caseRepo.MarkTransferAsViewed(caseId);
            return Json(new { success = true });
        }

        [HttpGet]
        public IActionResult GetLinkedCases(string vehicleNo, DateTime accidentDate)
        {
            if (string.IsNullOrEmpty(vehicleNo)) return Json(new List<ConnectedCaseViewModel>());
            
            var cases = _caseRepo.SearchLinkedCases(vehicleNo, accidentDate);
            return Json(cases);
        }
        [HttpGet]
        public IActionResult GetAdvocates(int divisionId)
        {
            var advocates = _caseRepo.GetAdvocatesByDivision(divisionId);
            return Json(advocates);
        }

        private static bool IsConfirmedUncommitted(Exception ex)
        {
            if (ex is TimeoutException) return false;
            if (ex is Microsoft.Data.SqlClient.SqlException sqlEx &&
                (sqlEx.Number == -2 || sqlEx.Number == -1 || sqlEx.Number == 0 ||
                 sqlEx.Number == 64 || sqlEx.Number == 233 || sqlEx.Number == 10053 || sqlEx.Number == 10054))
            {
                return false; // Ambiguous transport/timeout outcome — retain uploaded files for reconciliation
            }
            return true;
        }

        private void TryDeleteUploadedFile(string? relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return;
            try
            {
                string trimmed = relativePath.TrimStart('/', '\\').Replace('/', Path.DirectorySeparatorChar);
                if (!string.IsNullOrEmpty(_environment?.WebRootPath))
                {
                    string webPath = Path.Combine(_environment.WebRootPath, trimmed);
                    if (System.IO.File.Exists(webPath)) System.IO.File.Delete(webPath);
                }
                if (!string.IsNullOrEmpty(_environment?.ContentRootPath))
                {
                    string contentPath = Path.Combine(_environment.ContentRootPath, trimmed);
                    if (System.IO.File.Exists(contentPath)) System.IO.File.Delete(contentPath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not clean up orphaned uploaded file {Path}", relativePath);
            }
        }

        private async Task<string?> SaveFileAsync(IFormFile? file, string folder)
        {
            if (file == null || file.Length == 0) return null;

            if (_storageService != null)
            {
                return await _storageService.SaveFileAsync(file, folder);
            }

            return SaveFile(file, folder);
        }

        private string? SaveFile(IFormFile? file, string folder)
        {
            if (file == null || file.Length == 0) return null;

            if (_storageService != null)
            {
                return _storageService.SaveFileAsync(file, folder).GetAwaiter().GetResult();
            }

            // 1. FILE SIZE VALIDATION (10MB max)
            const long maxFileSize = 10 * 1024 * 1024; // 10MB
            if (file.Length > maxFileSize)
            {
                throw new InvalidOperationException($"File size exceeds maximum allowed size of 10MB. File size: {file.Length /1024 / 1024}MB");
            }

            // 2. FILE EXTENSION VALIDATION (PDF only)
            var allowedExtensions = new[] { ".pdf" };
            var fileExtension = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!allowedExtensions.Contains(fileExtension))
            {
                throw new InvalidOperationException($"Invalid file type. Only PDF files are allowed. Uploaded file type: {fileExtension}");
            }

            // 3. FILENAME SANITIZATION - Remove potentially dangerous characters and replace spaces with underscores
            var originalFileName = Path.GetFileNameWithoutExtension(file.FileName);
            var sanitizedFileName = string.Concat(originalFileName.Where(c => 
                char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == ' '
            )).Trim().Replace(" ", "_");
            
            if (string.IsNullOrWhiteSpace(sanitizedFileName))
            {
                sanitizedFileName = "document";
            }

            // 4. CHECK FOR SUSPICIOUS PATTERNS (basic malware detection)
            using (var stream = file.OpenReadStream())
            {
                var buffer = new byte[512];
                int bytesRead = stream.Read(buffer, 0, buffer.Length);
                stream.Position = 0; // Reset for later use
                
                // Check for PDF signature
                var pdfSignature = new byte[] { 0x25, 0x50, 0x44, 0x46 }; // %PDF
                bool isPdf = true;
                if (bytesRead < pdfSignature.Length)
                {
                    isPdf = false;
                }
                else
                {
                    for (int i = 0; i < pdfSignature.Length; i++)
                    {
                        if (buffer[i] != pdfSignature[i])
                        {
                            isPdf = false;
                            break;
                        }
                    }
                }
                
                if (!isPdf)
                {
                    throw new InvalidOperationException("File appears to be corrupted or not a valid PDF file.");
                }
            }

            // 5. CREATE UPLOAD DIRECTORIES IF NOT EXISTS (Both ContentRoot & WebRoot for persistence across deploys)
            var contentFolder = Path.Combine(_environment.ContentRootPath, "uploads", folder);
            if (!Directory.Exists(contentFolder)) Directory.CreateDirectory(contentFolder);

            var uploadsFolder = Path.Combine(_environment.WebRootPath, "uploads", folder);
            if (!Directory.Exists(uploadsFolder)) Directory.CreateDirectory(uploadsFolder);

            // 6. GENERATE UNIQUE FILENAME (GUID + timestamp + sanitized name)
            var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss");
            var uniqueFileName = $"{Guid.NewGuid()}_{timestamp}_{sanitizedFileName}{fileExtension}";
            var filePath = Path.Combine(uploadsFolder, uniqueFileName);
            var contentFilePath = Path.Combine(contentFolder, uniqueFileName);

            // 7. SAVE FILE SECURELY TO BOTH LOCATIONS
            try
            {
                using (var fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    file.CopyTo(fileStream);
                }

                try
                {
                    System.IO.File.Copy(filePath, contentFilePath, overwrite: true);
                }
                catch (Exception exCopy)
                {
                    _logger.LogWarning(exCopy, "Could not copy uploaded file to ContentRoot uploads directory.");
                }
                
                _logger.LogInformation("File uploaded: {FileName} ({Size} bytes)", uniqueFileName, file.Length);
                
                return $"/uploads/{folder}/{uniqueFileName}";
            }
            catch (Exception ex)
            {
                // Clean up partial file if save failed
                if (System.IO.File.Exists(filePath))
                {
                    try { System.IO.File.Delete(filePath); } catch { }
                }
                if (System.IO.File.Exists(contentFilePath))
                {
                    try { System.IO.File.Delete(contentFilePath); } catch { }
                }
                
                _logger.LogError(ex, "Error saving uploaded file");
                throw new InvalidOperationException("Failed to save file. Please try again.", ex);
            }
        }

        // ========================================
        // Case Payment API Endpoints
        // ========================================

        [HttpGet]
        public IActionResult GetPayments(int caseId)
        {
            try
            {
                var kase = _caseRepo.GetCaseById(caseId);
                if (kase == null) return NotFound();
                if (!User.CanAccessDivision(kase.DivisionID)) return Forbid();

                var payments = _paymentRepo.GetPaymentsByCaseId(caseId);
                return Json(payments);
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult AddPayment([FromBody] CasePaymentViewModel payment)
        {
            try
            {
                if (payment == null) return BadRequest();
                var kase = _caseRepo.GetCaseById(payment.CaseID);
                if (kase == null) return NotFound();
                if (!User.CanAccessDivision(kase.DivisionID)) return Forbid();

                if (!ModelState.IsValid)
                    return BadRequest(ModelState);

                var username = User.Identity?.Name ?? "System";
                payment.CreatedBy = username;
                payment.CreatedDate = DateTime.Now;

                var paymentId = _paymentRepo.AddPayment(payment);
                _ = _activityLogger.LogSubEntityActionAsync("MVC", payment.CaseID, $"Case #{payment.CaseID}", "PAYMENT_ADDED", $"Recorded payment of ₹{payment.Amount:N2} (Cheque: {payment.ChequeNumber})", payment);
                return Json(new { success = true, paymentId });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeletePayment(int paymentId)
        {
            try
            {
                int caseId = _paymentRepo.GetCaseIdByPaymentId(paymentId);
                if (caseId <= 0 && !User.IsCentralOffice()) return NotFound();
                if (caseId > 0)
                {
                    var kase = _caseRepo.GetCaseById(caseId);
                    if (kase == null) return NotFound();
                    if (!User.CanAccessDivision(kase.DivisionID)) return Forbid();
                }

                var result = _paymentRepo.DeletePayment(paymentId);
                if (result)
                {
                    _ = _activityLogger.LogSubEntityActionAsync("MVC", 0, "Payment Record", "PAYMENT_DELETED", $"Deleted payment record #{paymentId}");
                }
                return Json(new { success = result });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        private int ResolveMactId(string? estCode, int currentMactId)
        {
            if (!string.IsNullOrWhiteSpace(estCode))
            {
                string cleanEst = estCode.Trim().ToUpperInvariant();
                var macts = _masterRepo.GetAllMACTs().ToList();

                var matched = macts.FirstOrDefault(m => 
                    !string.IsNullOrEmpty(m.MACTCode) && m.MACTCode.Trim().Equals(cleanEst, StringComparison.OrdinalIgnoreCase));

                if (matched == null)
                {
                    if (cleanEst.StartsWith("KADW02"))
                        matched = macts.FirstOrDefault(m => m.MACTName.Contains("Hubballi", StringComparison.OrdinalIgnoreCase));
                    else if (cleanEst.StartsWith("KADW"))
                        matched = macts.FirstOrDefault(m => m.MACTName.Contains("Dharwad", StringComparison.OrdinalIgnoreCase));
                    else if (cleanEst.StartsWith("KABG"))
                        matched = macts.FirstOrDefault(m => m.MACTName.Contains("Belagavi", StringComparison.OrdinalIgnoreCase) || m.MACTName.Contains("Belgaum", StringComparison.OrdinalIgnoreCase));
                    else if (cleanEst.StartsWith("KAUK"))
                        matched = macts.FirstOrDefault(m => m.MACTName.Contains("Karwar", StringComparison.OrdinalIgnoreCase) || m.MACTName.Contains("Sirsi", StringComparison.OrdinalIgnoreCase) || m.MACTName.Contains("Uttara", StringComparison.OrdinalIgnoreCase));
                    else if (cleanEst.StartsWith("KAGD"))
                        matched = macts.FirstOrDefault(m => m.MACTName.Contains("Gadag", StringComparison.OrdinalIgnoreCase));
                    else if (cleanEst.StartsWith("KAHA"))
                        matched = macts.FirstOrDefault(m => m.MACTName.Contains("Haveri", StringComparison.OrdinalIgnoreCase));
                    else if (cleanEst.StartsWith("KABJ"))
                        matched = macts.FirstOrDefault(m => m.MACTName.Contains("Vijayapura", StringComparison.OrdinalIgnoreCase) || m.MACTName.Contains("Bijapur", StringComparison.OrdinalIgnoreCase));
                    else if (cleanEst.StartsWith("KABK"))
                        matched = macts.FirstOrDefault(m => m.MACTName.Contains("Bagalkot", StringComparison.OrdinalIgnoreCase));
                    else if (cleanEst.StartsWith("KAHC"))
                        matched = macts.FirstOrDefault(m => m.MACTName.Contains("High Court", StringComparison.OrdinalIgnoreCase));
                }

                if (matched != null && matched.MACTID > 0)
                {
                    return matched.MACTID;
                }

                // Auto-create MACT entry if missing
                try
                {
                    string courtName = GetCourtNameFromEstCode(cleanEst);
                    string location = GetLocationFromEstCode(cleanEst);
                    _masterRepo.AddMACT(new MACT
                    {
                        MACTCode = cleanEst,
                        MACTName = courtName,
                        Location = location
                    });

                    var created = _masterRepo.GetAllMACTs().FirstOrDefault(m => 
                        (!string.IsNullOrEmpty(m.MACTCode) && m.MACTCode.Equals(cleanEst, StringComparison.OrdinalIgnoreCase)) ||
                        m.MACTName == courtName);

                    if (created != null && created.MACTID > 0)
                    {
                        return created.MACTID;
                    }
                }
                catch { }
            }

            if (currentMactId > 0)
            {
                return currentMactId;
            }

            return 1;
        }

        private string GetCourtNameFromEstCode(string estCode)
        {
            if (estCode.StartsWith("KADW02")) return "Addl Senior Civil Judge & JMFC, Hubballi [KADW02]";
            if (estCode.StartsWith("KADW")) return "Principal District & Sessions Court, Dharwad [KADW01]";
            if (estCode.StartsWith("KABG")) return "Principal District & Sessions Court, Belagavi [KABG01]";
            if (estCode.StartsWith("KAUKA2")) return "SENIOR CIVIL JUDGE AND PRL. JMFC, SIRSI";
            if (estCode.StartsWith("KAUK")) return "Principal District & Sessions Court, Karwar [KAUK01]";
            if (estCode.StartsWith("KAGD")) return "Principal District & Sessions Court, Gadag [KAGD01]";
            if (estCode.StartsWith("KAHA")) return "Principal District & Sessions Court, Haveri [KAHA01]";
            if (estCode.StartsWith("KABJ")) return "Principal District & Sessions Court, Vijayapura [KABJ01]";
            if (estCode.StartsWith("KABK")) return "Principal District & Sessions Court, Bagalkot [KABK01]";
            if (estCode.StartsWith("KAHC02")) return "High Court of Karnataka, Dharwad Bench [KAHC02]";
            if (estCode.StartsWith("KAHC03")) return "High Court of Karnataka, Kalaburagi Bench [KAHC03]";
            if (estCode.StartsWith("KAHC")) return "High Court of Karnataka, Principal Bench Bengaluru [KAHC01]";
            return $"MACT Court [{estCode}]";
        }

        private string GetLocationFromEstCode(string estCode)
        {
            if (estCode.StartsWith("KADW02")) return "Hubballi";
            if (estCode.StartsWith("KADW")) return "Dharwad";
            if (estCode.StartsWith("KABG")) return "Belagavi";
            if (estCode.StartsWith("KAUK")) return "Karwar";
            if (estCode.StartsWith("KAGD")) return "Gadag";
            if (estCode.StartsWith("KAHA")) return "Haveri";
            if (estCode.StartsWith("KABJ")) return "Vijayapura";
            if (estCode.StartsWith("KABK")) return "Bagalkot";
            return "Karnataka";
        }

        [HttpPost]
        public async Task<IActionResult> UpdateCnr(int caseId, string? cnrNumber)
        {
            bool isCO = User.IsCentralOffice();
            int userDivId = User.GetDivisionId();

            var dbCase = _caseRepo.GetCaseById(caseId);
            if (dbCase == null)
            {
                return Json(new { success = false, message = "MVC Case not found." });
            }

            // IDOR Protection: Non-CO users can only update their own division's cases
            if (!isCO && dbCase.DivisionID != userDivId && !User.IsInRole("Admin"))
            {
                return Json(new { success = false, message = "Access denied: You cannot edit cases from other divisions." });
            }

            string? cleanCnr = cnrNumber?.Trim().ToUpperInvariant();
            if (!string.IsNullOrEmpty(cleanCnr))
            {
                if (cleanCnr.Length != 16)
                {
                    return Json(new { success = false, message = "CNR Number must be exactly 16 alphanumeric characters." });
                }
            }
            else
            {
                cleanCnr = null;
            }

            string? estCode = !string.IsNullOrEmpty(cleanCnr) && cleanCnr.Length >= 6 ? cleanCnr.Substring(0, 6) : null;
            bool updated = _caseRepo.UpdateCNR(caseId, cleanCnr, estCode);

            if (updated)
            {
                _ = _activityLogger.LogSubEntityActionAsync("MVC", caseId, $"MVC {dbCase.MVCNo}/{dbCase.MVCYear}", "CNR_UPDATED", string.IsNullOrEmpty(cleanCnr) ? "Unlinked CNR Number" : $"Updated CNR to {cleanCnr} (Est: {estCode})", new { CNRNumber = cleanCnr, EstCode = estCode });

                if (!string.IsNullOrEmpty(cleanCnr))
                {
                    try
                    {
                        await _ecourtsRepo.SaveTrackedCaseAsync(new MVCCaseManagement.DAL.TrackedCaseModel
                        {
                            CNRNumber = cleanCnr,
                            EstCode = estCode ?? "",
                            CaseTypeCode = "MVC",
                            RegNo = dbCase.MVCNo ?? "",
                            RegYear = dbCase.MVCYear
                        });
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to register tracked case for MVC CNR {CNR}", cleanCnr);
                    }
                }

                return Json(new { 
                    success = true, 
                    message = string.IsNullOrEmpty(cleanCnr) ? "CNR Number unlinked successfully." : $"CNR Number successfully updated to {cleanCnr}.",
                    cnrNumber = cleanCnr ?? "",
                    estCode = estCode ?? ""
                });
            }

            return Json(new { success = false, message = "Failed to update CNR Number in database." });
        }
    }
}

