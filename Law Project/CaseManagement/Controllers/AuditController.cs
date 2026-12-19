using System;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MVCCaseManagement.DAL;
using MVCCaseManagement.Models;
using MVCCaseManagement.Services.Audit;
using MVCCaseManagement.Utils;

namespace MVCCaseManagement.Controllers
{
    [Authorize]
    public class AuditController : Controller
    {
        private readonly IEPRepository _epRepo;
        private readonly IMasterRepository _masterRepo;
        private readonly ICaseRepository _caseRepo;
        private readonly ICaseActivityLogger _activityLogger;

        public AuditController(IEPRepository epRepo, IMasterRepository masterRepo, ICaseRepository caseRepo, ICaseActivityLogger activityLogger)
        {
            _epRepo = epRepo;
            _masterRepo = masterRepo;
            _caseRepo = caseRepo;
            _activityLogger = activityLogger;
        }

        public IActionResult Index()
        {
            int divisionId = User.IsCentralOffice() ? 0 : User.GetDivisionId();
            var eps = _epRepo.GetAllEPs(divisionId);
            return View(eps);
        }

        [HttpGet]
        public IActionResult Create()
        {
            int divisionId = User.IsCentralOffice() ? 0 : User.GetDivisionId();
            var divisions = _masterRepo.GetAllDivisions();
            var div = divisions.FirstOrDefault(d => d.DivisionID == divisionId);

            var model = new EPViewModel
            {
                DivisionID = divisionId,
                DivisionName = div?.DivisionNameEnglish ?? "Unknown"
            };

            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Create(EPViewModel model)
        {
            if (!User.IsCentralOffice())
            {
                model.DivisionID = User.GetDivisionId();
            }
            if (model.CaseID > 0)
            {
                var linkedCase = _caseRepo.GetCaseById(model.CaseID);
                if (linkedCase == null)
                {
                    ModelState.AddModelError("CaseID", "Linked MVC case not found.");
                }
                else if (!User.CanAccessDivision(linkedCase.DivisionID))
                {
                    return Forbid();
                }
                else if (model.DivisionID <= 0)
                {
                    model.DivisionID = linkedCase.DivisionID;
                }
            }

            // Sanitize and normalize payments
            if (model.Payments != null)
            {
                model.Payments = model.Payments.Where(p => p.Amount > 0).ToList();
                foreach (var p in model.Payments)
                {
                    if (p.PaymentDate == default)
                        p.PaymentDate = p.ChequeDate ?? DateTime.Today;
                    if (string.IsNullOrWhiteSpace(p.ChequeNumber))
                        p.ChequeNumber = null;
                    if (string.IsNullOrWhiteSpace(p.Remarks))
                        p.Remarks = null;
                }
            }

            if (string.IsNullOrWhiteSpace(model.EPNumber))
            {
                model.EPNumber = $"EP/{model.ArisingFromMVCNo}/{model.ArisingFromMVCYear ?? DateTime.Today.Year}";
            }

            ModelState.Remove("EPNumber");
            ModelState.Remove("DivisionName");
            if (model.CaseID <= 0)
            {
                ModelState.Remove("CaseID");
            }

            if (ModelState.IsValid)
            {
                int epId = _epRepo.SaveEP(model);
                if (epId > 0)
                {
                    _ = _activityLogger.LogCaseCreatedAsync(
                        "AUDIT",
                        epId,
                        $"Audit EP {model.EPNumber}",
                        model.VehicleNo,
                        model.EPCourt,
                        model,
                        $"Created Audit Calculation Entry #{model.EPNumber} (Arising from MVC: {model.ArisingFromMVCNo}/{model.ArisingFromMVCYear}, Court: {model.EPCourt}, Payments count: {model.Payments?.Count ?? 0})");

                    TempData["SuccessMessage"] = "Audit entry and payment records created successfully.";
                    return RedirectToAction(nameof(Index));
                }
                ModelState.AddModelError("", "Error creating audit entry.");
            }

            // Repopulate dropdowns on error
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            var divisions = _masterRepo.GetAllDivisions();
            var div = divisions.FirstOrDefault(d => d.DivisionID == model.DivisionID);
            model.DivisionName = div?.DivisionNameEnglish ?? "Unknown";

            return View(model);
        }

        [HttpGet]
        public IActionResult Manage(int id)
        {
            var model = _epRepo.GetEPById(id);
            if (model == null) return NotFound();
            if (!User.CanAccessDivision(model.DivisionID)) return Forbid();

            // Populate Division Name for display
            var divisions = _masterRepo.GetAllDivisions();
            var div = divisions.FirstOrDefault(d => d.DivisionID == model.DivisionID);
            model.DivisionName = div?.DivisionNameEnglish ?? "Unknown";

            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Manage(EPViewModel model)
        {
            // Sanitize and normalize payments
            if (model.Payments != null)
            {
                model.Payments = model.Payments.Where(p => p.Amount > 0).ToList();
                foreach (var p in model.Payments)
                {
                    if (p.PaymentDate == default)
                        p.PaymentDate = p.ChequeDate ?? DateTime.Today;
                    if (string.IsNullOrWhiteSpace(p.ChequeNumber))
                        p.ChequeNumber = null;
                    if (string.IsNullOrWhiteSpace(p.Remarks))
                        p.Remarks = null;
                }
            }

            var existing = _epRepo.GetEPById(model.EPID);
            if (existing == null) return NotFound();
            if (!User.CanAccessDivision(existing.DivisionID)) return Forbid();
            if (existing != null)
            {
                if (string.IsNullOrWhiteSpace(model.EPNumber))
                    model.EPNumber = existing.EPNumber ?? $"EP/{model.ArisingFromMVCNo}/{model.ArisingFromMVCYear ?? DateTime.Today.Year}";

                // Preserve EP filing / court metadata omitted from Audit/Manage form
                if (model.CaseID <= 0) model.CaseID = existing.CaseID;
                model.DivisionID = existing.DivisionID;
                if (!Request.Form.ContainsKey("EPYear")) model.EPYear = existing.EPYear;
                if (!Request.Form.ContainsKey("EPCourt")) model.EPCourt = existing.EPCourt;
                if (!Request.Form.ContainsKey("ArisingFromMVCNo")) model.ArisingFromMVCNo = existing.ArisingFromMVCNo;
                if (!Request.Form.ContainsKey("ArisingFromMVCYear")) model.ArisingFromMVCYear = existing.ArisingFromMVCYear;
                if (!Request.Form.ContainsKey("ArisingFromMACT")) model.ArisingFromMACT = existing.ArisingFromMACT;
                if (!Request.Form.ContainsKey("OriginalMVCStatus")) model.OriginalMVCStatus = existing.OriginalMVCStatus;
                if (!Request.Form.ContainsKey("EPStatus")) model.EPStatus = existing.EPStatus;
                if (!Request.Form.ContainsKey("NextHearingDate")) model.NextHearingDate = existing.NextHearingDate;
                if (!Request.Form.ContainsKey("AsPerECourts")) model.AsPerECourts = existing.AsPerECourts;
                if (!Request.Form.ContainsKey("AdvocateID")) model.AdvocateID = existing.AdvocateID;
                if (!Request.Form.ContainsKey("AdvocateName")) model.AdvocateName = existing.AdvocateName;
                if (!Request.Form.ContainsKey("EP_EntrustmentNo")) model.EP_EntrustmentNo = existing.EP_EntrustmentNo;
                if (!Request.Form.ContainsKey("EP_EntrustmentDate")) model.EP_EntrustmentDate = existing.EP_EntrustmentDate;
                if (!Request.Form.ContainsKey("CaseOutcome")) model.CaseOutcome = existing.CaseOutcome;
                if (!Request.Form.ContainsKey("DisposalDate")) model.DisposalDate = existing.DisposalDate;
                if (!Request.Form.ContainsKey("ClosureDate")) model.ClosureDate = existing.ClosureDate;
                if (!Request.Form.ContainsKey("DisposalRemarks")) model.DisposalRemarks = existing.DisposalRemarks;
                if (!Request.Form.ContainsKey("CNRNumber")) model.CNRNumber = existing.CNRNumber;
                if (!Request.Form.ContainsKey("EstCode")) model.EstCode = existing.EstCode;
                if (!Request.Form.ContainsKey("CaseTypeCode")) model.CaseTypeCode = existing.CaseTypeCode;
                if (!Request.Form.ContainsKey("VehicleNo")) model.VehicleNo = existing.VehicleNo;
                if (!Request.Form.ContainsKey("AccidentDate")) model.AccidentDate = existing.AccidentDate;
                if (!Request.Form.ContainsKey("PettyBillDate")) model.PettyBillDate = existing.PettyBillDate;
                if (!Request.Form.ContainsKey("PettyBillAmount")) model.PettyBillAmount = existing.PettyBillAmount;
                if (!Request.Form.ContainsKey("IsSentToAccounts")) model.IsSentToAccounts = existing.IsSentToAccounts;
                if (!Request.Form.ContainsKey("DateSentToAccounts")) model.DateSentToAccounts = existing.DateSentToAccounts;
                if (!Request.Form.ContainsKey("Remarks")) model.Remarks = existing.Remarks;
            }
            else if (string.IsNullOrWhiteSpace(model.EPNumber))
            {
                model.EPNumber = $"EP/{model.ArisingFromMVCNo}/{model.ArisingFromMVCYear ?? DateTime.Today.Year}";
            }

            ModelState.Remove("EPNumber");
            ModelState.Remove("DivisionName");
            if (model.CaseID <= 0)
            {
                ModelState.Remove("CaseID");
            }

            if (ModelState.IsValid)
            {
                bool success = _epRepo.UpdateEP(model);
                if (success)
                {
                    _ = _activityLogger.LogCaseUpdatedAsync(
                        "AUDIT",
                        model.EPID,
                        $"Audit EP {model.EPNumber}",
                        model.VehicleNo,
                        model.EPCourt,
                        null,
                        model,
                        $"Updated Audit Calculation & Payments #{model.EPNumber} (Court: {model.EPCourt}, Stage: {model.EPStatus ?? "N/A"}, Payments count: {model.Payments?.Count ?? 0})");

                    TempData["SuccessMessage"] = "Audit entry and payment records updated successfully.";
                    return RedirectToAction(nameof(Manage), new { id = model.EPID });
                }
                ModelState.AddModelError("", "Error updating audit entry.");
            }

            // Repopulate dropdowns
            ViewBag.MACTs = _masterRepo.GetAllMACTs();
            var divisions = _masterRepo.GetAllDivisions();
            var div = divisions.FirstOrDefault(d => d.DivisionID == model.DivisionID);
            model.DivisionName = div?.DivisionNameEnglish ?? "Unknown";

            return View(model);
        }

        [HttpGet]
        public IActionResult FindCaseDetails(string mvcNo, string vehicleNo, DateTime accidentDate)
        {
            var caseDetails = _caseRepo.GetCaseByAuditCriteria(mvcNo, vehicleNo, accidentDate);
            if (caseDetails == null) return NotFound();
            if (!User.CanAccessDivision(caseDetails.DivisionID)) return Forbid();

            return Json(new {
                caseID = caseDetails.CaseID,
                mvcYear = caseDetails.MVCYear,
                mactName = caseDetails.MACTName,
                divisionID = caseDetails.DivisionID,
                petitionerName = caseDetails.Petitioners.FirstOrDefault()?.PetitionerName ?? "",
                awardAmount = caseDetails.AdverseAward?.AwardAmount,
                interestRate = caseDetails.AdverseAward?.InterestRate,
                liabilityPercentage = caseDetails.AdverseAward?.LiabilityPercentage,
                petitionDate = caseDetails.AdverseAward?.ClaimPetitionDate?.ToString("yyyy-MM-dd")
            });
        }
    }
}
