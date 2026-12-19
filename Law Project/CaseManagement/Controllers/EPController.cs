using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MVCCaseManagement.DAL;
using MVCCaseManagement.Models;
using System.Security.Claims;
using MVCCaseManagement.Services.Audit;
using MVCCaseManagement.Utils;

namespace MVCCaseManagement.Controllers
{
    [Authorize]
    public class EPController : Controller
    {
        private readonly IEPRepository _epRepo;
        private readonly ICaseRepository _caseRepo;
        private readonly IMasterRepository _masterRepo;
        private readonly ICaseActivityLogger _activityLogger;

        public EPController(IEPRepository epRepo, ICaseRepository caseRepo, IMasterRepository masterRepo, ICaseActivityLogger activityLogger)
        {
            _epRepo = epRepo;
            _caseRepo = caseRepo;
            _masterRepo = masterRepo;
            _activityLogger = activityLogger;
        }

        public IActionResult Index(int page = 1, string search = "", string status = "all")
        {
            int pageSize = 10;
            bool isCentralOffice = User.IsCentralOffice();
            int divisionId = isCentralOffice ? 0 : User.GetDivisionId();

            // Default CO view: Sent to CO if no filter active
            if (isCentralOffice && string.IsNullOrEmpty(search) && status == "all" && !Request.Query.ContainsKey("status"))
            {
                status = "SentToCO";
            }

            var eps = _epRepo.GetAllEPs(isCentralOffice ? 0 : divisionId, page, pageSize, search, status);
            var totalCount = _epRepo.GetTotalEPCount(isCentralOffice ? 0 : divisionId, search, status);

            ViewBag.CurrentPage = page;
            ViewBag.TotalPages = (int)Math.Ceiling((double)totalCount / pageSize);
            ViewBag.CurrentSearch = search;
            ViewBag.CurrentStatus = status;
            ViewBag.IsCentralOffice = isCentralOffice;

            return View(eps);
        }

