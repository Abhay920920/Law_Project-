using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Moq;
using MVCCaseManagement.Controllers;
using MVCCaseManagement.DAL;
using MVCCaseManagement.Models;
using MVCCaseManagement.Services;
using MVCCaseManagement.Services.Audit;
using MVCCaseManagement.Services.Storage;
using MVCCaseManagement.Utils;
using Xunit;

namespace MVCCaseManagement.Tests
{
    public class DataLossPreventionTests
    {
        private static ControllerContext BuildControllerContext(
            Dictionary<string, StringValues> formFields,
            string role = "CentralOffice",
            string divisionId = "0")
        {
            var httpContext = new DefaultHttpContext();
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "99"),
                new Claim(ClaimTypes.Name, "test_co"),
                new Claim(ClaimTypes.Role, role),
                new Claim("DivisionID", divisionId)
            }, "TestAuth"));
            httpContext.Request.Form = new FormCollection(formFields);
            return new ControllerContext { HttpContext = httpContext };
        }

        [Fact]
        public async Task SaveFileAsync_WhenWriteFailsMidUpload_PreservesExistingFileOnDisk()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "DlpStorageTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            Directory.CreateDirectory(Path.Combine(tempRoot, "wwwroot"));
            try
            {
                var env = new Mock<IWebHostEnvironment>();
                env.Setup(e => e.ContentRootPath).Returns(tempRoot);
                env.Setup(e => e.WebRootPath).Returns(Path.Combine(tempRoot, "wwwroot"));

                var config = new Mock<IConfiguration>();
                config.Setup(c => c["Storage:UploadsDirectory"]).Returns(Path.Combine(tempRoot, "vault"));

                var storage = new PhysicalFileStorageService(env.Object, config.Object, NullLogger<PhysicalFileStorageService>.Instance);

                // 1. Save original valid PDF
                byte[] pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\n");
                var originalFile = new FormFile(new MemoryStream(pdfBytes), 0, pdfBytes.Length, "File", "original.pdf");
                string savedRelativePath = await storage.SaveFileAsync(originalFile, "appeals");

                string vaultFilePath = storage.LocatePhysicalFile(savedRelativePath)!;
                Assert.True(File.Exists(vaultFilePath));

                // 2. Attempt replacement where header check passes but stream copy fails
                var brokenFile = new Mock<IFormFile>();
                brokenFile.Setup(f => f.FileName).Returns("replacement.pdf");
                brokenFile.Setup(f => f.Length).Returns(pdfBytes.Length);
                brokenFile.Setup(f => f.OpenReadStream()).Returns(() => new MemoryStream(pdfBytes));
                brokenFile.Setup(f => f.CopyToAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                          .ThrowsAsync(new IOException("Simulated disk full"));

                await Assert.ThrowsAsync<IOException>(() =>
                    storage.SaveFileAsync(brokenFile.Object, "appeals", savedRelativePath));

                // Old file must remain intact on disk
                Assert.True(File.Exists(vaultFilePath));
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void EPController_Edit_PreservesPaymentsAndAuditFields_WhenOmittedFromForm()
        {
            var existing = new EPViewModel
            {
                EPID = 10,
                CaseID = 42,
                DivisionID = 1,
                EPNumber = "EP/10/2025",
                EPYear = 2025,
                EPCourt = "MACT Dharwad",
                AmountPaid = 50000m,
                ChequeNumber = "CHQ-909",
                ChequeDate = new DateTime(2025, 3, 1),
                ComplianceStatus = "Partially Paid",
                DateOfCompliance = new DateTime(2025, 3, 2),
                RealizationDate = new DateTime(2025, 4, 15),
                CalculationMethod = "Simple",
                Remarks = "Verified by Audit",
                Payments = new List<EPPaymentViewModel>
                {
                    new() { PaymentID = 1, EPID = 10, Amount = 50000m, ChequeNumber = "CHQ-909" }
                }
            };

            EPViewModel? captured = null;
            var epRepo = new Mock<IEPRepository>();
            epRepo.Setup(r => r.GetEPById(10)).Returns(existing);
            epRepo.Setup(r => r.UpdateEP(It.IsAny<EPViewModel>()))
                  .Callback<EPViewModel>(m => captured = m)
                  .Returns(true);

            var controller = new EPController(
                epRepo.Object,
                new Mock<ICaseRepository>().Object,
                new Mock<IMasterRepository>().Object,
                new Mock<ICaseActivityLogger>().Object)
            {
                ControllerContext = BuildControllerContext(new Dictionary<string, StringValues>
                {
                    ["EPID"] = "10",
                    ["CaseID"] = "42",
                    ["EPStatus"] = "Notice Issued"
                }),
                TempData = new Mock<ITempDataDictionary>().Object
            };

            var submitted = new EPViewModel { EPID = 10, CaseID = 42, EPStatus = "Notice Issued" };
            controller.Edit(submitted);

            Assert.NotNull(captured);
            Assert.Null(captured!.Payments); // Skips deleting MVC_EP_PAYMENTS
            Assert.Equal(50000m, captured.AmountPaid);
            Assert.Equal("CHQ-909", captured.ChequeNumber);
            Assert.Equal("Partially Paid", captured.ComplianceStatus);
            Assert.Equal("Simple", captured.CalculationMethod);
            Assert.Equal("Verified by Audit", captured.Remarks);
        }

        [Fact]
        public void AuditController_Manage_PreservesFilingFields_WhenOmittedFromForm()
        {
            var existing = new EPViewModel
            {
                EPID = 15,
                CaseID = 88,
                DivisionID = 2,
                EPNumber = "EP/15/2025",
                EPYear = 2025,
                EPCourt = "MACT Belagavi",
                AdvocateName = "Adv. Kulkarni",
                EP_EntrustmentNo = "ENT-55",
                NextHearingDate = new DateTime(2026, 2, 20),
                Remarks = "Court note"
            };

            EPViewModel? captured = null;
            var epRepo = new Mock<IEPRepository>();
            epRepo.Setup(r => r.GetEPById(15)).Returns(existing);
            epRepo.Setup(r => r.UpdateEP(It.IsAny<EPViewModel>()))
                  .Callback<EPViewModel>(m => captured = m)
                  .Returns(true);

            var controller = new AuditController(
                epRepo.Object,
                new Mock<IMasterRepository>().Object,
                new Mock<ICaseRepository>().Object,
                new Mock<ICaseActivityLogger>().Object)
            {
                ControllerContext = BuildControllerContext(new Dictionary<string, StringValues>
                {
                    ["EPID"] = "15",
                    ["AwardAmount"] = "100000",
                    ["Payments[0].Amount"] = "25000"
                }),
                TempData = new Mock<ITempDataDictionary>().Object
            };

            var submitted = new EPViewModel
            {
                EPID = 15,
                AwardAmount = 100000m,
                Payments = new List<EPPaymentViewModel> { new() { Amount = 25000m } }
            };
            controller.Manage(submitted);

            Assert.NotNull(captured);
            Assert.Equal(88, captured!.CaseID);
            Assert.Equal("EP/15/2025", captured.EPNumber);
            Assert.Equal("MACT Belagavi", captured.EPCourt);
            Assert.Equal("Adv. Kulkarni", captured.AdvocateName);
            Assert.Equal("ENT-55", captured.EP_EntrustmentNo);
            Assert.Equal(new DateTime(2026, 2, 20), captured.NextHearingDate);
            Assert.Equal("Court note", captured.Remarks);
        }

        [Fact]
        public async Task GratuityController_Action_PreservesTab1AndSavesAppealEntrustmentAndClosureDate()
        {
            var existing = new GratuityViewModel
            {
                CaseID = 21,
                PGANumber = "PGA/21/2024",
                DivisionCode = 1,
                IsFeasibilityReceived = true,
                FeasibilityReceiptDate = new DateTime(2025, 1, 10),
                ActionTaken = "Appeal",
                ApprovalOutwardNo = "OUT-12",
                InitialActionPath1 = "/uploads/init1.pdf"
            };

            GratuityCase? captured = null;
            var repo = new Mock<IGratuityRepository>();
            repo.Setup(r => r.GetCaseById(21)).ReturnsAsync(existing);
            repo.Setup(r => r.UpdateCase(It.IsAny<GratuityCase>()))
                .Callback<GratuityCase>(m => captured = m)
                .ReturnsAsync(true);

            var env = new Mock<IWebHostEnvironment>();
            env.Setup(e => e.WebRootPath).Returns(Path.GetTempPath());

            var controller = new GratuityController(
                repo.Object,
                new Mock<IMasterRepository>().Object,
                new Mock<ICaseRepository>().Object,
                env.Object,
                new Mock<ICaseActivityLogger>().Object,
                NullLogger<GratuityController>.Instance)
            {
                ControllerContext = BuildControllerContext(new Dictionary<string, StringValues>
                {
                    ["CaseID"] = "21",
                    ["AppealEntrustmentNo"] = "HC-ENT-77",
                    ["AppealEntrustmentDate"] = "2026-01-05",
                    ["ClosureDate"] = "2026-03-10"
                }),
                TempData = new Mock<ITempDataDictionary>().Object
            };

            var submitted = new GratuityViewModel
            {
                CaseID = 21,
                IsFeasibilityReceived = false, // omitted in form when Tab 1 hidden
                ActionTaken = null,
                AppealEntrustmentNo = "HC-ENT-77",
                AppealEntrustmentDate = new DateTime(2026, 1, 5),
                ClosureDate = new DateTime(2026, 3, 10)
            };

            await controller.Action(submitted);

            Assert.NotNull(captured);
            Assert.True(captured!.IsFeasibilityReceived);
            Assert.Equal("Appeal", captured.ActionTaken);
            Assert.Equal("OUT-12", captured.ApprovalOutwardNo);
            Assert.Equal("HC-ENT-77", captured.AppealEntrustmentNo);
            Assert.Equal(new DateTime(2026, 1, 5), captured.AppealEntrustmentDate);
            Assert.Equal(new DateTime(2026, 3, 10), captured.ClosureDate);
        }

        [Fact]
        public async Task HomeController_UpdateOtherCourtsCase_PreservesOmittedFields()
        {
            var existing = new OtherCourtsCase
            {
                CaseID = 33,
                DivisionID = 3,
                CaseType = "CONSUMER",
                LitigantType = "Claimant",
                IsPendingForFiling = true,
                InterimOrder = "Stay Granted",
                ClaimAmount = 75000m,
                AppealNumber = "APP-555",
                CaseStatus = "Pending"
            };

            OtherCourtsCase? captured = null;
            var otherRepo = new Mock<IOtherCourtsRepository>();
            otherRepo.Setup(r => r.GetCaseById(33)).Returns(existing);
            otherRepo.Setup(r => r.UpdateCase(It.IsAny<OtherCourtsCase>()))
                     .Callback<OtherCourtsCase>(m => captured = m)
                     .Returns(true);

            var controller = new HomeController(
                new Mock<ICaseRepository>().Object,
                otherRepo.Object,
                new Mock<IMasterRepository>().Object,
                new Mock<IWebHostEnvironment>().Object)
            {
                ControllerContext = BuildControllerContext(new Dictionary<string, StringValues>
                {
                    ["CaseID"] = "33",
                    ["CaseStatus"] = "Disposed"
                }),
                TempData = new Mock<ITempDataDictionary>().Object
            };

            var submitted = new OtherCourtsCase { CaseID = 33, CaseStatus = "Disposed" };
            await controller.UpdateOtherCourtsCase(submitted);

            Assert.NotNull(captured);
            Assert.Equal("Disposed", captured!.CaseStatus);
            Assert.True(captured.IsPendingForFiling);
            Assert.Equal("Stay Granted", captured.InterimOrder);
            Assert.Equal(75000m, captured.ClaimAmount);
            Assert.Equal("APP-555", captured.AppealNumber);
        }

        private static string FindCaseManagementRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "Law Project", "CaseManagement");
                if (Directory.Exists(candidate)) return candidate;
                string direct = Path.Combine(dir.FullName, "CaseManagement");
                if (Directory.Exists(direct)) return direct;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate CaseManagement project directory.");
        }

        [Fact]
        public void CategoryA_MigrationRunner_ContainsTransferRemarksAndSchemaParityMigrations()
        {
            string root = FindCaseManagementRoot();
            string migText = File.ReadAllText(Path.Combine(root, "DAL", "DatabaseMigrationRunner.cs"));

            Assert.Contains("20261217_v1_2_9_MVC_CASES_TransferRemarks", migText);
            Assert.Contains("20261217_v1_3_0_CategoryA_Schema_Parity", migText);

            int v130Idx = migText.IndexOf("20261217_v1_3_0_CategoryA_Schema_Parity", StringComparison.Ordinal);
            string v130Block = migText.Substring(v130Idx);

            Assert.Contains("FavorJudgmentPath", v130Block);
            Assert.Contains("OrderPdfUrl", v130Block);
            Assert.Contains("ExternalUrl", v130Block);
            Assert.Contains("CASE_HEARINGS_HISTORY", v130Block);
            Assert.Contains("GRA_INTEREST_PAYMENTS", v130Block);
            Assert.Contains("ECOURTS_TRACKED_CASES", v130Block);
            Assert.Contains("RemarkUpdatedDate", v130Block);
            Assert.Contains("CauseListItemNo", v130Block);

            // SQL Server 2012 Express compatibility guard
            Assert.DoesNotContain("DROP TABLE IF EXISTS", v130Block, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("STRING_AGG(", v130Block, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("OPENJSON(", v130Block, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void CategoryA_MasterSqlAndRepositories_AlignWithRuntimeQueries()
        {
            string root = FindCaseManagementRoot();
            string masterSql = File.ReadAllText(Path.Combine(root, "SQL", "00_Master_Full_Database_Schema_And_Seed.sql"));
            string eCourtsCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "ECourtsController.cs"));
            string caseRepo = File.ReadAllText(Path.Combine(root, "DAL", "CaseRepository.cs"));
            string labourRepo = File.ReadAllText(Path.Combine(root, "DAL", "LabourRepository.cs"));
            string eCourtsRepo = File.ReadAllText(Path.Combine(root, "DAL", "ECourtsRepository.cs"));

            // Master SQL table definitions match runtime queries
            Assert.Contains("[OrderPdfUrl] NVARCHAR(500)", masterSql);
            Assert.Contains("[FetchedDate] DATETIME", masterSql);
            Assert.Contains("[LastHearingDate] DATE", masterSql);
            Assert.Contains("[CauseListNo] NVARCHAR(100)", masterSql);
            Assert.Contains("[CauseListItemNo] NVARCHAR(100)", masterSql);
            Assert.Contains("[RemarkUpdatedBy] NVARCHAR(150)", masterSql);
            Assert.Contains("[RawJson] NVARCHAR(MAX)", masterSql);

            // C# queries fixed
            Assert.DoesNotContain("SELECT CaseID, CaseNo FROM admin_Law.LABOUR_CASES", eCourtsCtrl);
            Assert.Contains("SELECT CaseID, CaseNumber FROM admin_Law.LABOUR_CASES", eCourtsCtrl);
            Assert.DoesNotContain("UPDATE MVC_CASE_APPEALS", caseRepo);
            Assert.Contains("COALESCE(OrderPdfUrl, ExternalUrl) AS OrderPdfUrl", caseRepo);
            Assert.Contains("COALESCE(OrderPdfUrl, ExternalUrl) AS OrderPdfUrl", labourRepo);
            Assert.Contains("COL_LENGTH('DAILY_CAUSELISTS', 'ListID')", eCourtsRepo);
            Assert.Contains("COL_LENGTH('CAUSELIST_ITEMS', 'ListID')", eCourtsRepo);
        }

        [Fact]
        public async Task CaseController_Edit_PreservesOmittedFields_StatusId_Codes_DivisionId_And_TpEvidence()
        {
            var existing = new MVCCaseViewModel
            {
                CaseID = 77,
                DivisionID = 4,
                MVCNo = "120",
                MVCYear = 2024,
                MACTID = 3,
                StatusID = 2,
                VehicleNo = "KA-25-F-1234",
                CaseType = "Disposed",
                ClaimType = "Injury",
                PetitionFiledFor = "SECTION 166",
                AdvocateName = "Adv. Deshpande",
                EntrustmentNo = "ENT-77",
                EntrustmentDate = new DateTime(2024, 1, 10),
                AccidentDate = new DateTime(2023, 12, 1),
                CNRNumber = "KABG010012342024",
                EstCode = "KABG01",
                CaseTypeCode = "83",
                ThirdPartyFlag = true,
                DisposalStatus = "Disposed",
                DisposalResult = "Against",
                InterimOrderFilePath = "/uploads/cases/interim.pdf",
                AdverseAward = new AdverseAwardViewModel
                {
                    TreatedDocFlag = true,
                    EPCourt = "Prl. MACT Belagavi",
                    EPNextHearingDate = new DateTime(2026, 5, 1),
                    AsPerECourts = "Pending",
                    TR18UploadPath = "/uploads/cases/tr18.pdf",
                    DoubleClaimFlag = true,
                    DoubleClaimDetails = "MVC 121/2024"
                },
                RespondentEvidence = new List<RespondentEvidenceViewModel>
                {
                    new() { Name = "Witness A", Remark = "Examined" }
                }
            };

            MVCCaseViewModel? captured = null;
            var caseRepo = new Mock<ICaseRepository>();
            caseRepo.Setup(r => r.GetCaseById(77)).Returns(existing);
            caseRepo.Setup(r => r.UpdateCase(It.IsAny<MVCCaseViewModel>()))
                    .Callback<MVCCaseViewModel>(m => captured = m)
                    .Returns(true);

            var masterRepo = new Mock<IMasterRepository>();
            masterRepo.Setup(m => m.GetAllMACTs()).Returns(new List<MACT> { new() { MACTID = 3, MACTCode = "KABG01", MACTName = "MACT Belagavi" } });

            var controller = new CaseController(
                masterRepo.Object,
                caseRepo.Object,
                new Mock<ICasePaymentRepository>().Object,
                new Mock<IAppealRepository>().Object,
                new Mock<IWebHostEnvironment>().Object,
                new Mock<ITR18Service>().Object,
                new Mock<IECourtsNapixService>().Object,
                new Mock<IECourtsRepository>().Object,
                new Mock<ICaseNotingRepository>().Object,
                new Mock<IPettyBillRepository>().Object,
                new Mock<ICaseActivityLogger>().Object,
                NullLogger<CaseController>.Instance)
            {
                ControllerContext = BuildControllerContext(new Dictionary<string, StringValues>
                {
                    ["CaseID"] = "77",
                    ["DivisionID"] = "9", // attempt to alter DivisionID must be ignored
                    ["MVCNo"] = "120",
                    ["MVCYear"] = "2024",
                    ["VehicleNo"] = "KA-25-F-1234",
                    ["CaseType"] = "Disposed",
                    ["ClaimType"] = "Injury",
                    ["AdvocateName"] = "Adv. Deshpande",
                    ["EntrustmentNo"] = "ENT-77",
                    ["EntrustmentDate"] = "2024-01-10",
                    ["AccidentDate"] = "2023-12-01",
                    ["CurrentStage"] = "Arguments",
                    ["EstCode"] = "",       // unpopulated cascade dropdown
                    ["CaseTypeCode"] = ""   // unpopulated cascade dropdown
                }, role: "Division", divisionId: "4"),
                TempData = new Mock<ITempDataDictionary>().Object
            };

            var submitted = new MVCCaseViewModel
            {
                CaseID = 77,
                DivisionID = 9,
                MVCNo = "120",
                MVCYear = 2024,
                VehicleNo = "KA-25-F-1234",
                CaseType = "Disposed",
                ClaimType = "Injury",
                AdvocateName = "Adv. Deshpande",
                EntrustmentNo = "ENT-77",
                EntrustmentDate = new DateTime(2024, 1, 10),
                AccidentDate = new DateTime(2023, 12, 1),
                CurrentStage = "Arguments",
                CNRNumber = null, // omitted legacy/TP case
                PetitionFiledFor = null, // omitted on TP case
                EstCode = "",
                CaseTypeCode = ""
            };

            var result = await controller.Edit(submitted);

            Assert.IsType<RedirectToActionResult>(result);
            Assert.NotNull(captured);
            Assert.Equal(4, captured!.DivisionID); // DivisionID locked
            Assert.Equal(2, captured.StatusID); // StatusID preserved
            Assert.Equal("KABG01", captured.EstCode); // EstCode preserved
            Assert.Equal("83", captured.CaseTypeCode); // CaseTypeCode preserved
            Assert.Equal("Arguments", captured.CurrentStage); // Posted update applied
            Assert.Equal("/uploads/cases/interim.pdf", captured.InterimOrderFilePath);
            Assert.True(captured.AdverseAward.TreatedDocFlag);
            Assert.Equal("Prl. MACT Belagavi", captured.AdverseAward.EPCourt);
            Assert.Equal(new DateTime(2026, 5, 1), captured.AdverseAward.EPNextHearingDate);
            Assert.Equal("Pending", captured.AdverseAward.AsPerECourts);
            Assert.Equal("/uploads/cases/tr18.pdf", captured.AdverseAward.TR18UploadPath);
            Assert.True(captured.AdverseAward.DoubleClaimFlag);
            Assert.Equal("MVC 121/2024", captured.AdverseAward.DoubleClaimDetails);
            Assert.Empty(captured.RespondentEvidence); // Unposted TP evidence cleared in DTO so UpdateCase skips deleting DB TP_* rows
            Assert.Equal(99, captured.ModifiedBy);
        }

        [Fact]
        public void CaseEdit_And_Repository_DataIntegrityGuards()
        {
            string root = FindCaseManagementRoot();
            string caseRepo = File.ReadAllText(Path.Combine(root, "DAL", "CaseRepository.cs"));
            string editView = File.ReadAllText(Path.Combine(root, "Views", "Case", "Edit.cshtml"));
            string createView = File.ReadAllText(Path.Combine(root, "Views", "Case", "Create.cshtml"));

            // CaseRepository guards
            Assert.Contains("else if (pwType == \"Doctor\")", caseRepo);
            Assert.Contains("IF EXISTS (SELECT 1 FROM MVC_CASE_ADVERSE_DETAILS WITH (UPDLOCK, HOLDLOCK) WHERE CaseID = @CaseID)", caseRepo);
            Assert.DoesNotContain("DELETE FROM MVC_CASE_ADVERSE_DETAILS WHERE CaseID = @CaseID", caseRepo);
            Assert.Contains("(Linked Parent Case)", caseRepo);
            Assert.Contains("ModifiedBy = @ModifiedBy", caseRepo);
            Assert.Contains("UpdatedAt = GETDATE()", caseRepo);

            // Edit.cshtml guards
            Assert.DoesNotContain("/Master/GetAdvocatesByDivision", editView);
            Assert.Contains("/Case/GetAdvocates", editView);
            Assert.Contains("asp-validation-summary=\"All\"", editView);
            Assert.Contains("asp-for=\"StatusID\"", editView);
            Assert.Contains("asp-for=\"AdverseAward.TreatedDocFlag\"", editView);
            Assert.Contains("asp-for=\"AdverseAward.HasRWEvidence\"", editView);
            Assert.Contains("reindexAllCollections", editView);
            Assert.Contains("preserveSavedOnLoad", editView);

            // Create.cshtml guards
            Assert.Contains("asp-validation-summary=\"All\"", createView);
            Assert.Contains("reindexCreateCollections", createView);
        }

        [Fact]
        public async Task CaseController_Edit_ReturnsViewWithError_OnConcurrencyConflict_AndSkipsTrackedCase()
        {
            var existing = new MVCCaseViewModel
            {
                CaseID = 88,
                DivisionID = 2,
                MVCNo = "500",
                MVCYear = 2025,
                VehicleNo = "KA-25-F-5555",
                CaseType = "Pending",
                ClaimType = "Injury",
                PetitionFiledFor = "SECTION 166",
                AdvocateName = "Adv. Rao",
                EntrustmentNo = "ENT-88",
                EntrustmentDate = new DateTime(2025, 2, 1),
                AccidentDate = new DateTime(2025, 1, 1),
                CNRNumber = "KADW010012342025",
                ModifiedDate = new DateTime(2025, 6, 1, 10, 0, 0)
            };

            var caseRepo = new Mock<ICaseRepository>();
            caseRepo.Setup(r => r.GetCaseById(88)).Returns(existing);
            caseRepo.Setup(r => r.UpdateCase(It.IsAny<MVCCaseViewModel>()))
                    .Throws(new System.Data.DBConcurrencyException("This case was updated by another user or e-Courts sync while you were editing. Please reload the page and try again."));

            var ecourtsRepo = new Mock<IECourtsRepository>();
            var masterRepo = new Mock<IMasterRepository>();
            masterRepo.Setup(m => m.GetAllMACTs()).Returns(new List<MACT>());
            masterRepo.Setup(m => m.GetAllDivisions()).Returns(new List<Division>());
            masterRepo.Setup(m => m.GetAllAdvocates()).Returns(new List<Advocate>());

            var tempData = new Mock<ITempDataDictionary>();
            string? capturedError = null;
            tempData.SetupSet(t => t["ErrorMessage"] = It.IsAny<object>())
                    .Callback<string, object>((_, v) => capturedError = v?.ToString());

            var controller = new CaseController(
                masterRepo.Object,
                caseRepo.Object,
                new Mock<ICasePaymentRepository>().Object,
                new Mock<IAppealRepository>().Object,
                new Mock<IWebHostEnvironment>().Object,
                new Mock<ITR18Service>().Object,
                new Mock<IECourtsNapixService>().Object,
                ecourtsRepo.Object,
                new Mock<ICaseNotingRepository>().Object,
                new Mock<IPettyBillRepository>().Object,
                new Mock<ICaseActivityLogger>().Object,
                NullLogger<CaseController>.Instance)
            {
                ControllerContext = BuildControllerContext(new Dictionary<string, StringValues>
                {
                    ["CaseID"] = "88",
                    ["OriginalModifiedDateToken"] = "2025-06-01T09:00:00.0000000",
                    ["CurrentStage"] = "Evidence"
                }, role: "Division", divisionId: "2"),
                TempData = tempData.Object
            };

            var submitted = new MVCCaseViewModel
            {
                CaseID = 88,
                MVCNo = "500",
                MVCYear = 2025,
                VehicleNo = "KA-25-F-5555",
                CaseType = "Pending",
                ClaimType = "Injury",
                PetitionFiledFor = "SECTION 166",
                AdvocateName = "Adv. Rao",
                EntrustmentNo = "ENT-88",
                EntrustmentDate = new DateTime(2025, 2, 1),
                AccidentDate = new DateTime(2025, 1, 1),
                CNRNumber = "KADW010012342025",
                OriginalModifiedDateToken = "2025-06-01T09:00:00.0000000"
            };

            var result = await controller.Edit(submitted);

            Assert.IsType<ViewResult>(result);
            Assert.NotNull(capturedError);
            Assert.Contains("updated by another user", capturedError, StringComparison.OrdinalIgnoreCase);
            ecourtsRepo.Verify(e => e.SaveTrackedCaseAsync(It.IsAny<MVCCaseManagement.DAL.TrackedCaseModel>()), Times.Never);
            caseRepo.Verify(r => r.GetCaseById(88), Times.Once); // Single DB read
        }

        [Fact]
        public async Task CaseController_Create_SkipsTrackedCase_WhenSaveCaseThrows()
        {
            var caseRepo = new Mock<ICaseRepository>();
            caseRepo.Setup(r => r.SaveCase(It.IsAny<MVCCaseViewModel>()))
                    .Throws(new InvalidOperationException("Duplicate CNR"));

            var ecourtsRepo = new Mock<IECourtsRepository>();
            var masterRepo = new Mock<IMasterRepository>();
            masterRepo.Setup(m => m.GetAllMACTs()).Returns(new List<MACT>());
            masterRepo.Setup(m => m.GetAllDivisions()).Returns(new List<Division>());
            masterRepo.Setup(m => m.GetAllAdvocates()).Returns(new List<Advocate>());

            var controller = new CaseController(
                masterRepo.Object,
                caseRepo.Object,
                new Mock<ICasePaymentRepository>().Object,
                new Mock<IAppealRepository>().Object,
                new Mock<IWebHostEnvironment>().Object,
                new Mock<ITR18Service>().Object,
                new Mock<IECourtsNapixService>().Object,
                ecourtsRepo.Object,
                new Mock<ICaseNotingRepository>().Object,
                new Mock<IPettyBillRepository>().Object,
                new Mock<ICaseActivityLogger>().Object,
                NullLogger<CaseController>.Instance)
            {
                ControllerContext = BuildControllerContext(new Dictionary<string, StringValues>(), role: "Division", divisionId: "2"),
                TempData = new Mock<ITempDataDictionary>().Object
            };

            var model = new MVCCaseViewModel
            {
                DivisionID = 2,
                MVCNo = "500",
                MVCYear = 2025,
                VehicleNo = "KA-25-F-5555",
                CaseType = "Pending",
                ClaimType = "Injury",
                PetitionFiledFor = "SECTION 166",
                AdvocateName = "Adv. Rao",
                EntrustmentNo = "ENT-88",
                EntrustmentDate = new DateTime(2025, 2, 1),
                AccidentDate = new DateTime(2025, 1, 1),
                CNRNumber = "KADW010012342025"
            };

            var result = await controller.Create(model);

            Assert.IsType<ViewResult>(result);
            ecourtsRepo.Verify(e => e.SaveTrackedCaseAsync(It.IsAny<MVCCaseManagement.DAL.TrackedCaseModel>()), Times.Never);
        }

        [Fact]
        public void CaseRepository_ACID_And_ViewModel_LengthGuards()
        {
            string root = FindCaseManagementRoot();
            string caseRepo = File.ReadAllText(Path.Combine(root, "DAL", "CaseRepository.cs"));
            string viewModel = File.ReadAllText(Path.Combine(root, "Models", "MVCCaseViewModel.cs"));
            string editView = File.ReadAllText(Path.Combine(root, "Views", "Case", "Edit.cshtml"));

            // Isolation & duplicate protection
            Assert.Contains("WITH (UPDLOCK, HOLDLOCK)", caseRepo);
            Assert.Contains("AND CaseID <> @CaseID", caseRepo);
            Assert.Contains("int rowsAffected = cmd.ExecuteNonQuery();", caseRepo);
            Assert.Contains("DBConcurrencyException", caseRepo);
            Assert.Contains("try { trans.Rollback(); } catch { }", caseRepo);

            // Shared parameter binding (no SaveCase/UpdateCase drift)
            Assert.Contains("private static void BindAdverseDetailsParameters(", caseRepo);
            Assert.Contains("BindAdverseDetailsParameters(advCmd, caseId, model, adverseAward);", caseRepo);
            Assert.Contains("BindAdverseDetailsParameters(advCmd, model.CaseID, model, adverseAward);", caseRepo);

            // Concurrency token wired in Edit view
            Assert.Contains("name=\"OriginalModifiedDateToken\"", editView);

            // ViewModel length alignment with SQL Server columns
            Assert.Contains("[StringLength(50)]\r\n        public string? DriverPunishmentStatus", viewModel);
            Assert.Contains("[StringLength(50)]\r\n        public string? ForwardingStatus", viewModel);

            // Final pass: SQL DATETIME precision, NULL sentinel, null-safe @CaseType, excluded token
            string caseCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "CaseController.cs"));
            Assert.Contains("SqlDbType.DateTime", caseRepo);
            Assert.Contains("string.Equals(model.OriginalModifiedDateToken, \"NULL\"", caseRepo);
            Assert.Contains("? Model.ModifiedDate.Value.ToString(\"O\") : \"NULL\"", editView);
            Assert.Contains("(object?)model.CaseType ?? \"Pending\"", caseRepo);
            Assert.Contains("nameof(MVCCaseViewModel.OriginalModifiedDateToken)", caseCtrl);
        }

        [Fact]
        public void DashboardCountConsistency_And_SecurityGuards()
        {
            string root = FindCaseManagementRoot();
            string caseRepo = File.ReadAllText(Path.Combine(root, "DAL", "CaseRepository.cs"));
            string dashCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "DashboardController.cs"));
            string dashView = File.ReadAllText(Path.Combine(root, "Views", "Dashboard", "Index.cshtml"));
            string dashRecent = File.ReadAllText(Path.Combine(root, "Views", "Dashboard", "_DashboardRecentCases.cshtml"));

            // No sticky READ UNCOMMITTED on pooled connections
            Assert.DoesNotContain("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED", caseRepo);

            // Unified DISTINCT counts & PendingCorp filter
            Assert.Contains("status == \"PendingCorp\"", caseRepo);
            Assert.Contains("OR c.DisposalResult = ''", caseRepo);
            Assert.Contains("SELECT COUNT(DISTINCT mc.CaseID)", caseRepo);
            Assert.Contains("DATEADD(day, 15, CAST(GETDATE() AS DATE))", caseRepo);
            Assert.DoesNotContain("a.FinalComplianceDate <= DATEADD(day, 7, CAST(GETDATE() AS DATE))", caseRepo);

            // Fail-closed tenant checks in DashboardController
            Assert.Contains("User.IsCentralOffice()", dashCtrl);
            Assert.Contains("User.GetDivisionId()", dashCtrl);
            Assert.Contains("ViewBag.IsCentralOffice = isCentralOffice;", dashCtrl);

            // View fixes: icon, link, XSS, unused CDN, local date
            Assert.DoesNotContain("bi-paperplane-fill", dashView);
            Assert.Contains("bi-send-fill", dashView);
            Assert.Contains("/Case/Index?status=PendingCorp", dashView);
            Assert.DoesNotContain("chart.js", dashView);
            Assert.Contains("JsonSerializer.Serialize(displayName)", dashView);
            Assert.Contains("toLocalIsoDate", dashView);
            Assert.Contains("else if (caseItem.DisposalResult == \"Against\")", dashRecent);
        }

        [Fact]
        public void MvcAllForms_Acid_Idor_And_ViewIntegrityGuards()
        {
            string root = FindCaseManagementRoot();
            string accountCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "AccountController.cs"));
            string programCs = File.ReadAllText(Path.Combine(root, "Program.cs"));
            string dcFilter = File.ReadAllText(Path.Combine(root, "Common", "DivisionControllerReadOnlyFilter.cs"));
            string caseCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "CaseController.cs"));
            string caseRepo = File.ReadAllText(Path.Combine(root, "DAL", "CaseRepository.cs"));
            string appealCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "AppealController.cs"));
            string appealRepo = File.ReadAllText(Path.Combine(root, "DAL", "AppealRepository.cs"));
            string appealManage = File.ReadAllText(Path.Combine(root, "Views", "Appeal", "Manage.cshtml"));
            string auditCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "AuditController.cs"));
            string epCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "EPController.cs"));
            string reportCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "ReportController.cs"));
            string pbRepo = File.ReadAllText(Path.Combine(root, "DAL", "PettyBillRepository.cs"));
            string printBill = File.ReadAllText(Path.Combine(root, "Views", "Report", "PrintBill.cshtml"));
            string masterCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "MasterController.cs"));
            string masterRepo = File.ReadAllText(Path.Combine(root, "DAL", "MasterRepository.cs"));

            // Wave 1: Auth, policies, DC filter
            Assert.Contains("isUserAdmin ? \"0\" : \"-1\"", accountCtrl);
            Assert.Contains("[HttpPost]", accountCtrl);
            Assert.Contains("context.User.IsCentralOffice()", programCs);
            Assert.Contains("SLPRegistration", dcFilter);
            Assert.Contains("IsReadOnly", dcFilter);

            // Wave 2: Case IDOR, CSRF, mapping & ACID
            Assert.DoesNotContain("_caseRepo.GetCaseByMvcDetails(divisionId, mvcNo, mvcYear, mactId) ?? _caseRepo.GetCaseByMVCDetails", caseCtrl);
            Assert.Contains("model.FavorJudgmentPath =", caseRepo);
            Assert.Contains("model.TransferRemarks =", caseRepo);
            Assert.Contains("ClaimantMFARemarks =", caseRepo);
            Assert.Contains("MVC_REMIND_BACK_CASES WITH (UPDLOCK, HOLDLOCK)", caseRepo);
            Assert.Contains("AND DivisionID <> @ToDivisionID", caseRepo);

            // Wave 3: Appeal IDOR, mass-assignment, ACID & MD panel
            Assert.Contains("IF EXISTS (SELECT 1 FROM APPEAL_DETAILS WITH (UPDLOCK, HOLDLOCK) WHERE CaseID = @CaseID)", appealRepo);
            Assert.Contains("ClaimantMFANextHearingDate = ISNULL(@ClaimantMFANextHearingDate", appealRepo);
            Assert.Contains("asp-for=\"ActionTaken_MD\"", appealManage);
            Assert.Contains("asp-for=\"Opinion_MD\"", appealManage);
            Assert.Contains("if (!User.CanAccessDivision(linkedCase.DivisionID))", appealCtrl);

            // Wave 4: Audit & EP tenant isolation + Details route
            Assert.Contains("User.CanAccessDivision(model.DivisionID)", auditCtrl);
            Assert.Contains("public IActionResult Details(int id)", epCtrl);

            // Wave 5: Report/PettyBill IDOR & cancelled payments
            Assert.Contains("IsCancelled IS NULL OR p.IsCancelled = 0", pbRepo);
            Assert.Contains("!p.IsCancelled", printBill);
            Assert.Contains("Cannot link bill to another division's case.", reportCtrl);

            // Wave 6: Master DeleteCase Admin guard & child deletes
            Assert.Contains("[Authorize(Roles = \"Admin\")]", masterCtrl);
            Assert.Contains("DELETE FROM MVC_EP_PAYMENTS", masterRepo);
            Assert.Contains("DELETE FROM PETTY_BILL_PAYMENTS", masterRepo);
        }

        [Fact]
        public void FinalHardeningWave_Concurrency_PostCommit_And_CrossModuleTenantGuards()
        {
            string root = FindCaseManagementRoot();
            string accountCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "AccountController.cs"));
            string caseCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "CaseController.cs"));
            string caseRepo = File.ReadAllText(Path.Combine(root, "DAL", "CaseRepository.cs"));
            string homeCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "HomeController.cs"));
            string gratuityCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "GratuityController.cs"));
            string labourCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "LabourController.cs"));
            string labourEpCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "LabourEPController.cs"));
            string uploadsCtrl = File.ReadAllText(Path.Combine(root, "Controllers", "UploadsController.cs"));

            // Task 1: Strict OriginalModifiedDateToken enforcement (no silent bypass)
            Assert.Contains("Missing or invalid concurrency token.", caseRepo);
            Assert.DoesNotContain("bool checkConcurrency = false;", caseRepo);

            // Post-commit file protection & HasAdverseWorkflowSection exact value check
            Assert.Contains("newUploadedFiles.Clear();", caseCtrl);
            Assert.Contains("form[\"HasAdverseWorkflowSection\"].ToString(), \"true\"", caseCtrl);
            Assert.Contains("nameof(MVCCaseViewModel.TransferRemarks)", caseCtrl);
            Assert.Contains("if (caseId <= 0 && !User.IsCentralOffice()) return NotFound();", caseCtrl);

            // Task 5: Account null DivisionName & normalized lockout key
            Assert.Contains("Unassigned Division", accountCtrl);
            Assert.Contains(".Trim().ToLowerInvariant()", accountCtrl);

            // Task 2: Labour & LabourEP tenant checks
            Assert.Contains("if (!User.CanAccessDivision(targetCase.DivisionID))", labourCtrl);
            Assert.Contains("if (!User.CanAccessDivision(existingCase.DivisionID))", labourCtrl);
            Assert.Contains("if (!User.CanAccessDivision(linkedCase.DivisionID))", labourEpCtrl);
            Assert.Contains("if (!User.CanAccessDivision(singleCase.DivisionID)) return Forbid();", labourEpCtrl);

            // Task 3: Gratuity DivisionCode hijack, ClaimantAppeals & omitted collections
            Assert.Contains("if (isCO) existing.DivisionCode = model.DivisionCode;", gratuityCtrl);
            Assert.Contains("if (!User.CanAccessDivision(gratuityCase.DivisionCode ?? -1))", gratuityCtrl);
            Assert.Contains("form.Keys", gratuityCtrl.Replace("Request.Form.Keys", "form.Keys"));
            Assert.Contains("int divisionId = User.IsCentralOffice() ? 0 : User.GetDivisionId();", gratuityCtrl);

            // Task 4 & 8: Uploads fail-closed & Other Courts upload validation + IDOR
            Assert.Contains("attachedCaseDivId <= 0 || !User.CanAccessDivision(attachedCaseDivId)", uploadsCtrl);
            Assert.Contains("Unsupported file type.", homeCtrl);
            Assert.Contains("if (!User.CanAccessDivision(existingCase.DivisionID)) return Forbid();", homeCtrl);
        }
    }
}
