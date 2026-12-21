using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MVCCaseManagement.Models;
using MVCCaseManagement.Models.Audit;
using MVCCaseManagement.Services.Audit;
using Xunit;

namespace MVCCaseManagement.Tests
{
    public class CaseActivityLoggerDiffTests
    {
        private static CaseActivityLogger CreateLogger()
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:MVCCaseDB"] = "Server=localhost;Database=Dummy;Integrated Security=True;"
                })
                .Build();
            return new CaseActivityLogger(config, new HttpContextAccessor(), NullLogger<CaseActivityLogger>.Instance);
        }

        private static List<FieldChangeDiff> InvokeDiff(object oldObj, object newObj)
        {
            var logger = CreateLogger();
            var method = typeof(CaseActivityLogger).GetMethod("ComputeFieldDifferences", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);
            return (List<FieldChangeDiff>)method!.Invoke(logger, new object?[] { oldObj, newObj, "" })!;
        }

        [Fact]
        public void ConcurrencyTokens_AreIgnored_InDiff()
        {
            var oldCase = new MVCCaseViewModel
            {
                CaseID = 171,
                MVCNo = "769",
                MVCYear = 2022,
                OriginalModifiedDateToken = null,
                OriginalRowVersionToken = null,
                RowVersion = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }
            };
            var newCase = new MVCCaseViewModel
            {
                CaseID = 171,
                MVCNo = "769",
                MVCYear = 2022,
                OriginalModifiedDateToken = "2026-12-19T13:18:59.7300000",
                OriginalRowVersionToken = "AQIDBAUGBwg=",
                RowVersion = new byte[] { 9, 2, 3, 4, 5, 6, 7, 8 }
            };

            var diffs = InvokeDiff(oldCase, newCase);
            Assert.Empty(diffs);
        }

        [Fact]
        public void AdverseAward_ScalarChanges_AreLogged()
        {
            var oldCase = new MVCCaseViewModel
            {
                CaseID = 171,
                AdverseAward = new AdverseAwardViewModel
                {
                    AwardAmount = 100000m,
                    InterestRate = 6m,
                    AdvocateOpinion = "No appeal",
                    EPNumber = ""
                }
            };
            var newCase = new MVCCaseViewModel
            {
                CaseID = 171,
                AdverseAward = new AdverseAwardViewModel
                {
                    AwardAmount = 250000m,
                    InterestRate = 9m,
                    AdvocateOpinion = "File MFA",
                    EPNumber = "EP 12/2026"
                }
            };

            var diffs = InvokeDiff(oldCase, newCase);
            Assert.Contains(diffs, d => d.FieldName == "AdverseAward.AwardAmount");
            Assert.Contains(diffs, d => d.FieldName == "AdverseAward.InterestRate");
            Assert.Contains(diffs, d => d.FieldName == "AdverseAward.AdvocateOpinion");
            Assert.Contains(diffs, d => d.FieldName == "AdverseAward.EPNumber");
        }

        [Fact]
        public void ChildCollections_Changes_AreLogged()
        {
            var oldCase = new MVCCaseViewModel
            {
                CaseID = 171,
                Petitioners = new List<PetitionerViewModel>
                {
                    new() { PetitionerName = "A" }
                },
                AdverseAward = new AdverseAwardViewModel
                {
                    Doctors = new List<DoctorEvidenceViewModel>(),
                    EnclosedDocuments = new List<EnclosedDocument>(),
                    CustomCompensationHeads = new List<CustomCompensationHead>()
                }
            };
            var newCase = new MVCCaseViewModel
            {
                CaseID = 171,
                Petitioners = new List<PetitionerViewModel>
                {
                    new() { PetitionerName = "A" },
                    new() { PetitionerName = "B" }
                },
                AdverseAward = new AdverseAwardViewModel
                {
                    Doctors = new List<DoctorEvidenceViewModel> { new() { DoctorName = "Dr. X", IsTreated = true } },
                    EnclosedDocuments = new List<EnclosedDocument> { new() { DocName = "Judgment", PageCount = 12 } },
                    CustomCompensationHeads = new List<CustomCompensationHead> { new() { HeadName = "Loss", Amount = 50000m } }
                }
            };

            var diffs = InvokeDiff(oldCase, newCase);
            Assert.Contains(diffs, d => d.FieldName == "Petitioners" && d.OldValue == "1 item(s)" && d.NewValue == "2 item(s)");
            Assert.Contains(diffs, d => d.FieldName == "AdverseAward.Doctors" && d.OldValue == "0 item(s)" && d.NewValue == "1 item(s)");
            Assert.Contains(diffs, d => d.FieldName == "AdverseAward.EnclosedDocuments");
            Assert.Contains(diffs, d => d.FieldName == "AdverseAward.CustomCompensationHeads");
        }

        [Fact]
        public void IdenticalSnapshots_ProduceZeroDiffs()
        {
            var c1 = new MVCCaseViewModel { CaseID = 171, MVCNo = "769", MVCYear = 2022, AdverseAward = new AdverseAwardViewModel() };
            var c2 = new MVCCaseViewModel { CaseID = 171, MVCNo = "769", MVCYear = 2022, AdverseAward = new AdverseAwardViewModel() };
            Assert.Empty(InvokeDiff(c1, c2));
        }
    }
}
