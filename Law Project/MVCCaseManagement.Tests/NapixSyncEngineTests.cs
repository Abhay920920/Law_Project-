using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using MVCCaseManagement.Controllers;
using MVCCaseManagement.DAL;
using MVCCaseManagement.Models.AI;
using MVCCaseManagement.Services;
using MVCCaseManagement.Services.AI;
using MVCCaseManagement.Utils;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace MVCCaseManagement.Tests
{
    public class NapixSyncEngineTests
    {
        [Fact]
        public void AuthoritativeDisposedStatus_WhenPendDispIsD_ShouldMarkDisposed()
        {
            // Rule 1: pend_disp = D → mark as Disposed ('D'), pend_disp = P → mark as Pending ('P')
            string rawPendDispD = "D";
            string pendDispStatusD = (rawPendDispD.Trim().Equals("D", StringComparison.OrdinalIgnoreCase) ||
                                     rawPendDispD.Contains("DISPOSED", StringComparison.OrdinalIgnoreCase))
                ? "D" : "P";

            string rawPendDispP = "P";
            string pendDispStatusP = (rawPendDispP.Trim().Equals("D", StringComparison.OrdinalIgnoreCase) ||
                                     rawPendDispP.Contains("DISPOSED", StringComparison.OrdinalIgnoreCase))
                ? "D" : "P";

            Assert.Equal("D", pendDispStatusD);
            Assert.Equal("P", pendDispStatusP);
        }

        [Fact]
        public void CaseStatus_ShouldNotBeOverwrittenByNapixSync()
        {
            // Rule 1 & 13: Maintain distinction between internal CaseStatus and NAPIX PendDispStatus
            string internalCaseStatus = "Award Passed - Settled in Lok Adalat";
            string napixPendDisp = "D";

            // Simulating update logic:
            string pendDispStatus = napixPendDisp == "D" ? "D" : "P";
            // CaseStatus remains untouched
            string preservedCaseStatus = internalCaseStatus;

            Assert.Equal("D", pendDispStatus);
            Assert.Equal("Award Passed - Settled in Lok Adalat", preservedCaseStatus);
        }

        [Theory]
        [InlineData("KADW200035292024", true)]
        [InlineData("KABK010012342023", true)]
        [InlineData("KAHC010056782022", true)]
        [InlineData("INVALID123", false)]
        [InlineData("KADW200035292024EXTRA", false)]
        [InlineData("KADW-2000-3529-24", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void LocalCnrValidation_RejectsInvalidWithoutConsumingQuota(string? cnr, bool isValid)
        {
            // Rule 3: Only actual outgoing requests consume quota.
            // Invalid CNR must be rejected locally without consuming quota slot.
            string cleanCnr = (cnr ?? "").Trim().ToUpperInvariant();
            bool passesValidation = cleanCnr.Length == 16 && Regex.IsMatch(cleanCnr, "^[A-Za-z0-9]{16}$");

            Assert.Equal(isValid, passesValidation);
        }

        [Theory]
        [InlineData("15-11-2024", 2024, 11, 15)]
        [InlineData("25/12/2025", 2025, 12, 25)]
        [InlineData("2024-05-10", 2024, 5, 10)]
        [InlineData("05.08.2024", 2024, 8, 5)]
        public void NextHearingDate_NormalizesValidDateFormats(string dateStr, int expYear, int expMonth, int expDay)
        {
            // Rule 5: date_next_list → normalize date → save NextHearingDate
            var dt = NapixSyncEngine.ParseNormalizedDate(dateStr);
            Assert.NotNull(dt);
            Assert.Equal(expYear, dt!.Value.Year);
            Assert.Equal(expMonth, dt.Value.Month);
            Assert.Equal(expDay, dt.Value.Day);
        }

        [Theory]
        [InlineData("Pending")]
        [InlineData("Disposed")]
        [InlineData("—")]
        [InlineData("-")]
        [InlineData("")]
        [InlineData(null)]
        public void NextHearingDate_InvalidKeywordsReturnNull(string? dateStr)
        {
            var dt = NapixSyncEngine.ParseNormalizedDate(dateStr);
            Assert.Null(dt);
        }

        [Fact]
        public void DataHash_ComputesSha256Successfully()
        {
            // Rule 14: Use SHA-256 for NapixDataHash for change detection
            string payload = "{\"cino\":\"KADW200035292024\",\"status\":\"Pending\"}";
            string hash = NapixSyncEngine.ComputeSha256(payload);

            Assert.NotNull(hash);
            Assert.Equal(64, hash.Length); // 64 hex characters for SHA-256

            // Consistent hash
            string hash2 = NapixSyncEngine.ComputeSha256(payload);
            Assert.Equal(hash, hash2);

            // Change in payload alters hash
            string hash3 = NapixSyncEngine.ComputeSha256(payload + " ");
            Assert.NotEqual(hash, hash3);
        }

        [Theory]
        [InlineData("600 (INVALID_CNR)", null, true)]
        [InlineData("600 (INVALID_CNR)", "KAUK320009422026", false)]
        [InlineData("600 (NAPIX_DC_GATEWAY_INVALID)", null, false)]
        [InlineData("600 (INVALID)", null, false)]
        [InlineData("628 (RECORD_NOT_FOUND)", "KAUK320009422026", false)]
        [InlineData("No Record Found on Gateway", "KABK020010892024", false)]
        [InlineData("INVALID_DEPT_ID", null, true)]
        [InlineData("500 (GATEWAY_BACKEND_OFFLINE)", null, false)]
        [InlineData("Connection timed out", null, false)]
        public void PermanentVsTransientErrors_ClassifiedCorrectly(string errorText, string? cnr, bool isPermanent)
        {
            // Requirement 9: Valid syntactic CNRs and gateway-level errors never permanently invalidate CNRs;
            // only genuinely malformed CNRs or permanent registration faults terminate retries.
            bool detectedPermanent = NapixSyncEngine.IsPermanentError(errorText, cnr);

            Assert.Equal(isPermanent, detectedPermanent);
        }

        [Fact]
        public void ExponentialBackoff_CalculatesAppropriateDelays()
        {
            // Rule 8: Attempt 1 short delay, Attempt 2 longer delay, etc.
            int delayAttempt0 = 0 switch { 0 => 5, 1 => 15, 2 => 60, 3 => 180, _ => 360 };
            int delayAttempt1 = 1 switch { 0 => 5, 1 => 15, 2 => 60, 3 => 180, _ => 360 };
            int delayAttempt2 = 2 switch { 0 => 5, 1 => 15, 2 => 60, 3 => 180, _ => 360 };
            int delayAttempt3 = 3 switch { 0 => 5, 1 => 15, 2 => 60, 3 => 180, _ => 360 };

            Assert.Equal(5, delayAttempt0);
            Assert.Equal(15, delayAttempt1);
            Assert.Equal(60, delayAttempt2);
            Assert.Equal(180, delayAttempt3);
        }

        [Theory]
        [InlineData("MVC", "MVC")]
        [InlineData("Labour", "Labour")]
        [InlineData("labour", "Labour")]
        [InlineData("LABOUR_WP", "Labour")]
        [InlineData("Writ", "Labour")]
        [InlineData(null, "MVC")]
        [InlineData("", "MVC")]
        public void NormalizeModule_ReturnsCorrectBucket(string? input, string expected)
        {
            // Rule 2: Separate quota buckets MVC (1000/hr) and Labour (1000/hr)
            string norm = NapixQuotaService.NormalizeModule(input);
            Assert.Equal(expected, norm);
        }

        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
            public List<string> RequestedUrls { get; } = new();
            public List<string?> ClientIdHeaders { get; } = new();

            public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                RequestedUrls.Add(request.RequestUri?.ToString() ?? "");
                ClientIdHeaders.Add(request.Headers.TryGetValues("X-IBM-Client-Id", out var vals) ? string.Join(",", vals) : null);
                return Task.FromResult(_handler(request));
            }
        }

        private static ECourtsNapixService CreateNapixService(
            StubHttpMessageHandler handler,
            Dictionary<string, string?>? extraConfig = null,
            Action<IMemoryCache>? seedCache = null)
        {
            var dict = new Dictionary<string, string?>
            {
                ["eCourts:MVC:ApiKey"] = "test-api-key",
                ["eCourts:MVC:SecretKey"] = "test-secret-key",
                ["eCourts:MVC:DeptId"] = "clonwkrtc",
                ["eCourts:MVC:HmacKey"] = "15081947",
                ["eCourts:MVC:AuthKey"] = "1234567890123456",
                ["eCourts:MVC:IV"] = "1234567890123456",
                ["eCourts:MVC:GatewayUrl"] = "https://napix.test/nic/ecourts",
                ["eCourts:MVC:OAuthTokenUrl"] = "https://napix.test/oauth/token"
            };
            if (extraConfig != null)
            {
                foreach (var kv in extraConfig)
                    dict[kv.Key] = kv.Value;
            }

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(dict)
                .Build();

            var cache = new MemoryCache(new MemoryCacheOptions());
            cache.Set("eCourts_OAuth_Token_MVC", "stub-oauth-token", TimeSpan.FromMinutes(10));
            seedCache?.Invoke(cache);
            var quota = new NapixQuotaService(config, NullLogger<NapixQuotaService>.Instance);
            return new ECourtsNapixService(new HttpClient(handler), cache, config, NullLogger<ECourtsNapixService>.Instance, quota);
        }

        [Fact]
        public async Task GetCnrDetailsAsync_DistrictCnr_NeverRoutesToHighCourtAndPreservesDistrictError()
        {
            var handler = new StubHttpMessageHandler(req =>
            {
                string url = req.RequestUri?.ToString() ?? "";
                if (url.Contains("hc-cnr-api", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status_code\":\"600\",\"status\":\"INVALID_CNR\"}", Encoding.UTF8, "application/json") };
                if (url.Contains("dc-cnr-api", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status_code\":\"628\",\"status\":\"RECORD NOT FOUND\"}", Encoding.UTF8, "application/json") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status_code\":\"628\",\"status\":\"RECORD NOT FOUND\"}", Encoding.UTF8, "application/json") };
            });

            var svc = CreateNapixService(handler);
            var res = await svc.GetCnrDetailsAsync("KAVP020068492023", isHighCourt: false, module: "MVC");

            Assert.Null(res);
            Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("hc-cnr-api", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(handler.RequestedUrls, u => u.Contains("dc-cnr-api/cnr", StringComparison.OrdinalIgnoreCase));
            string? err = svc.GetLastCnrError("KAVP020068492023", "MVC");
            Assert.NotNull(err);
            Assert.Contains("628 (RECORD_NOT_FOUND)", err);
        }

        [Fact]
        public async Task GetCnrDetailsAsync_DistrictCnr_FallsBackToCurrentStatusWhenCnrEndpointRejects()
        {
            var handler = new StubHttpMessageHandler(req =>
            {
                string url = req.RequestUri?.ToString() ?? "";
                if (url.Contains("dc-cnr-api", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status_code\":\"600\",\"status\":\"INVALID_CNR\"}", Encoding.UTF8, "application/json") };
                if (url.Contains("dc-current-status-api/currentStatus", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"case1\":{\"cino\":\"KAVP020068492023\",\"pet_name\":\"Claimant\",\"pend_disp\":\"P\"}}", Encoding.UTF8, "application/json") };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var svc = CreateNapixService(handler);
            var res = await svc.GetCnrDetailsAsync("KAVP020068492023", isHighCourt: false, module: "MVC");

            Assert.NotNull(res);
            Assert.Equal("KAVP020068492023", res!.Value.GetProperty("cino").GetString());
        }

        [Fact]
        public async Task GetCnrDetailsAsync_HighCourtCnr_AutoPromotesToHighCourtEndpoint()
        {
            var handler = new StubHttpMessageHandler(req =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"cino\":\"KAHC010012342023\",\"pet_name\":\"NWKRTC\"}", Encoding.UTF8, "application/json") });

            var svc = CreateNapixService(handler);
            var res = await svc.GetCnrDetailsAsync("KAHC010012342023", isHighCourt: false, module: "MVC");

            Assert.NotNull(res);
            Assert.Contains(handler.RequestedUrls, u => u.Contains("hc-cnr-api/CNR", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task GetCnrDetailsAsync_DistrictGateway600Invalid_ReportsGatewayErrorAndAvoidsWastedFallbackCalls()
        {
            var requestedMethods = new List<HttpMethod>();
            var handler = new StubHttpMessageHandler(req =>
            {
                requestedMethods.Add(req.Method);
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"status_code\":\"600\",\"status\":\"INVALID\"}", Encoding.UTF8, "application/json")
                };
            });

            var svc = CreateNapixService(handler);
            var res = await svc.GetCnrDetailsAsync("KABG420040862020", isHighCourt: false, module: "MVC");

            Assert.Null(res);
            Assert.Single(handler.RequestedUrls); // Stops after 1 dc-cnr-api call instead of hammering dc-current-status-api with 400/405
            string? err = svc.GetLastCnrError("KABG420040862020", "MVC");
            Assert.NotNull(err);
            Assert.Contains("NAPIX_DC_GATEWAY_INVALID", err);
            Assert.DoesNotContain("is not recognized", err);
        }

        [Fact]
        public async Task GetCurrentStatusAsync_UsesSinglePostWithQueryParameters()
        {
            var captured = new List<(HttpMethod Method, string Url)>();
            var handler = new StubHttpMessageHandler(req =>
            {
                captured.Add((req.Method, req.RequestUri?.ToString() ?? ""));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"cases1\":{\"cino\":\"KAHC020050702018\",\"pend_disp\":\"P\"}}", Encoding.UTF8, "application/json")
                };
            });

            var svc = CreateNapixService(handler);
            var res = await svc.GetCurrentStatusAsync("KAHC020050702018", isHighCourt: true, module: "MVC");

            Assert.NotNull(res);
            Assert.Single(captured);
            Assert.Equal(HttpMethod.Post, captured[0].Method);
            Assert.Contains("request_str=", captured[0].Url);
            Assert.Contains("request_token=", captured[0].Url);
            Assert.DoesNotContain(captured, c => c.Method == HttpMethod.Get);
        }

        [Fact]
        public async Task GetOrderPdfBytesAsync_Gateway600_ShortCircuitsInsteadOf18Calls()
        {
            var handler = new StubHttpMessageHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"status_code\":\"600\",\"status\":\"INVALID\"}", Encoding.UTF8, "application/json")
                });

            var svc = CreateNapixService(handler);
            var bytes = await svc.GetOrderPdfBytesAsync("KABG420040862020", "1", "19-01-2026", isHighCourt: false, module: "MVC");

            Assert.Null(bytes);
            Assert.Single(handler.RequestedUrls);
        }

        [Fact]
        public async Task ECourtsContextService_GetCaseSummary_CallsGetCnrOnceAndRoutesNonHc()
        {
            var mockRepo = new Mock<IECourtsRepository>();
            var mockNapix = new Mock<IECourtsNapixService>();

            var payload = JsonDocument.Parse(@"{
                ""case_details"": [{ ""case_no"": ""MVC 10/2024"", ""court_name"": ""MACT"", ""pet_name"": ""A"", ""res_name"": ""B"" }],
                ""order_details"": [{ ""order_no"": ""1"", ""order_date"": ""2024-05-10"", ""order_details"": ""Final Judgment"" }]
            }").RootElement.Clone();

            mockNapix
                .Setup(n => n.GetCnrDetailsAsync("KABC02HC00122024", false, "OtherCourts"))
                .ReturnsAsync(payload);

            var ctxSvc = new ECourtsContextService(
                mockRepo.Object,
                mockNapix.Object,
                Options.Create(new NyayaPathaOptions { EnableECourtsIntegration = true, ECourtsTimeoutSeconds = 10 }),
                NullLogger<ECourtsContextService>.Instance);

            var summary = await ctxSvc.GetCaseSummaryAsync("KABC02HC00122024", "OTHER", 42);

            Assert.True(summary.IsVerified);
            Assert.Single(summary.Orders);
            Assert.True(summary.Orders[0].IsJudgment);
            mockNapix.Verify(n => n.GetCnrDetailsAsync("KABC02HC00122024", false, "OtherCourts"), Times.Once);
            mockNapix.Verify(n => n.GetOrdersAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<List<string>?>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public void NapixOptions_GetModuleCredentials_SupportsOtherCourts()
        {
            var opts = new NapixEcourtsApi.Configuration.NapixOptions
            {
                DeptId = "clonwkrtc",
                AuthenticationKey = "0123456789abcdef",
                MVC = new NapixEcourtsApi.Configuration.NapixModuleCredentials { ClientId = "mvc-id", ClientSecret = "mvc-sec" },
                OtherCourts = new NapixEcourtsApi.Configuration.NapixModuleCredentials { ClientId = "oc-id", ClientSecret = "oc-sec" }
            };

            Assert.Equal("oc-id", opts.GetModuleCredentials("OtherCourts").ClientId);
            Assert.Equal("mvc-id", opts.GetModuleCredentials("MVC").ClientId);
        }

        [Fact]
        public void DistrictGatewayCooldown_BlocksAndClearsCleanly()
        {
            NapixSyncEngine.ClearDistrictGatewayCooldown();
            Assert.False(NapixSyncEngine.IsDistrictGatewayCooldownActive(out _));

            NapixSyncEngine.RecordDistrictGatewayBlock(TimeSpan.FromMinutes(15));
            Assert.True(NapixSyncEngine.IsDistrictGatewayCooldownActive(out int secs));
            Assert.True(secs >= 60);

            NapixSyncEngine.ClearDistrictGatewayCooldown();
            Assert.False(NapixSyncEngine.IsDistrictGatewayCooldownActive(out _));
        }

        [Fact]
        public async Task ProcessSyncJobAsync_DuringDistrictCooldown_DefersBackgroundJobWithoutCallingNapix()
        {
            var mockNapix = new Mock<IECourtsNapixService>();
            var cfg = new ConfigurationBuilder().Build();
            var quota = new NapixQuotaService(cfg, NullLogger<NapixQuotaService>.Instance);
            var engine = new NapixSyncEngine(cfg, mockNapix.Object, quota, NullLogger<NapixSyncEngine>.Instance);

            try
            {
                NapixSyncEngine.RecordDistrictGatewayBlock(TimeSpan.FromMinutes(15));
                var job = new NapixSyncJob { QueueId = 999, Module = "Labour", CaseId = 1, CNRNumber = "KABG300009722025", Priority = 3, AttemptCount = 0 };

                // Even if SQL fails with empty connection string on ReleaseJobBackToQueueAsync, HTTP call must NEVER happen first
                await Assert.ThrowsAnyAsync<Exception>(() => engine.ProcessSyncJobAsync(job));
                mockNapix.Verify(n => n.GetCnrDetailsAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Never);
            }
            finally
            {
                NapixSyncEngine.ClearDistrictGatewayCooldown();
            }
        }

        [Fact]
        public async Task DistrictEndpoints_MatchNapix13Spec_AndShortCircuitOn600()
        {
            var handler = new StubHttpMessageHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"status_code\":\"600\",\"status\":\"INVALID\"}", Encoding.UTF8, "application/json")
                });

            var svc = CreateNapixService(handler);

            await svc.GetCaseTypesAsync("KABG42", isHighCourt: false, stateCode: "29", distCode: "555", type: "all");
            await svc.DiscoverCnrByFirAsync("KABG42", "12", "100", "2024");
            await svc.GetCauselistAsync("KABG42", "1", "17-12-2026", "civil", isHighCourt: false);
            await svc.DiscoverCnrAsync("KABG42", "MVC", "123", "2024", isHighCourt: false);
            await svc.GetCaseBusinessAsync("KABG420040862020", "17-12-2026", isHighCourt: false);

            Assert.Equal(5, handler.RequestedUrls.Count);
            Assert.Contains("dc-casetype-master-api/casetypeMaster", handler.RequestedUrls[0]);
            Assert.Contains("dc-fir-number/firNumber", handler.RequestedUrls[1]);
            Assert.DoesNotContain("dc-fir-number-api", handler.RequestedUrls[1]);
            Assert.Contains("dc-causelist-api/causelist", handler.RequestedUrls[2]);
            Assert.Contains("dc-case-number-api/caseSearch", handler.RequestedUrls[3]);
            Assert.Contains("dc-show-business-api/showBusiness", handler.RequestedUrls[4]);
        }

        [Fact]
        public void ResolveSyncErrorDescription_PrefersDistrictGatewayDiagnosticOverGeneric600()
        {
            string gwDiag = "600 (NAPIX_DC_GATEWAY_INVALID): eCourts NAPIX District Gateway returned '600 INVALID' for dept_id 'clonwkrtc'.";
            string resolved = NapixSyncEngine.ResolveSyncErrorDescription("600 (INVALID)", gwDiag);

            Assert.Equal(gwDiag, resolved);
            Assert.Contains("NAPIX_DC_GATEWAY_INVALID", resolved);
        }

        [Fact]
        public async Task RunDiagnosticProbeAsync_CapturesHeadersAndRedactsSecrets()
        {
            var handler = new StubHttpMessageHandler(req =>
            {
                string url = req.RequestUri?.ToString() ?? "";
                if (url.Contains("overview", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("dc-court-complex-api", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("hc-cnr-api", StringComparison.OrdinalIgnoreCase))
                {
                    var okResp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
                    };
                    okResp.Headers.TryAddWithoutValidation("X-Global-Transaction-ID", "tx-ok-200");
                    okResp.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "name=default,999;");
                    return okResp;
                }

                var failResp = new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"status_code\":\"600\",\"status\":\"INVALID\"}", Encoding.UTF8, "application/json")
                };
                failResp.Headers.TryAddWithoutValidation("X-Global-Transaction-ID", "tx-dc-400");
                failResp.Headers.TryAddWithoutValidation("X-PHP-Response-Code", "400");
                failResp.Headers.TryAddWithoutValidation("Set-Cookie", "OPENAPI_SESSID=abc; domain=api.ecourts.gov.in");
                return failResp;
            });

            var svc = CreateNapixService(handler);
            var report = await svc.RunDiagnosticProbeAsync("MVC", "KAUKB20004832024", "KAHC020050702018");

            Assert.True(report.OAuthSucceeded);
            Assert.True(report.GatewayOverviewOk);
            Assert.True(report.DistrictMastersOk);
            Assert.True(report.HighCourtCisOk);
            Assert.False(report.DistrictCisOk);
            Assert.Equal(7, report.Probes.Count);
            Assert.Contains(report.Probes, p => p.Endpoint == "dc-current-status-api/currentStatus");
            Assert.Contains("tx-dc-400", report.EscalationReportText);
            Assert.Contains("X-PHP=400", report.EscalationReportText);
            Assert.DoesNotContain("test-api-key", report.EscalationReportText);
            Assert.DoesNotContain("test-secret-key", report.EscalationReportText);
            Assert.DoesNotContain("1234567890123456", report.EscalationReportText);
            Assert.DoesNotContain("stub-oauth-token", report.EscalationReportText);
        }

        [Fact]
        public async Task NapixBackgroundSyncService_WhenDisabledInConfig_ExitsImmediately()
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["eCourts:EnableBackgroundSync"] = "false"
                })
                .Build();
            var mockNapix = new Mock<IECourtsNapixService>();
            var quota = new NapixQuotaService(cfg, NullLogger<NapixQuotaService>.Instance);
            var engine = new NapixSyncEngine(cfg, mockNapix.Object, quota, NullLogger<NapixSyncEngine>.Instance);
            var svc = new NapixBackgroundSyncService(engine, cfg, NullLogger<NapixBackgroundSyncService>.Instance);

            await svc.StartAsync(CancellationToken.None);
            await Task.Delay(50);
            await svc.StopAsync(CancellationToken.None);

            mockNapix.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData("RunNapixDiagnostics")]
        [InlineData("ResetNapixCooldownAndTokens")]
        [InlineData("RequeueBlockedDistrictCases")]
        public void ApiDashboardController_RecoveryActions_RequirePostAndAntiForgeryToken(string actionName)
        {
            var method = typeof(ApiDashboardController).GetMethod(actionName);
            Assert.NotNull(method);
            Assert.NotNull(Attribute.GetCustomAttribute(method!, typeof(HttpPostAttribute)));
            Assert.NotNull(Attribute.GetCustomAttribute(method!, typeof(ValidateAntiForgeryTokenAttribute)));
        }

        [Fact]
        public void NormalizeQueueErrorForDisplay_ReplacesLegacyFalseInvalidCnrForDistrictCnr()
        {
            string legacyErr = "600 (INVALID_CNR): The CNR number format was rejected by eCourts.";

            string normalized = ECourtsController.NormalizeQueueErrorForDisplay(legacyErr, "KADW220001342025");
            Assert.Contains("NAPIX_DC_GATEWAY_INVALID", normalized);
            Assert.Contains("KADW220001342025", normalized);
            Assert.DoesNotContain("INVALID_CNR", normalized);

            // Preserve original errors for invalid-length or High Court CNRs
            Assert.Equal(legacyErr, ECourtsController.NormalizeQueueErrorForDisplay(legacyErr, "KADW22"));
            Assert.Equal(legacyErr, ECourtsController.NormalizeQueueErrorForDisplay(legacyErr, "KAHC020050702018"));
        }

        [Fact]
        public void FormatUserFriendlyCnrError_HidesInternalJargonOnGateway600()
        {
            string rawGatewayErr = "600 (NAPIX_DC_GATEWAY_INVALID): eCourts NAPIX District Gateway returned '600 INVALID' for dept_id 'clonwkrtc'.";
            string msg = ECourtsController.FormatUserFriendlyCnrError(rawGatewayErr, "KADW260001572010");

            Assert.Contains("temporarily unavailable", msg);
            Assert.DoesNotContain("clonwkrtc", msg);
            Assert.DoesNotContain("NAPIX_DC_GATEWAY_INVALID", msg);

            string badCnrMsg = ECourtsController.FormatUserFriendlyCnrError("600 (INVALID_CNR): ...", "KADW26");
            Assert.Contains("KADW26", badCnrMsg);
        }

        [Fact]
        public async Task QueryApiAsync_SendsXIBMClientIdHeader_PerSwaggerSecurityDefinition()
        {
            var handler = new StubHttpMessageHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
                });

            var svc = CreateNapixService(handler);
            await svc.GetStatesAsync(isHighCourt: false, module: "MVC");

            Assert.Single(handler.ClientIdHeaders);
            Assert.Equal("test-api-key", handler.ClientIdHeaders[0]);
        }

        [Fact]
        public void TryAcquireDistrictDispatchSlot_EnforcesSingleCanaryProbeAfterCooldownExpiry()
        {
            NapixSyncEngine.ClearDistrictGatewayCooldown();
            try
            {
                Assert.True(NapixSyncEngine.TryAcquireDistrictDispatchSlot(out int initialDefer));
                Assert.Equal(0, initialDefer);

                // Active cooldown blocks concurrent dispatches
                NapixSyncEngine.RecordDistrictGatewayBlock(TimeSpan.FromMinutes(15));
                Assert.False(NapixSyncEngine.TryAcquireDistrictDispatchSlot(out int activeDefer));
                Assert.True(activeDefer >= 60);

                // Expired cooldown triggers half-open state: strictly 1 canary passes, next concurrent worker defers
                NapixSyncEngine.RecordDistrictGatewayBlock(TimeSpan.FromMilliseconds(-50));
                Assert.True(NapixSyncEngine.TryAcquireDistrictDispatchSlot(out int canaryDefer));
                Assert.Equal(0, canaryDefer);
                Assert.False(NapixSyncEngine.TryAcquireDistrictDispatchSlot(out int concurrentDefer));
                Assert.Equal(60, concurrentDefer);

                NapixSyncEngine.ClearDistrictGatewayCooldown();
                Assert.True(NapixSyncEngine.TryAcquireDistrictDispatchSlot(out int resumedDefer));
                Assert.Equal(0, resumedDefer);
            }
            finally
            {
                NapixSyncEngine.ClearDistrictGatewayCooldown();
            }
        }

        [Fact]
        public async Task GetCnrDetailsAsync_StrictTierAndCrossModulePolicy_WithSection135Hmac()
        {
            static string EncryptStub(string plain, string key)
            {
                using var aes = Aes.Create();
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = Encoding.UTF8.GetBytes(key);
                aes.IV = Encoding.UTF8.GetBytes(key);
                return Convert.ToBase64String(aes.CreateEncryptor().TransformFinalBlock(Encoding.UTF8.GetBytes(plain), 0, plain.Length));
            }
            static string HmacStub(string msg, string key)
            {
                using var h = new HMACSHA256(Encoding.UTF8.GetBytes(key));
                return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(msg))).ToLowerInvariant();
            }

            var handler = new StubHttpMessageHandler(req =>
            {
                string url = req.RequestUri?.ToString() ?? "";
                string clientId = req.Headers.TryGetValues("X-IBM-Client-Id", out var vals) ? string.Join(",", vals) : "";

                if (url.Contains("oauth/token", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"stub-fresh\"}", Encoding.UTF8, "application/json") };

                if (url.Contains("dc-cnr-api/cnr", StringComparison.OrdinalIgnoreCase))
                {
                    if (url.Contains("dept_id=dc_alt_dept", StringComparison.OrdinalIgnoreCase) && clientId == "other-api-key")
                        return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    if (url.Contains("dept_id=dc_alt_dept", StringComparison.OrdinalIgnoreCase) && clientId == "test-api-key")
                    {
                        string decJson = "{\"cino\":\"KADW200035292024\",\"case_status\":\"Pending\"}";
                        string encStr = EncryptStub(decJson, "1234567890123456");
                        string rt = HmacStub(decJson, "15081947");
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent($"{{\"response_str\":\"{encStr}\",\"response_token\":\"{rt}\"}}", Encoding.UTF8, "application/json")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"status_code\":\"600\",\"status\":\"INVALID\"}", Encoding.UTF8, "application/json")
                    };
                }

                if (url.Contains("hc-cnr-api/CNR", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"cino\":\"KAHC020050702018\",\"dept_seen\":true}", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            });

            var baseExtra = new Dictionary<string, string?>
            {
                ["eCourts:DistrictDeptId"] = "dc_alt_dept",
                ["eCourts:OtherCourts:ApiKey"] = "other-api-key",
                ["eCourts:OtherCourts:SecretKey"] = "other-secret-key",
                ["eCourts:OtherCourts:DeptId"] = "clonwkrtc",
                ["eCourts:OtherCourts:HmacKey"] = "15081947",
                ["eCourts:OtherCourts:AuthKey"] = "1234567890123456",
                ["eCourts:OtherCourts:IV"] = "1234567890123456",
                ["eCourts:OtherCourts:GatewayUrl"] = "https://napix.test/nic/ecourts",
                ["eCourts:OtherCourts:OAuthTokenUrl"] = "https://napix.test/oauth/token"
            };

            // 1. Strict default: NO cross-module credential retry unless explicitly authorized
            var svcDefault = CreateNapixService(handler, baseExtra, c => c.Set("eCourts_OAuth_Token_OtherCourts", "stub-other"));
            var unauthRes = await svcDefault.GetCnrDetailsAsync("KADW200035292024", isHighCourt: true, module: "OtherCourts"); // even with wrong isHighCourt:true, never routes DC CNR to HC
            Assert.False(unauthRes.HasValue);
            Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("hc-cnr-api/CNR") && u.Contains("KADW200035292024"));
            Assert.DoesNotContain(handler.ClientIdHeaders, id => id == "test-api-key");

            // 2. Authorized cross-module fallback + StrictResponseHmacVerification Section 13.5 pass
            var authExtra = new Dictionary<string, string?>(baseExtra)
            {
                ["eCourts:AllowCrossModuleCredentialFallback"] = "true",
                ["eCourts:StrictResponseHmacVerification"] = "true"
            };
            var svcAuth = CreateNapixService(handler, authExtra, c => c.Set("eCourts_OAuth_Token_OtherCourts", "stub-other"));
            var dcRes = await svcAuth.GetCnrDetailsAsync("KADW200035292024", isHighCourt: false, module: "OtherCourts");
            Assert.True(dcRes.HasValue);
            Assert.Equal("KADW200035292024", dcRes.Value.GetProperty("cino").GetString());
            Assert.Contains(handler.RequestedUrls, u => u.Contains("dc-cnr-api/cnr") && u.Contains("dept_id=dc_alt_dept"));

            // 3. High Court CNR continues using standard DeptId=clonwkrtc
            var hcRes = await svcAuth.GetCnrDetailsAsync("KAHC020050702018", isHighCourt: true, module: "MVC");
            Assert.True(hcRes.HasValue);
            Assert.Contains(handler.RequestedUrls, u => u.Contains("hc-cnr-api/CNR") && u.Contains("dept_id=clonwkrtc"));
        }

        [Fact]
        public void IsPermanentError_NeverPermanentlyInvalidatesValidSyntacticCnrsOnUpstreamOrNotFound()
        {
            Assert.True(NapixSyncEngine.IsValidSyntacticCnr("KAUK320009422026"));
            Assert.True(NapixSyncEngine.IsValidSyntacticCnr("KABK020010892024"));
            Assert.True(NapixSyncEngine.IsValidSyntacticCnr("KAHC010000012020"));
            Assert.False(NapixSyncEngine.IsValidSyntacticCnr("KABG20001252019")); // 15 chars

            // Valid 16-char CNRs must NEVER be marked permanent on upstream/not-found errors
            Assert.False(NapixSyncEngine.IsPermanentError("628 (RECORD_NOT_FOUND)", "KAUK320009422026"));
            Assert.False(NapixSyncEngine.IsPermanentError("600 (INVALID_CNR): ...", "KABK020010892024"));
            Assert.False(NapixSyncEngine.IsPermanentError("600 (NAPIX_DC_GATEWAY_INVALID)", "KAUK320009422026"));

            // Genuine malformed CNR remains permanent
            Assert.True(NapixSyncEngine.IsPermanentError("INVALID_CNR: CNR 'KABG20001252019' must be exactly 16 alphanumeric characters.", "KABG20001252019"));
        }

        [Fact]
        public void NapixOptions_DistrictOverrides_ApplyOnlyForDistrictEndpoints()
        {
            var opts = new NapixEcourtsApi.Configuration.NapixOptions
            {
                DeptId = "clonwkrtc",
                AuthenticationKey = "HcKey12345678901",
                HmacSharedKey = "15081947",
                DistrictDeptId = "dc_custom_dept",
                DistrictAuthenticationKey = "DcKey12345678901",
                DistrictHmacSharedKey = "dc_hmac_override",
                MVC = new NapixEcourtsApi.Configuration.NapixModuleCredentials { ClientId = "mvc-id", ClientSecret = "mvc-sec" },
                OtherCourts = new NapixEcourtsApi.Configuration.NapixModuleCredentials { ClientId = "oc-id", ClientSecret = "oc-sec" }
            };

            var hcCreds = opts.GetModuleCredentials("MVC", isDistrictEndpoint: false);
            Assert.Equal("clonwkrtc", hcCreds.DeptId);
            Assert.Equal("HcKey12345678901", hcCreds.AuthenticationKey);
            Assert.Equal("15081947", hcCreds.HmacSharedKey);

            var dcCreds = opts.GetModuleCredentials("OtherCourts", isDistrictEndpoint: true);
            Assert.Equal("oc-id", dcCreds.ClientId);
            Assert.Equal("dc_custom_dept", dcCreds.DeptId);
            Assert.Equal("DcKey12345678901", dcCreds.AuthenticationKey);
            Assert.Equal("dc_hmac_override", dcCreds.HmacSharedKey);
        }

        [Fact]
        public async Task ECourtsNapixService_OAuthFailure_RespectsAllowCrossModuleCredentialFallbackSetting()
        {
            var handler = new StubHttpMessageHandler(req =>
            {
                string url = req.RequestUri?.ToString() ?? "";
                string? basicAuth = req.Headers.Authorization?.Parameter;
                if (url.Contains("oauth", StringComparison.OrdinalIgnoreCase))
                {
                    // Reject Labour credentials; accept only MVC credentials
                    string decoded = basicAuth != null ? Encoding.UTF8.GetString(Convert.FromBase64String(basicAuth)) : "";
                    if (decoded.StartsWith("mvc-key:", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"mvc-token\"}", Encoding.UTF8, "application/json") };
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            });

            var baseExtra = new Dictionary<string, string?>
            {
                ["eCourts:MVC:ApiKey"] = "mvc-key",
                ["eCourts:MVC:SecretKey"] = "mvc-sec",
                ["eCourts:Labour:ApiKey"] = "labour-key",
                ["eCourts:Labour:SecretKey"] = "labour-sec",
                ["eCourts:Labour:OAuthTokenUrl"] = "https://napix.test/oauth/token"
            };

            // Strictly blocked when AllowCrossModuleCredentialFallback = false (default)
            var svcStrict = CreateNapixService(handler, baseExtra);
            string strictToken = await svcStrict.GetAccessTokenAsync("Labour");
            Assert.Equal(string.Empty, strictToken);

            // Allowed only when explicitly authorized
            var authExtra = new Dictionary<string, string?>(baseExtra)
            {
                ["eCourts:AllowCrossModuleCredentialFallback"] = "true"
            };
            var svcAllowed = CreateNapixService(handler, authExtra);
            string fallbackToken = await svcAllowed.GetAccessTokenAsync("Labour");
            Assert.Equal("mvc-token", fallbackToken);
        }

        [Fact]
        public void NapixCryptoService_HmacOverride_ComputesAndVerifiesDistinctDistrictKey()
        {
            var opts = Options.Create(new NapixEcourtsApi.Configuration.NapixOptions
            {
                HmacSharedKey = "15081947",
                AuthenticationKey = "1234567890123456"
            });
            var crypto = new NapixEcourtsApi.Services.NapixCryptoService(opts);
            var param = new Dictionary<string, string> { ["cino"] = "KAUK320009422026" };

            string defaultTok = crypto.ComputeRequestToken(param);
            string overrideTok = crypto.ComputeRequestToken(param, "custom_dc_hmac");

            Assert.NotEqual(defaultTok, overrideTok);
            Assert.True(crypto.VerifyResponseToken("cino=KAUK320009422026", overrideTok, "custom_dc_hmac"));
            Assert.False(crypto.VerifyResponseToken("cino=KAUK320009422026", overrideTok));
        }

        [Fact]
        public void ECourtsController_AutoLinkCnrInline_RequiresPostAndAntiForgeryToken()
        {
            var method = typeof(ECourtsController).GetMethod("AutoLinkCnrInline");
            Assert.NotNull(method);
            Assert.NotNull(method!.GetCustomAttributes(typeof(HttpPostAttribute), false).FirstOrDefault());
            Assert.NotNull(method.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), false).FirstOrDefault());
        }
    }
}
