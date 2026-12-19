using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MVCCaseManagement.DAL;
using MVCCaseManagement.Models;
using Microsoft.AspNetCore.Authorization;
using MVCCaseManagement.Common; // For PasswordHelper
using MVCCaseManagement.Services;
using MVCCaseManagement.Services.Audit;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MVCCaseManagement.Controllers
{
    [Authorize(Policy = "MasterDataAccess")]
    public class MasterController : Controller
    {
        private readonly IMasterRepository _masterRepo;
        private readonly IUserRepository _userRepo;
        private readonly ICaseActivityLogger _activityLogger;
        private readonly IOrganizationSettingsService? _orgSettingsService;
        private readonly IWebHostEnvironment? _env;

        public MasterController(
            IMasterRepository masterRepo,
            IUserRepository userRepo,
            ICaseActivityLogger activityLogger,
            IOrganizationSettingsService? orgSettingsService = null,
            IWebHostEnvironment? env = null)
        {
            _masterRepo = masterRepo;
            _userRepo = userRepo;
            _activityLogger = activityLogger;
            _orgSettingsService = orgSettingsService;
            _env = env;
        }

        public IActionResult Index()
        {
            return View();
        }

        // --- USER ACTIONS ---
        public IActionResult Users()
        {
            var users = _userRepo.GetAllUsers();
            return View(users);
        }

        [HttpGet]
        public IActionResult UserCreate()
        {
            PopulateDropdowns();
            return View("UserForm", new UserFormViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult UserCreate(UserFormViewModel model)
        {
            if (string.IsNullOrEmpty(model.Password))
            {
                ModelState.AddModelError("Password", "Password is required for new users.");
            }
            else if (model.Password.Length < 8)
            {
                ModelState.AddModelError("Password", "Password must be at least 8 characters long.");
            }

            // Check username uniqueness
            if (_userRepo.GetUserByUsername(model.Username) != null)
            {
                ModelState.AddModelError("Username", "Username is already taken.");
            }

            if (ModelState.IsValid)
            {
                var userEntity = new MVCCaseManagement.Models.User
                {
                    Username = model.Username,
                    PasswordHash = PasswordHelper.HashPassword(model.Password!),
                    FullName = model.FullName,
                    Email = model.Email,
                    Mobile = model.Mobile,
                    RoleID = model.RoleID,
                    DivisionID = model.DivisionID,
                    IsActive = model.IsActive
                };
                _userRepo.AddUser(userEntity);

                _ = _activityLogger.LogSubEntityActionAsync(
                    "MASTER",
                    userEntity.UserID,
                    userEntity.Username,
                    "USER_CREATED",
                    $"Created system user '{userEntity.Username}' ({userEntity.FullName}) with Role ID {userEntity.RoleID}, Division ID {userEntity.DivisionID}",
                    new { userEntity.Username, userEntity.FullName, userEntity.Email, userEntity.RoleID, userEntity.DivisionID });

                return RedirectToAction("Users");
            }
            PopulateDropdowns();
            return View("UserForm", model);
        }

        [HttpGet]
        public IActionResult UserEdit(int id)
        {
            var userEntity = _userRepo.GetUserById(id);
            if (userEntity == null) return NotFound();

            var model = new UserFormViewModel
            {
                UserID = userEntity.UserID,
                Username = userEntity.Username,
                FullName = userEntity.FullName,
                Email = userEntity.Email,
                Mobile = userEntity.Mobile,
                RoleID = userEntity.RoleID,
                DivisionID = userEntity.DivisionID,
                IsActive = userEntity.IsActive
            };
            PopulateDropdowns();
            return View("UserForm", model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult UserEdit(UserFormViewModel model)
        {
            if (!string.IsNullOrEmpty(model.Password) && model.Password.Length < 8)
            {
                ModelState.AddModelError("Password", "Password must be at least 8 characters.");
            }
            if (int.TryParse(User.FindFirst("UserID")?.Value, out int currentUid) && currentUid == model.UserID && !model.IsActive)
            {
                ModelState.AddModelError("IsActive", "You cannot deactivate your own account.");
            }
            if (ModelState.IsValid)
            {
                var userEntity = new MVCCaseManagement.Models.User
                {
                    UserID = model.UserID,
                    FullName = model.FullName,
                    Email = model.Email,
                    Mobile = model.Mobile,
                    RoleID = model.RoleID,
                    DivisionID = model.DivisionID,
                    IsActive = model.IsActive,
                    PasswordHash = !string.IsNullOrEmpty(model.Password) ? PasswordHelper.HashPassword(model.Password!) : string.Empty
                };

                _userRepo.UpdateUser(userEntity);

                _ = _activityLogger.LogSubEntityActionAsync(
                    "MASTER",
                    userEntity.UserID,
                    model.Username ?? $"User #{userEntity.UserID}",
                    "USER_UPDATED",
                    $"Updated system user '{model.Username}' ({userEntity.FullName}), Active: {userEntity.IsActive}, Role: {userEntity.RoleID}, Div: {userEntity.DivisionID}",
                    new { userEntity.UserID, model.Username, userEntity.FullName, userEntity.RoleID, userEntity.DivisionID, userEntity.IsActive });

                return RedirectToAction("Users");
            }
            PopulateDropdowns();
            return View("UserForm", model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult UserDelete(int id)
        {
            _userRepo.DeactivateUser(id);

            _ = _activityLogger.LogSubEntityActionAsync(
                "MASTER",
                id,
                $"User #{id}",
                "USER_DEACTIVATED",
                $"Deactivated system user #{id}",
                new { UserID = id });

            return RedirectToAction("Users");
        }

        private void PopulateDropdowns()
        {
            ViewBag.Roles = _masterRepo.GetAllRoles();
            ViewBag.Divisions = _masterRepo.GetAllDivisions();
        }

        // --- ADVOCATE ACTIONS ---
        public IActionResult Advocates()
        {
            var advocates = _masterRepo.GetAllAdvocates();
            return View(advocates);
        }

        [HttpGet]
        public IActionResult AdvocateCreate()
        {
            return View("AdvocateForm", new Advocate());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult AdvocateCreate(Advocate advocate)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.AddAdvocate(advocate);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", advocate.AdvocateID, advocate.AdvocateName ?? "Advocate", "CREATED", $"Created Advocate '{advocate.AdvocateName}'", advocate);
                return RedirectToAction("Advocates");
            }
            return View("AdvocateForm", advocate);
        }

        [HttpGet]
        public IActionResult AdvocateEdit(int id)
        {
            var advocate = _masterRepo.GetAdvocateById(id);
            if (advocate == null) return NotFound();
            return View("AdvocateForm", advocate);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult AdvocateEdit(Advocate advocate)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.UpdateAdvocate(advocate);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", advocate.AdvocateID, advocate.AdvocateName ?? "Advocate", "UPDATED", $"Updated Advocate '{advocate.AdvocateName}'", advocate);
                return RedirectToAction("Advocates");
            }
            return View("AdvocateForm", advocate);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult AdvocateDelete(int id)
        {
            _masterRepo.DeleteAdvocate(id);
            _ = _activityLogger.LogSubEntityActionAsync("MASTER", id, $"Advocate #{id}", "DELETED", $"Deleted Advocate #{id}");
            return RedirectToAction("Advocates");
        }

        // --- MACT ACTIONS ---
        public IActionResult MACTs()
        {
            var macts = _masterRepo.GetAllMACTs();
            return View(macts);
        }

        [HttpGet]
        public IActionResult MACTCreate()
        {
            return View("MACTForm", new MACT());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult MACTCreate(MACT mact)
        {
            // MACTCode is generated in repo if empty
            ModelState.Remove("MACTCode"); 

            if (ModelState.IsValid)
            {
                _masterRepo.AddMACT(mact);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", mact.MACTID, mact.MACTName ?? "MACT", "CREATED", $"Created MACT '{mact.MACTName}'", mact);
                return RedirectToAction("MACTs");
            }
            return View("MACTForm", mact);
        }

        [HttpGet]
        public IActionResult MACTEdit(int id)
        {
            var mact = _masterRepo.GetMACTById(id);
            if (mact == null) return NotFound();
            return View("MACTForm", mact);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult MACTEdit(MACT mact)
        {
            ModelState.Remove("MACTCode");
            if (ModelState.IsValid)
            {
                _masterRepo.UpdateMACT(mact);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", mact.MACTID, mact.MACTName ?? "MACT", "UPDATED", $"Updated MACT '{mact.MACTName}'", mact);
                return RedirectToAction("MACTs");
            }
            return View("MACTForm", mact);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult MACTDelete(int id)
        {
            _masterRepo.DeleteMACT(id);
            _ = _activityLogger.LogSubEntityActionAsync("MASTER", id, $"MACT #{id}", "DELETED", $"Deleted MACT #{id}");
            return RedirectToAction("MACTs");
        }

        // --- HIGH COURT ADVOCATE ACTIONS ---
        public IActionResult HighCourtAdvocates()
        {
            var advocates = _masterRepo.GetHighCourtAdvocates();
            return View(advocates);
        }

        [HttpGet]
        public IActionResult HighCourtAdvocateCreate()
        {
            return View("HighCourtAdvocateForm", new HighCourtAdvocate());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult HighCourtAdvocateCreate(HighCourtAdvocate advocate)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.AddHighCourtAdvocate(advocate);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", advocate.AdvocateID, advocate.AdvocateName ?? "HC Advocate", "CREATED", $"Created High Court Advocate '{advocate.AdvocateName}'", advocate);
                return RedirectToAction("HighCourtAdvocates");
            }
            return View("HighCourtAdvocateForm", advocate);
        }

        [HttpGet]
        public IActionResult HighCourtAdvocateEdit(int id)
        {
            var advocate = _masterRepo.GetHighCourtAdvocateById(id);
            if (advocate == null) return NotFound();
            return View("HighCourtAdvocateForm", advocate);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult HighCourtAdvocateEdit(HighCourtAdvocate advocate)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.UpdateHighCourtAdvocate(advocate);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", advocate.AdvocateID, advocate.AdvocateName ?? "HC Advocate", "UPDATED", $"Updated High Court Advocate '{advocate.AdvocateName}'", advocate);
                return RedirectToAction("HighCourtAdvocates");
            }
            return View("HighCourtAdvocateForm", advocate);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult HighCourtAdvocateDelete(int id)
        {
            _masterRepo.DeleteHighCourtAdvocate(id);
            _ = _activityLogger.LogSubEntityActionAsync("MASTER", id, $"HC Advocate #{id}", "DELETED", $"Deleted High Court Advocate #{id}");
            return RedirectToAction("HighCourtAdvocates");
        }

        // --- GRATUITY COURT ACTIONS ---
        public IActionResult GratuityCourts()
        {
            var courts = _masterRepo.GetAllGratuityCourts();
            return View(courts);
        }

        [HttpGet]
        public IActionResult GratuityCourtCreate()
        {
            return View("GratuityCourtForm", new GratuityCourt());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult GratuityCourtCreate(GratuityCourt court)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.AddGratuityCourt(court);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", court.CourtID, court.CourtName ?? "Gratuity Court", "CREATED", $"Created Gratuity Court '{court.CourtName}'", court);
                return RedirectToAction("GratuityCourts");
            }
            return View("GratuityCourtForm", court);
        }

        [HttpGet]
        public IActionResult GratuityCourtEdit(int id)
        {
            var court = _masterRepo.GetGratuityCourtById(id);
            if (court == null) return NotFound();
            return View("GratuityCourtForm", court);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult GratuityCourtEdit(GratuityCourt court)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.UpdateGratuityCourt(court);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", court.CourtID, court.CourtName ?? "Gratuity Court", "UPDATED", $"Updated Gratuity Court '{court.CourtName}'", court);
                return RedirectToAction("GratuityCourts");
            }
            return View("GratuityCourtForm", court);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult GratuityCourtDelete(int id)
        {
            _masterRepo.DeleteGratuityCourt(id);
            _ = _activityLogger.LogSubEntityActionAsync("MASTER", id, $"Gratuity Court #{id}", "DELETED", $"Deleted Gratuity Court #{id}");
            return RedirectToAction("GratuityCourts");
        }

        // --- GRATUITY ADVOCATE ACTIONS ---
        public IActionResult GratuityAdvocates()
        {
            var advocates = _masterRepo.GetAllGratuityAdvocates();
            return View(advocates);
        }

        [HttpGet]
        public IActionResult GratuityAdvocateCreate()
        {
            return View("GratuityAdvocateForm", new GratuityAdvocate());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult GratuityAdvocateCreate(GratuityAdvocate advocate)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.AddGratuityAdvocate(advocate);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", advocate.AdvocateID, advocate.AdvocateName ?? "Gratuity Advocate", "CREATED", $"Created Gratuity Advocate '{advocate.AdvocateName}'", advocate);
                return RedirectToAction("GratuityAdvocates");
            }
            return View("GratuityAdvocateForm", advocate);
        }

        [HttpGet]
        public IActionResult GratuityAdvocateEdit(int id)
        {
            var advocate = _masterRepo.GetGratuityAdvocateById(id);
            if (advocate == null) return NotFound();
            return View("GratuityAdvocateForm", advocate);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult GratuityAdvocateEdit(GratuityAdvocate advocate)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.UpdateGratuityAdvocate(advocate);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", advocate.AdvocateID, advocate.AdvocateName ?? "Gratuity Advocate", "UPDATED", $"Updated Gratuity Advocate '{advocate.AdvocateName}'", advocate);
                return RedirectToAction("GratuityAdvocates");
            }
            return View("GratuityAdvocateForm", advocate);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult GratuityAdvocateDelete(int id)
        {
            _masterRepo.DeleteGratuityAdvocate(id);
            _ = _activityLogger.LogSubEntityActionAsync("MASTER", id, $"Gratuity Advocate #{id}", "DELETED", $"Deleted Gratuity Advocate #{id}");
            return RedirectToAction("GratuityAdvocates");
        }
        // --- LABOUR COURT ACTIONS ---
        public IActionResult LabourCourts()
        {
            var courts = _masterRepo.GetAllLabourCourts();
            return View(courts);
        }

        [HttpGet]
        public IActionResult LabourCourtCreate()
        {
            return View("LabourCourtForm", new LabourCourt());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult LabourCourtCreate(LabourCourt court)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.AddLabourCourt(court);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", court.CourtID, court.CourtName ?? "Labour Court", "CREATED", $"Created Labour Court '{court.CourtName}'", court);
                return RedirectToAction("LabourCourts");
            }
            return View("LabourCourtForm", court);
        }

        [HttpGet]
        public IActionResult LabourCourtEdit(int id)
        {
            var court = _masterRepo.GetLabourCourtById(id);
            if (court == null) return NotFound();
            return View("LabourCourtForm", court);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult LabourCourtEdit(LabourCourt court)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.UpdateLabourCourt(court);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", court.CourtID, court.CourtName ?? "Labour Court", "UPDATED", $"Updated Labour Court '{court.CourtName}'", court);
                return RedirectToAction("LabourCourts");
            }
            return View("LabourCourtForm", court);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult LabourCourtDelete(int id)
        {
            _masterRepo.DeleteLabourCourt(id);
            _ = _activityLogger.LogSubEntityActionAsync("MASTER", id, $"Labour Court #{id}", "DELETED", $"Deleted Labour Court #{id}");
            return RedirectToAction("LabourCourts");
        }

        // --- LABOUR ADVOCATE ACTIONS ---
        public IActionResult LabourAdvocates()
        {
            var advocates = _masterRepo.GetAllLabourAdvocates();
            return View(advocates);
        }

        [HttpGet]
        public IActionResult LabourAdvocateCreate()
        {
            return View("LabourAdvocateForm", new LabourAdvocate());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult LabourAdvocateCreate(LabourAdvocate advocate)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.AddLabourAdvocate(advocate);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", advocate.AdvocateID, advocate.AdvocateName ?? "Labour Advocate", "CREATED", $"Created Labour Advocate '{advocate.AdvocateName}'", advocate);
                return RedirectToAction("LabourAdvocates");
            }
            return View("LabourAdvocateForm", advocate);
        }

        [HttpGet]
        public IActionResult LabourAdvocateEdit(int id)
        {
            var advocate = _masterRepo.GetLabourAdvocateById(id);
            if (advocate == null) return NotFound();
            return View("LabourAdvocateForm", advocate);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult LabourAdvocateEdit(LabourAdvocate advocate)
        {
            if (ModelState.IsValid)
            {
                _masterRepo.UpdateLabourAdvocate(advocate);
                _ = _activityLogger.LogSubEntityActionAsync("MASTER", advocate.AdvocateID, advocate.AdvocateName ?? "Labour Advocate", "UPDATED", $"Updated Labour Advocate '{advocate.AdvocateName}'", advocate);
                return RedirectToAction("LabourAdvocates");
            }
            return View("LabourAdvocateForm", advocate);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult LabourAdvocateDelete(int id)
        {
            _masterRepo.DeleteLabourAdvocate(id);
            _ = _activityLogger.LogSubEntityActionAsync("MASTER", id, $"Labour Advocate #{id}", "DELETED", $"Deleted Labour Advocate #{id}");
            return RedirectToAction("LabourAdvocates");
        }

        // --- GLOBAL CASE DELETION ---
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public IActionResult DeleteCase()
        {
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public IActionResult DeleteCaseConfirm(string module, string caseNumber, int caseYear, int mactId, string courtName)
        {
            if (string.IsNullOrEmpty(caseNumber))
            {
                TempData["ErrorMessage"] = "Please provide a Case Number.";
                return RedirectToAction("DeleteCase");
            }

            try
            {
                int deletedCount = 0;
                string trimmedNo = caseNumber.Trim();

                if (module == "MVC")
                {
                    if (caseYear <= 0) 
                    {
                        TempData["ErrorMessage"] = "Case Year is required for MVC cases.";
                        return RedirectToAction("DeleteCase");
                    }
                    deletedCount = _masterRepo.DeleteMVCRecord(trimmedNo, caseYear, mactId);
                }
                else if (module == "Labour")
                {
                    if (caseYear <= 0)
                    {
                        TempData["ErrorMessage"] = "Case Year is required for Labour cases.";
                        return RedirectToAction("DeleteCase");
                    }
                    deletedCount = _masterRepo.DeleteLabourRecord(trimmedNo, caseYear, courtName);
                }
                else if (module == "Gratuity")
                {
                    if (caseYear <= 0)
                    {
                        TempData["ErrorMessage"] = "Case Year is required for Gratuity cases.";
                        return RedirectToAction("DeleteCase");
                    }
                    deletedCount = _masterRepo.DeleteGratuityRecord(trimmedNo, caseYear, courtName);
                }
                else // Global / All
                {
                    if (caseYear <= 0)
                    {
                        TempData["ErrorMessage"] = "Case Year is required for Global search.";
                        return RedirectToAction("DeleteCase");
                    }
                    deletedCount = _masterRepo.DeleteCaseByNumberAndYear(trimmedNo, caseYear);
                }
                
                if (deletedCount > 0)
                {
                    _ = _activityLogger.LogCaseDeletedAsync(
                        module?.ToUpper() ?? "CASE",
                        0,
                        trimmedNo,
                        null,
                        $"Admin Global Deletion: Deleted {deletedCount} record(s) for {module} Case #{trimmedNo}/{caseYear} (Court: {courtName})");

                    TempData["SuccessMessage"] = $"Successfully deleted {deletedCount} record(s) matching your criteria.";
                }
                else
                {
                    TempData["WarningMessage"] = "No cases found matching the provided details.";
                }
            }
            catch (Exception ex)
            {
                TempData["ErrorMessage"] = "Error deleting case: " + ex.Message;
            }

            return RedirectToAction("DeleteCase");
        }

        // --- ORGANIZATION BRANDING SETTINGS ---
        [HttpGet]
        public async Task<IActionResult> OrganizationSettings()
        {
            var settings = _orgSettingsService != null 
                ? await _orgSettingsService.GetSettingsAsync()
                : new OrganizationSettings();
            return View(settings);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateOrganizationSettings(OrganizationSettings model, IFormFile? logoFile, IFormFile? faviconFile)
        {
            if (string.IsNullOrWhiteSpace(model.OrganizationNameEnglish))
            {
                ModelState.AddModelError("OrganizationNameEnglish", "English Organization Name is required.");
            }
            if (string.IsNullOrWhiteSpace(model.OrganizationNameKannada))
            {
                ModelState.AddModelError("OrganizationNameKannada", "Kannada Organization Name is required.");
            }
            if (string.IsNullOrWhiteSpace(model.OrganizationShortName))
            {
                ModelState.AddModelError("OrganizationShortName", "Short Name / Acronym is required.");
            }

            // Never trust client-posted LogoPath/FaviconPath strings; preserve server-stored paths unless a valid file is uploaded.
            var existingSettings = _orgSettingsService != null
                ? (await _orgSettingsService.GetSettingsAsync()) ?? new OrganizationSettings()
                : new OrganizationSettings();
            model.Id = existingSettings.Id > 0 ? existingSettings.Id : 1;
            model.LogoPath = existingSettings.LogoPath;
            model.FaviconPath = existingSettings.FaviconPath;

            // Handle logo upload
            if (logoFile != null && logoFile.Length > 0)
            {
                var (isValid, errorMsg, savedPath) = await ProcessUploadedAsset(logoFile, "logo", 2 * 1024 * 1024);
                if (!isValid)
                {
                    ModelState.AddModelError("LogoPath", errorMsg!);
                }
                else
                {
                    model.LogoPath = savedPath;
                }
            }

            // Handle favicon upload
            if (faviconFile != null && faviconFile.Length > 0)
            {
                var (isValid, errorMsg, savedPath) = await ProcessUploadedAsset(faviconFile, "favicon", 512 * 1024);
                if (!isValid)
                {
                    ModelState.AddModelError("FaviconPath", errorMsg!);
                }
                else
                {
                    model.FaviconPath = savedPath;
                }
            }

            if (!ModelState.IsValid)
            {
                return View("OrganizationSettings", model);
            }

            try
            {
                string updatedBy = User?.Identity?.Name ?? "ADMIN";
                if (_orgSettingsService != null)
                {
                    await _orgSettingsService.UpdateSettingsAsync(model, updatedBy);
                }

                _ = _activityLogger.LogSubEntityActionAsync(
                    "MASTER",
                    model.Id,
                    model.OrganizationShortName,
                    "BRANDING_UPDATED",
                    $"Updated Organization Branding settings by {updatedBy}",
                    new
                    {
                        model.OrganizationNameEnglish,
                        model.OrganizationNameKannada,
                        model.OrganizationShortName,
                        model.LogoPath,
                        model.FaviconPath,
                        model.Address,
                        model.ContactEmail,
                        model.ContactPhone
                    });

                if (TempData != null)
                {
                    TempData["SuccessMessage"] = "Organization branding settings updated successfully!";
                }
            }
            catch (Exception)
            {
                if (TempData != null)
                {
                    TempData["ErrorMessage"] = "Failed to update branding settings. Please verify your inputs and try again.";
                }
            }

            return RedirectToAction("OrganizationSettings");
        }

        private async Task<(bool isValid, string? error, string? savedPath)> ProcessUploadedAsset(IFormFile file, string prefix, long maxSizeBytes)
        {
            if (file.Length > maxSizeBytes)
            {
                return (false, $"File size exceeds maximum allowed ({maxSizeBytes / 1024} KB).", null);
            }

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            var allowedExtensions = new[] { ".png", ".jpg", ".jpeg", ".ico", ".webp" };
            if (!allowedExtensions.Contains(ext))
            {
                return (false, "Invalid file format. Allowed formats: PNG, JPG, JPEG, ICO, WEBP.", null);
            }

            // Magic byte verification
            byte[] header = new byte[12];
            int bytesRead;
            using (var stream = file.OpenReadStream())
            {
                int bytesToRead = (int)Math.Min((long)header.Length, stream.Length);
                if (bytesToRead < 4) return (false, "File is too small to be a valid image.", null);
                bytesRead = await stream.ReadAsync(header, 0, bytesToRead);
                if (bytesRead < 4) return (false, "File is too small to be a valid image.", null);
            }

            bool signatureMatch = false;
            if (ext == ".png" && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
                signatureMatch = true;
            else if ((ext == ".jpg" || ext == ".jpeg") && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
                signatureMatch = true;
            else if (ext == ".webp" && bytesRead >= 12 &&
                     header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46 &&
                     header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50)
                signatureMatch = true;
            else if (ext == ".ico" && header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x01 && header[3] == 0x00)
                signatureMatch = true;

            if (!signatureMatch)
            {
                return (false, "File content does not match its claimed image format extension (magic byte verification failed).", null);
            }

            if (_env == null || string.IsNullOrEmpty(_env.WebRootPath))
            {
                return (false, "Server web root environment is not accessible.", null);
            }

            string brandingDir = Path.Combine(_env.WebRootPath, "images", "branding");
            if (!Directory.Exists(brandingDir))
            {
                Directory.CreateDirectory(brandingDir);
            }

            string safeFileName = $"{prefix}_{Guid.NewGuid():N}{ext}";
            string physicalPath = Path.Combine(brandingDir, safeFileName);

            using (var targetStream = new FileStream(physicalPath, FileMode.Create))
            {
                await file.CopyToAsync(targetStream);
            }

            string webPath = $"/images/branding/{safeFileName}";
            return (true, null, webPath);
        }
    }
}