        public IActionResult Create(int? caseId)
        {
            int divisionId = User.IsCentralOffice() ? 0 : User.GetDivisionId();
            var divisions = _masterRepo.GetAllDivisions();
            var userDiv = divisions.FirstOrDefault(d => d.DivisionID == divisionId);

            var model = new EPViewModel
            {
                DivisionID = divisionId,
                DivisionName = userDiv?.DivisionNameEnglish ?? (User.IsInRole("Admin") ? "Central Office (Admin)" : "Unknown")
            };

            if (caseId.HasValue)
            {
                var caseDetails = _caseRepo.GetCaseById(caseId.Value);
                if (caseDetails != null)
                {
                    if (!User.CanAccessDivision(caseDetails.DivisionID)) return Forbid();
                    model.CaseID = caseId.Value;
                    model.ArisingFromMVCNo = caseDetails.MVCNo;
                    model.ArisingFromMVCYear = caseDetails.MVCYear;
                    model.ArisingFromMACT = caseDetails.MACTName;
                    model.VehicleNo = caseDetails.VehicleNo;
                    model.AccidentDate = caseDetails.AccidentDate;
                    model.CNRNumber = caseDetails.CNRNumber;
                    model.EstCode = caseDetails.EstCode;
                    model.CaseTypeCode = caseDetails.CaseTypeCode;
                    model.DivisionID = caseDetails.DivisionID;
                    model.DivisionName = caseDetails.DivisionName;

                    if (caseDetails.AdverseAward != null)
                    {
                        model.AwardAmount = caseDetails.AdverseAward.AwardAmount;
                        model.InterestRate = caseDetails.AdverseAward.InterestRate;
                        model.LiabilityPercentage = caseDetails.AdverseAward.LiabilityPercentage;
                        model.OriginalMVCStatus = caseDetails.DisposalResult ?? "Against";
                        if (!string.IsNullOrEmpty(caseDetails.AdverseAward.EPNumber))
                            model.EPNumber = caseDetails.AdverseAward.EPNumber;
                        if (!string.IsNullOrEmpty(caseDetails.AdverseAward.EPCourt))
                            model.EPCourt = caseDetails.AdverseAward.EPCourt;
                        if (!string.IsNullOrEmpty(caseDetails.AdverseAward.EPStage))
                            model.EPStatus = caseDetails.AdverseAward.EPStage;
                        if (caseDetails.AdverseAward.EPNextHearingDate.HasValue)
                            model.NextHearingDate = caseDetails.AdverseAward.EPNextHearingDate;
                    }
                }
            }
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllLabourAdvocates();
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Create(EPViewModel model)
        {
            if (model.CaseID == 0)
            {
                ModelState.AddModelError("CaseID", "Please search and select an MVC case to link with this EP.");
            }
            else
            {
                var caseDetails = _caseRepo.GetCaseById(model.CaseID);
                if (caseDetails == null)
                {
                    ModelState.AddModelError("CaseID", "Linked MVC case not found.");
                }
                else if (!User.CanAccessDivision(caseDetails.DivisionID))
                {
                    return Forbid();
                }
                else
                {
                    model.DivisionID = caseDetails.DivisionID;
                    model.DivisionName = caseDetails.DivisionName;
                }
            }

            if (ModelState.IsValid)
            {
                try
                {
                    int epId = _epRepo.SaveEP(model);
                    if (epId > 0)
                    {
                        _ = _activityLogger.LogCaseCreatedAsync(
                            "EP",
                            epId,
                            $"EP {model.EPNumber}",
                            model.VehicleNo,
                            model.EPCourt,
                            model,
                            $"Registered Execution Petition (EP) #{model.EPNumber} (Arising from MVC: {model.ArisingFromMVCNo}/{model.ArisingFromMVCYear}, Court: {model.EPCourt})");

                        TempData["SuccessMessage"] = "EP Details saved successfully!";
                        return RedirectToAction(nameof(Index));
                    }
                    else
                    {
                        ModelState.AddModelError("", "Failed to save EP details. Please try again.");
                    }
                }
                catch (Exception ex)
                {
                    ModelState.AddModelError("", "Error saving EP details: " + ex.Message);
                    TempData["ErrorMessage"] = "Error: " + ex.Message;
                }
            }
            
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllLabourAdvocates();
            return View(model);
        }

        [HttpGet]
        public IActionResult Details(int id)
        {
            var ep = _epRepo.GetEPById(id);
            if (ep == null) return NotFound();

            if (!User.CanAccessDivision(ep.DivisionID))
            {
                return Forbid();
            }

            var divisions = _masterRepo.GetAllDivisions();
            var userDivEntity = divisions.FirstOrDefault(d => d.DivisionID == ep.DivisionID);
            ep.DivisionName = userDivEntity?.DivisionNameEnglish ?? "Unknown";

            return View(ep);
        }

        public IActionResult Edit(int id)
        {
            var ep = _epRepo.GetEPById(id);
            if (ep == null) return NotFound();

            // Division ownership authorization guard (IDOR prevention)
            bool isCO = User.IsCentralOffice();
            int userDiv = User.GetDivisionId();
            if (!isCO && ep.DivisionID != userDiv)
            {
                return Forbid();
            }

            var divisions = _masterRepo.GetAllDivisions();
            var userDivEntity = divisions.FirstOrDefault(d => d.DivisionID == ep.DivisionID);
            ep.DivisionName = userDivEntity?.DivisionNameEnglish ?? "Unknown";
            
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllLabourAdvocates();
            return View(ep);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Edit(EPViewModel model)
        {
            var existing = _epRepo.GetEPById(model.EPID);
            if (existing == null) return NotFound();

            // Division ownership authorization guard (IDOR prevention)
            bool isCO = User.IsCentralOffice();
            int userDiv = User.GetDivisionId();
            if (!isCO && existing.DivisionID != userDiv)
            {
                return Forbid();
            }

            // Invariant: DivisionID cannot be altered via submitted model payload
            model.DivisionID = existing.DivisionID;

            // Preserve payments and fields managed in Audit/other tabs unless explicitly posted
            if (!Request.Form.Keys.Any(k => k.StartsWith("Payments[", StringComparison.OrdinalIgnoreCase)))
            {
                model.Payments = null!;
                model.AmountPaid = existing.AmountPaid;
                model.ChequeNumber = existing.ChequeNumber;
                model.ChequeDate = existing.ChequeDate;
                model.ComplianceStatus = existing.ComplianceStatus;
                model.DateOfCompliance = existing.DateOfCompliance;
            }
            if (!Request.Form.ContainsKey("RealizationDate")) model.RealizationDate = existing.RealizationDate;
            if (!Request.Form.ContainsKey("CalculationMethod")) model.CalculationMethod = existing.CalculationMethod;
            if (!Request.Form.ContainsKey("PetitionDate")) model.PetitionDate = existing.PetitionDate;
            if (!Request.Form.ContainsKey("PettyBillDate")) model.PettyBillDate = existing.PettyBillDate;
            if (!Request.Form.ContainsKey("PettyBillAmount")) model.PettyBillAmount = existing.PettyBillAmount;
            if (!Request.Form.ContainsKey("IsSentToAccounts")) model.IsSentToAccounts = existing.IsSentToAccounts;
            if (!Request.Form.ContainsKey("DateSentToAccounts")) model.DateSentToAccounts = existing.DateSentToAccounts;
            if (!Request.Form.ContainsKey("Remarks")) model.Remarks = existing.Remarks;
            if (!Request.Form.ContainsKey("CNRNumber") && string.IsNullOrEmpty(model.CNRNumber)) model.CNRNumber = existing.CNRNumber;
            if (!Request.Form.ContainsKey("EstCode") && string.IsNullOrEmpty(model.EstCode)) model.EstCode = existing.EstCode;
            if (!Request.Form.ContainsKey("CaseTypeCode") && string.IsNullOrEmpty(model.CaseTypeCode)) model.CaseTypeCode = existing.CaseTypeCode;

            if (ModelState.IsValid)
            {
                try
                {
                    bool updated = _epRepo.UpdateEP(model);
                    if (updated)
                    {
                        _ = _activityLogger.LogCaseUpdatedAsync(
                            "EP",
                            model.EPID,
                            $"EP {model.EPNumber}",
                            model.VehicleNo,
                            model.EPCourt,
                            null,
                            model,
                            $"Updated Execution Petition (EP) #{model.EPNumber} (Court: {model.EPCourt}, Stage: {model.EPStatus ?? "N/A"})");

                        TempData["SuccessMessage"] = "EP Details updated successfully!";
                        return RedirectToAction(nameof(Index));
                    }
                    else
                    {
                        ModelState.AddModelError("", "Failed to update EP details.");
                    }
                }
                catch (Exception ex)
                {
                    ModelState.AddModelError("", "Error updating EP details: " + ex.Message);
                    TempData["ErrorMessage"] = "Error: " + ex.Message;
                }
            }
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            ViewBag.Advocates = _masterRepo.GetAllLabourAdvocates();
            return View(model);
        }

        [HttpGet]
        public IActionResult GetCaseStatus(string mvcNo, int mvcYear, int mactId)
        {
            if (string.IsNullOrEmpty(mvcNo) || mvcYear == 0 || mactId == 0) return Json(null);
            
            var caseDetails = _caseRepo.GetCaseByMVCDetails(mvcNo, mvcYear, mactId);
            if (caseDetails != null)
            {
                if (!User.CanAccessDivision(caseDetails.DivisionID)) return Forbid();
                return Json(new { 
                    caseId = caseDetails.CaseID,
                    status = caseDetails.DisposalResult,
                    stage = caseDetails.CurrentStage,
                    mact = caseDetails.MACTName,
                    petitioner = caseDetails.Petitioners.FirstOrDefault()?.PetitionerName ?? "N/A",
                    isEPFiled = caseDetails.AdverseAward?.IsEPFiled ?? false,
                    divisionId = caseDetails.DivisionID,
                    divisionName = caseDetails.DivisionName,
                    vehicleNo = caseDetails.VehicleNo,
                    accidentDate = caseDetails.AccidentDate.HasValue ? caseDetails.AccidentDate.Value.ToString("yyyy-MM-dd") : null,
                    awardAmount = caseDetails.AdverseAward?.AwardAmount,
                    interestRate = caseDetails.AdverseAward?.InterestRate,
                    liabilityPercentage = caseDetails.AdverseAward?.LiabilityPercentage,
                    epNumber = caseDetails.AdverseAward?.EPNumber,
                    epCourt = caseDetails.AdverseAward?.EPCourt,
                    epStage = caseDetails.AdverseAward?.EPStage,
                    epNextHearingDate = caseDetails.AdverseAward?.EPNextHearingDate.HasValue == true ? caseDetails.AdverseAward.EPNextHearingDate.Value.ToString("yyyy-MM-dd") : null,
                    cnrNumber = caseDetails.CNRNumber,
                    estCode = caseDetails.EstCode,
                    caseTypeCode = caseDetails.CaseTypeCode
                });
            }
            return Json(null);
        }
    }
}
