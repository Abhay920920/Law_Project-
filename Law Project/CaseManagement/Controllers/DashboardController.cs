using Microsoft.AspNetCore.Mvc;
using MVCCaseManagement.Common;
using MVCCaseManagement.DAL;
using MVCCaseManagement.Utils;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;

namespace MVCCaseManagement.Controllers
{
    [Authorize]
    public class DashboardController : Controller
    {
        private readonly ICaseRepository _caseRepo;
        private readonly ILabourRepository _labourRepo;

        public DashboardController(ICaseRepository caseRepo, ILabourRepository labourRepo)
        {
            _caseRepo = caseRepo;
            _labourRepo = labourRepo;
        }
        public IActionResult Index()
        {
            var role = User.FindFirstValue(ClaimTypes.Role);
            bool isCentralOffice = User.IsCentralOffice();
            int divisionId = isCentralOffice ? 0 : User.GetDivisionId();

            ViewBag.Username = User.Identity?.Name;
            ViewBag.FullName = User.FindFirstValue("FullName");
            ViewBag.RoleName = role;
            ViewBag.DivisionName = User.FindFirstValue("DivisionName");
            ViewBag.IsCentralOffice = isCentralOffice;

            var stats = isCentralOffice
                ? _caseRepo.GetDashboardStats(0)
                : (divisionId > 0 ? _caseRepo.GetDashboardStats(divisionId) : new MVCCaseManagement.Models.DashboardStatsViewModel());

            ViewBag.TotalCases = stats.TotalCases;
            ViewBag.PendingCases = stats.PendingCases;
            ViewBag.PendingCorpCases = stats.PendingCorpCases;
            ViewBag.PendingThirdPartyCases = stats.PendingThirdPartyCases;
            ViewBag.TotalThirdPartyCases = stats.TotalThirdPartyCases;
            ViewBag.FavorCases = stats.FavorCases;
            ViewBag.AgainstCases = stats.AgainstCases;
            ViewBag.TotalDisposed = stats.FavorCases + stats.AgainstCases;
            
            ViewBag.AppealCount = stats.AppealCount;
            ViewBag.CloseCount = stats.CloseCount;
            ViewBag.PendingCompetentAuthorityCount = stats.PendingCompetentAuthorityCount;
            ViewBag.PendingDecisionCount = stats.PendingDecisionCount;

            // New stats
            ViewBag.CasesThisMonth = stats.CasesThisMonth;
            ViewBag.UpcomingHearingsCount = stats.UpcomingHearingsCount;
            ViewBag.TotalAwardAmountAgainst = stats.TotalAwardAmountAgainst;
            ViewBag.MonthlyAwardAmountAgainst = stats.MonthlyAwardAmountAgainst;
            ViewBag.SentToCOCount = stats.SentToCOCount;
            
            ViewBag.MVCCount = stats.MVCCount;
            ViewBag.LabourCount = stats.LabourCount;
            ViewBag.GratuityCount = stats.GratuityCount;

            ViewBag.SLPPendingCount = stats.SLPPendingCount;
            ViewBag.MFAPendingCount = stats.MFAPendingCount;
            ViewBag.CorpMFAPendingCount = stats.CorpMFAPendingCount;
            ViewBag.ClaimantMFAPendingCount = stats.ClaimantMFAPendingCount;
            ViewBag.NoActionTakenCount = stats.NoActionTakenCount;

            // Show today's cases by default
            DateTime today = DateTime.Today;
            ViewBag.SelectedDate = today.ToString("yyyy-MM-dd");
            ViewBag.RecentCases = isCentralOffice
                ? _caseRepo.GetCasesByHearingDate(today, 0)
                : (divisionId > 0 ? _caseRepo.GetCasesByHearingDate(today, divisionId) : new List<MVCCaseManagement.Models.RecentCaseViewModel>());

            // Notifications logic
            if (!isCentralOffice && divisionId > 0)
            {
                ViewBag.IncomingTransfers = _labourRepo.GetRecentTransfers(divisionId);
            }

            return View();
        }

        [HttpGet]
        public IActionResult GetCasesByDate(string date, string? endDate = null)
        {
            if (!DateTime.TryParse(date, out DateTime hearingDate))
            {
                return BadRequest("Invalid date format.");
            }

            DateTime? endDateParsed = null;
            if (!string.IsNullOrEmpty(endDate) && DateTime.TryParse(endDate, out DateTime endDateVal))
            {
                endDateParsed = endDateVal;
            }

            bool isCentralOffice = User.IsCentralOffice();
            int divisionId = isCentralOffice ? 0 : User.GetDivisionId();

            var cases = isCentralOffice
                ? _caseRepo.GetCasesByHearingDate(hearingDate, 0, endDateParsed)
                : (divisionId > 0 ? _caseRepo.GetCasesByHearingDate(hearingDate, divisionId, endDateParsed) : new List<MVCCaseManagement.Models.RecentCaseViewModel>());

            return PartialView("_DashboardRecentCases", cases);
        }
    }
}
