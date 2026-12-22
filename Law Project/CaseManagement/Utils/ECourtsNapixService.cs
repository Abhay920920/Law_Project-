using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MVCCaseManagement.Utils
{
    public class ECourtsNapixService : IECourtsNapixService
    {
        private readonly HttpClient _httpClient;
        private readonly IMemoryCache _cache;
        private readonly IConfiguration _config;
        private readonly ILogger<ECourtsNapixService> _logger;
        private readonly NapixQuotaService _quota;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _lastModuleErrors = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _lastCnrErrors = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _lastRefIds = new(StringComparer.OrdinalIgnoreCase);
        private static readonly SemaphoreSlim _apiConcurrencySemaphore = new(3, 3);

        private string? GetLastRefId(string norm, string? cnrHint)
        {
            if (!string.IsNullOrWhiteSpace(cnrHint))
            {
                string clean = System.Text.RegularExpressions.Regex.Replace(cnrHint.Trim(), @"[^A-Za-z0-9]", "").ToUpperInvariant();
                if (!string.IsNullOrEmpty(clean) && _lastRefIds.TryGetValue($"{norm}:{clean}", out var cnrRef))
                    return cnrRef;
            }
            return _lastRefIds.TryGetValue(norm, out var modRef) ? modRef : null;
        }

        public string? GetLastModuleError(string module = "MVC") =>
            _lastModuleErrors.TryGetValue(NapixQuotaService.NormalizeModule(module), out var err) ? err : null;

        public string? GetLastCnrError(string cnrNumber, string module = "MVC")
        {
            string norm = NapixQuotaService.NormalizeModule(module);
            string clean = System.Text.RegularExpressions.Regex.Replace((cnrNumber ?? "").Trim(), @"[^A-Za-z0-9]", "").ToUpperInvariant();
            if (!string.IsNullOrEmpty(clean) && _lastCnrErrors.TryGetValue($"{norm}:{clean}", out var cnrErr))
                return cnrErr;
            return GetLastModuleError(norm);
        }

        private static string FormatInvalidCnrError(string? cnrHint)
        {
            string estPrefix = !string.IsNullOrWhiteSpace(cnrHint) && cnrHint.Length >= 6 ? cnrHint.Substring(0, 6) : "";
            return !string.IsNullOrWhiteSpace(estPrefix)
                ? $"600 (INVALID_CNR): eCourts rejected CNR '{cnrHint}' (establishment prefix '{estPrefix}' or format not recognized on eCourts — verify on services.ecourts.gov.in)."
                : "600 (INVALID_CNR): The CNR number format was rejected by eCourts.";
        }

        private string FormatGateway600InvalidError(string deptId, string? cnrHint, string? statusMsg, string? refId = null)
        {
            string? effectiveRef = !string.IsNullOrWhiteSpace(refId) ? refId : GetLastRefId(NapixQuotaService.NormalizeModule("MVC"), cnrHint);
            string refSuffix = !string.IsNullOrWhiteSpace(effectiveRef) ? $" (Ref: {effectiveRef})" : string.Empty;
            return $"{{\"status_code\":\"600\",\"status\":\"{statusMsg ?? "INVALID"}\"}}{refSuffix}";
        }

        private void SetError(string norm, string? cnrHint, string message)
        {
            _lastModuleErrors[norm] = message;
            if (!string.IsNullOrWhiteSpace(cnrHint))
            {
                string cleanHint = System.Text.RegularExpressions.Regex.Replace(cnrHint.Trim(), @"[^A-Za-z0-9]", "").ToUpperInvariant();
                if (!string.IsNullOrEmpty(cleanHint))
                    _lastCnrErrors[$"{norm}:{cleanHint}"] = message;
            }
        }

        public void ResetCircuitBreaker()
        {
            _cache.Remove("eCourts_OAuth_Token_MVC");
            _cache.Remove("eCourts_OAuth_Token_Labour");
            _cache.Remove("eCourts_OAuth_Token_OtherCourts");
            _cache.Remove("eCourts_OAuth_Token_HC");
            _lastModuleErrors.Clear();
            _lastCnrErrors.Clear();
            _logger.LogInformation("[NAPIX] OAuth tokens and module error caches manually reset.");
        }

        private class ModuleNapixConfig
        {
            public string ApiKey { get; init; } = "";
            public string SecretKey { get; init; } = "";
            public string DeptId { get; init; } = "clonwkrtc";
            public string HmacKey { get; init; } = "15081947";
            public string AuthKey { get; init; } = "";
            public string IV { get; init; } = "";
            public string Iv => IV;
            public string Version { get; init; } = "v1.0";
            public string GatewayUrl { get; init; } = "https://delhigw.napix.gov.in/nic/ecourts";
            public string TokenUrl { get; init; } = "https://delhigw.napix.gov.in/nic/ecourts/oauth2/token";
        }

        private ModuleNapixConfig GetConfigForModule(string module, bool isDistrictEndpoint = false)
        {
            string norm = NapixQuotaService.NormalizeModule(module);
            var sec = _config.GetSection($"eCourts:{norm}");

            string apiKey    = sec["ApiKey"] ?? _config["eCourts:ApiKey"] ?? Environment.GetEnvironmentVariable($"ECOURTS_{norm.ToUpperInvariant()}_APIKEY") ?? Environment.GetEnvironmentVariable("ECOURTS__APIKEY") ?? "";
            string secretKey = sec["SecretKey"] ?? _config["eCourts:SecretKey"] ?? Environment.GetEnvironmentVariable($"ECOURTS_{norm.ToUpperInvariant()}_SECRETKEY") ?? Environment.GetEnvironmentVariable("ECOURTS__SECRETKEY") ?? "";
            string deptId    = sec["DeptId"] ?? _config["eCourts:DeptId"] ?? "clonwkrtc";
            string hmacKey   = sec["HmacKey"] ?? _config["eCourts:HmacKey"] ?? "15081947";
            string authKey   = sec["AuthKey"] ?? _config["eCourts:AuthKey"] ?? "";
            string iv        = sec["IV"] ?? _config["eCourts:IV"] ?? authKey;

            if (isDistrictEndpoint)
            {
                string? dcDept = sec["DistrictDeptId"] ?? _config["eCourts:DistrictDeptId"];
                string? dcAuth = sec["DistrictAuthKey"] ?? _config["eCourts:DistrictAuthKey"];
                string? dcHmac = sec["DistrictHmacKey"] ?? _config["eCourts:DistrictHmacKey"];
                string? dcIv   = sec["DistrictIV"] ?? _config["eCourts:DistrictIV"];

                if (!string.IsNullOrWhiteSpace(dcDept)) deptId = dcDept.Trim();
                if (!string.IsNullOrWhiteSpace(dcAuth))
                {
                    authKey = dcAuth.Trim();
                    if (string.IsNullOrWhiteSpace(dcIv)) iv = authKey;
                }
                if (!string.IsNullOrWhiteSpace(dcHmac)) hmacKey = dcHmac.Trim();
                if (!string.IsNullOrWhiteSpace(dcIv)) iv = dcIv.Trim();
            }

            string version   = sec["Version"] ?? _config["eCourts:Version"] ?? "v1.0";
            string gateway   = sec["GatewayUrl"] ?? _config["eCourts:GatewayUrl"] ?? "https://delhigw.napix.gov.in/nic/ecourts";
            string tokenUrl  = sec["OAuthTokenUrl"] ?? _config["eCourts:OAuthTokenUrl"] ?? "https://delhigw.napix.gov.in/nic/ecourts/oauth2/token";

            return new ModuleNapixConfig
            {
                ApiKey = apiKey,
                SecretKey = secretKey,
                DeptId = deptId,
                HmacKey = hmacKey,
                AuthKey = authKey,
                IV = iv,
                Version = version,
                GatewayUrl = gateway,
                TokenUrl = tokenUrl
            };
        }

        public ECourtsNapixService(
            HttpClient httpClient,
            IMemoryCache cache,
            IConfiguration config,
            ILogger<ECourtsNapixService> logger,
            NapixQuotaService quota)
        {
            _httpClient = httpClient;
            _cache = cache;
            _config = config;
            _logger = logger;
            _quota  = quota;

            if (!_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
            {
                _httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
            }
        }

        public async Task<string> GetAccessTokenAsync(string module = "MVC")
        {
            string norm = NapixQuotaService.NormalizeModule(module);
            string cacheKey = $"eCourts_OAuth_Token_{norm}";
            try
            {
                if (_cache.TryGetValue(cacheKey, out string? cachedToken) && !string.IsNullOrWhiteSpace(cachedToken))
                    return cachedToken;

                string freshToken = await FetchFreshTokenDirectAsync(norm);
                if (!string.IsNullOrWhiteSpace(freshToken))
                {
                    _cache.Set(cacheKey, freshToken, TimeSpan.FromMinutes(50));
                    return freshToken;
                }

                return string.Empty;
            }
            catch (ObjectDisposedException)
            {
                return await FetchFreshTokenDirectAsync(norm);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Unable to connect to eCourts NAPIX Gateway for OAuth token ({norm}): {ex.Message}");
                return string.Empty;
            }
        }

        private async Task<string> FetchFreshTokenDirectAsync(string module = "MVC")
        {
            var cfg = GetConfigForModule(module);
            try
            {
                var authHeader = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{cfg.ApiKey}:{cfg.SecretKey}"));

                // As specified in NAPIX Subscriber Manual (Annexure A & Section 14/15/16):
                // Token URL contains //oauth2/token; fallback to single slash /oauth2/token if needed
                var tokenUrls = new[]
                {
                    cfg.TokenUrl.Contains("//oauth2") ? cfg.TokenUrl : cfg.TokenUrl.Replace("/oauth2", "//oauth2"),
                    cfg.TokenUrl.Replace("//oauth2", "/oauth2")
                }.Distinct();

                foreach (var tokenUrl in tokenUrls)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl);
                    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", authHeader);
                    request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                    request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");

                    // Per NAPIX Subscriber Manual, body contains ONLY grant_type and scope
                    request.Content = new FormUrlEncodedContent(new[]
                    {
                        new KeyValuePair<string, string>("grant_type", "client_credentials"),
                        new KeyValuePair<string, string>("scope", "napix")
                    });

                    var response = await _httpClient.SendAsync(request);
                    var jsonStr = await response.Content.ReadAsStringAsync();

                    if (response.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(jsonStr);
                        string token = doc.RootElement.GetProperty("access_token").GetString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(token))
                        {
                            _logger.LogInformation($"[NAPIX] Successfully acquired OAuth access token for {NapixQuotaService.NormalizeModule(module)} from {tokenUrl}");
                            return token;
                        }
                    }
                    else
                    {
                        _logger.LogWarning($"eCourts NAPIX OAuth token request to {tokenUrl} failed ({NapixQuotaService.NormalizeModule(module)}) with status {response.StatusCode}: {jsonStr}");
                    }
                }

                if (_config.GetValue<bool>("eCourts:AllowCrossModuleCredentialFallback", false) &&
                    !string.Equals(NapixQuotaService.NormalizeModule(module), "MVC", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning($"[NAPIX] Module '{module}' OAuth credentials failed. Authorized cross-module fallback using MVC credentials.");
                    return await FetchFreshTokenDirectAsync("MVC");
                }

                return string.Empty;
            }
            catch (ObjectDisposedException)
            {
                return string.Empty;
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Direct OAuth token fetch failed ({NapixQuotaService.NormalizeModule(module)}): {ex.Message}");
                return string.Empty;
            }
        }

        private sealed record NapixRawResponse(
            System.Net.HttpStatusCode StatusCode,
            bool IsSuccess,
            byte[] RawBytes,
            ModuleNapixConfig Config,
            string NormalizedModule,
            string GlobalTransactionId,
            string PhpResponseCode,
            string RateLimitRemaining,
            bool ReachedOpenApiBackend);

        private static string ReadHeaderValue(HttpResponseMessage msg, string headerName)
        {
            if (msg.Headers.TryGetValues(headerName, out var vals))
                return string.Join(", ", vals);
            if (msg.Content != null && msg.Content.Headers.TryGetValues(headerName, out var cVals))
                return string.Join(", ", cVals);
            return "";
        }

        private static bool IsDefinitiveHighCourtCnr(string cleanCnr) =>
            !string.IsNullOrWhiteSpace(cleanCnr) &&
            (cleanCnr.StartsWith("HC", StringComparison.OrdinalIgnoreCase) ||
             (cleanCnr.Length >= 4 && cleanCnr.Substring(2, 2).Equals("HC", StringComparison.OrdinalIgnoreCase)));

        private static bool VerifyResponseHmacSection135(string decryptedJson, string? responseToken, string hmacKey)
        {
            if (string.IsNullOrWhiteSpace(responseToken)) return false;
            string expectedHex = HmacSha256(decryptedJson, hmacKey);
            byte[] expectedBytes = Encoding.ASCII.GetBytes(expectedHex);
            byte[] actualBytes = Encoding.ASCII.GetBytes(responseToken.Trim().ToLowerInvariant());
            return expectedBytes.Length == actualBytes.Length &&
                   CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
        }

        private async Task<NapixRawResponse?> SendNapixRawAsync(
            string endpointBasePath, string endpointAction, string pipeParameters, string module = "MVC", CancellationToken cancellationToken = default)
        {
            string norm = NapixQuotaService.NormalizeModule(module);
            bool isDistrictEndpoint = endpointBasePath.StartsWith("dc-", StringComparison.OrdinalIgnoreCase);
            var cfg = GetConfigForModule(norm, isDistrictEndpoint);
            var sw = Stopwatch.StartNew();

            var token = await GetAccessTokenAsync(norm);
            if (string.IsNullOrEmpty(token)) return null;

            string encryptedBase64 = AesEncrypt(pipeParameters, cfg.AuthKey, cfg.IV);
            string requestStr = Uri.EscapeDataString(encryptedBase64);
            string requestToken = HmacSha256(pipeParameters, cfg.HmacKey);

            string requestUrl = $"{cfg.GatewayUrl}/{endpointBasePath}/{endpointAction}?" +
                                $"dept_id={Uri.EscapeDataString(cfg.DeptId)}&" +
                                $"request_str={requestStr}&" +
                                $"request_token={requestToken}&" +
                                $"version={cfg.Version}";

            bool isPostEndpoint = endpointBasePath.Contains("current-status-api", StringComparison.OrdinalIgnoreCase);
            var httpMethod = isPostEndpoint ? HttpMethod.Post : HttpMethod.Get;

            HttpRequestMessage BuildRequest(string bearer, HttpMethod method)
            {
                var req = new HttpRequestMessage(method, requestUrl);
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
                if (!string.IsNullOrWhiteSpace(cfg.ApiKey))
                {
                    req.Headers.TryAddWithoutValidation("X-IBM-Client-Id", cfg.ApiKey);
                }
                req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
                return req;
            }

            HttpResponseMessage response;
            await _apiConcurrencySemaphore.WaitAsync(cancellationToken);
            try
            {
                try
                {
                    using var request = BuildRequest(token, httpMethod);
                    response = await _httpClient.SendAsync(request, cancellationToken);
                }
                catch (Exception ex) when ((ex is HttpRequestException || ex is System.IO.IOException) && !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning("[NAPIX] Transient connection reset for {Endpoint}/{Action} ({Module}). Retrying in 400ms...", endpointBasePath, endpointAction, norm);
                    await Task.Delay(400, cancellationToken);
                    using var retryReq = BuildRequest(token, httpMethod);
                    response = await _httpClient.SendAsync(retryReq, cancellationToken);
                }

                // Only retry POST -> GET if it was a genuine API-gateway JSON 405, not an HTML WAF block (preserves _event_transid)
                if (response.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed && httpMethod == HttpMethod.Post)
                {
                    var errPreview = await response.Content.ReadAsStringAsync(cancellationToken);
                    bool isHtmlWaf = errPreview.TrimStart().StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
                                  || errPreview.TrimStart().StartsWith("<html", StringComparison.OrdinalIgnoreCase)
                                  || errPreview.Contains("_event_transid", StringComparison.OrdinalIgnoreCase);
                    if (!isHtmlWaf)
                    {
                        _logger.LogWarning("[NAPIX] {Endpoint}/{Action} returned 405 for POST; retrying with GET...", endpointBasePath, endpointAction);
                        response.Dispose();
                        using var getRetryReq = BuildRequest(token, HttpMethod.Get);
                        response = await _httpClient.SendAsync(getRetryReq, cancellationToken);
                    }
                }
            }
            finally
            {
                _apiConcurrencySemaphore.Release();
            }

            byte[] rawBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);

            // Evict OAuth token on genuine 401; never evict on 626 / INVALID_TOKEN (HMAC failure)
            string bodyPreview = rawBytes.Length > 0 ? Encoding.UTF8.GetString(rawBytes, 0, Math.Min(rawBytes.Length, 512)) : "";
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized &&
                !bodyPreview.Contains("626") &&
                !bodyPreview.Contains("INVALID_TOKEN", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning($"[NAPIX] Genuine 401 Unauthorized for {endpointBasePath}/{endpointAction} ({norm}). Refreshing token and retrying once...");
                string cacheKey = $"eCourts_OAuth_Token_{norm}";
                _cache.Remove(cacheKey);

                string freshToken = await FetchFreshTokenDirectAsync(norm);
                if (!string.IsNullOrEmpty(freshToken))
                {
                    _cache.Set(cacheKey, freshToken, TimeSpan.FromMinutes(50));
                    using var retryReq = BuildRequest(freshToken, httpMethod);
                    response = await _httpClient.SendAsync(retryReq, cancellationToken);
                    rawBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                }
            }

            sw.Stop();

            string? cnrHint = ExtractCnrHintFromParams(pipeParameters);
            bool semanticSuccess = response.IsSuccessStatusCode && !HasPayloadErrorStatus(rawBytes, cfg);
            _quota.TrackCall(
                $"{endpointBasePath}/{endpointAction}",
                (int)response.StatusCode,
                semanticSuccess,
                null,
                cnrHint,
                (int)sw.ElapsedMilliseconds,
                norm);

            string globalTxId = ReadHeaderValue(response, "X-Global-Transaction-ID");
            if (!string.IsNullOrWhiteSpace(globalTxId))
            {
                _lastRefIds[norm] = globalTxId;
                if (!string.IsNullOrWhiteSpace(cnrHint))
                {
                    string cleanRefHint = System.Text.RegularExpressions.Regex.Replace(cnrHint.Trim(), @"[^A-Za-z0-9]", "").ToUpperInvariant();
                    if (!string.IsNullOrEmpty(cleanRefHint))
                        _lastRefIds[$"{norm}:{cleanRefHint}"] = globalTxId;
                }
            }
            string phpCode = ReadHeaderValue(response, "X-PHP-Response-Code");
            string rateRem = ReadHeaderValue(response, "X-RateLimit-Remaining");
            string setCookie = ReadHeaderValue(response, "Set-Cookie");
            bool reachedOpenApi = setCookie.Contains("OPENAPI_SESSID", StringComparison.OrdinalIgnoreCase) ||
                                  setCookie.Contains("api.ecourts.gov.in", StringComparison.OrdinalIgnoreCase) ||
                                  !string.IsNullOrEmpty(phpCode);

            return new NapixRawResponse(
                response.StatusCode,
                response.IsSuccessStatusCode,
                rawBytes,
                cfg,
                norm,
                globalTxId,
                phpCode,
                rateRem,
                reachedOpenApi);
        }

        public async Task<NapixDiagnosticReport> RunDiagnosticProbeAsync(string module = "MVC", string? sampleDistrictCnr = null, string? sampleHighCourtCnr = null)
        {
            string norm = NapixQuotaService.NormalizeModule(module);
            var cfg = GetConfigForModule(norm, isDistrictEndpoint: true);
            string dcCnr = System.Text.RegularExpressions.Regex.Replace((sampleDistrictCnr ?? "").Trim(), @"[^A-Za-z0-9]", "").ToUpperInvariant();
            if (dcCnr.Length != 16) dcCnr = "KAUKB20004832024";
            string hcCnr = System.Text.RegularExpressions.Regex.Replace((sampleHighCourtCnr ?? "").Trim(), @"[^A-Za-z0-9]", "").ToUpperInvariant();
            if (hcCnr.Length != 16) hcCnr = "KAHC020050702018";

            var report = new NapixDiagnosticReport
            {
                Module = norm,
                DeptId = cfg.DeptId,
                TestedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'GMT'")
            };

            string token = await GetAccessTokenAsync(norm);
            report.OAuthSucceeded = !string.IsNullOrWhiteSpace(token);
            if (!report.OAuthSucceeded)
            {
                report.Diagnosis = $"OAuth2 token request failed for module '{norm}'. Verify ApiKey/SecretKey and connectivity to {cfg.TokenUrl}.";
                report.EscalationReportText = report.Diagnosis;
                return report;
            }

            var probeSpecs = new (string Name, string BasePath, string Action, string Pipe)[]
            {
                ("Gateway Overview", "overview", "overview", ""),
                ("District Court Complex Master", "dc-court-complex-api", "courtComplex", "state_code=29|dist_code=555"),
                ($"High Court CNR ({hcCnr})", "hc-cnr-api", "CNR", $"cino={hcCnr}"),
                ($"District Court CNR ({dcCnr})", "dc-cnr-api", "cnr", $"cino={dcCnr}"),
                ("District Spec Sample (MHAU010092312018)", "dc-cnr-api", "cnr", "cino=MHAU010092312018"),
                ("District CaseType Master (MHAU01)", "dc-casetype-master-api", "casetypeMaster", "est_code=MHAU01"),
                ("District Current Status (MHAU010092312018)", "dc-current-status-api", "currentStatus", "cino=MHAU010092312018")
            };

            foreach (var spec in probeSpecs)
            {
                try
                {
                    var tx = await SendNapixRawAsync(spec.BasePath, spec.Action, spec.Pipe, norm);
                    if (tx == null)
                    {
                        report.Probes.Add(new NapixProbeResult
                        {
                            Name = spec.Name,
                            Endpoint = $"{spec.BasePath}/{spec.Action}",
                            HttpStatus = 0,
                            IsSuccess = false,
                            OutcomeSummary = "No response (OAuth unavailable)"
                        });
                        continue;
                    }

                    string summary = ExtractDiagnosticOutcome(tx.RawBytes, tx.Config, tx.IsSuccess);
                    report.Probes.Add(new NapixProbeResult
                    {
                        Name = spec.Name,
                        Endpoint = $"{spec.BasePath}/{spec.Action}",
                        HttpStatus = (int)tx.StatusCode,
                        IsSuccess = tx.IsSuccess,
                        GlobalTransactionId = tx.GlobalTransactionId,
                        PhpResponseCode = tx.PhpResponseCode,
                        RateLimitRemaining = tx.RateLimitRemaining,
                        ReachedOpenApiBackend = tx.ReachedOpenApiBackend,
                        OutcomeSummary = summary
                    });
                }
                catch (Exception ex)
                {
                    report.Probes.Add(new NapixProbeResult
                    {
                        Name = spec.Name,
                        Endpoint = $"{spec.BasePath}/{spec.Action}",
                        HttpStatus = 0,
                        IsSuccess = false,
                        OutcomeSummary = $"Transport error: {ex.Message}"
                    });
                }
            }

            report.GatewayOverviewOk = report.Probes.Count > 0 && report.Probes[0].IsSuccess;
            report.DistrictMastersOk = report.Probes.Count > 1 && report.Probes[1].IsSuccess;
            report.HighCourtCisOk = report.Probes.Count > 2 && report.Probes[2].IsSuccess;
            report.DistrictCisOk = report.Probes.Skip(3).Any(p => p.IsSuccess);

            if (report.DistrictCisOk)
            {
                report.Diagnosis = "All NAPIX tiers including District Court CIS endpoints are operational.";
            }
            else if (report.GatewayOverviewOk && report.HighCourtCisOk)
            {
                var dcSample = report.Probes.Skip(3).FirstOrDefault();
                report.Diagnosis = $"NAPIX Gateway and High Court CIS are working (HTTP 200), but upstream eCourts PHP backend returned HTTP {dcSample?.HttpStatus} ({dcSample?.OutcomeSummary}) for dept_id '{cfg.DeptId}' across all District CIS/establishment endpoints.";
            }
            else
            {
                report.Diagnosis = "Gateway or authentication failure detected across multiple NAPIX tiers. Inspect individual probe rows below.";
            }

            var sb = new StringBuilder();
            string maskedClientId = cfg.ApiKey.Length > 8 ? $"{cfg.ApiKey[..4]}...{cfg.ApiKey[^4..]}" : "(masked)";
            sb.AppendLine($"Subject: eCourts NAPIX District Court CIS 600 INVALID for dept_id '{cfg.DeptId}'");
            sb.AppendLine($"Timestamp (UTC): {report.TestedAtUtc}");
            sb.AppendLine($"Module Tested: {report.Module} | ClientId: {maskedClientId} | Gateway: {cfg.GatewayUrl}");
            sb.AppendLine("Observed Probe Results:");
            foreach (var p in report.Probes)
            {
                sb.AppendLine($"- {p.Endpoint}: HTTP {p.HttpStatus} | TxId={p.GlobalTransactionId} | X-PHP={p.PhpResponseCode} | RateRem={p.RateLimitRemaining} | Result={p.OutcomeSummary}");
            }
            if (!report.DistrictCisOk)
            {
                sb.AppendLine("Note: OAuth, overview, District state/complex masters, and High Court CIS succeed with HTTP 200 while all District CIS establishment/CNR endpoints return upstream X-PHP-Response-Code: 400 (600 INVALID) even for manual sample MHAU010092312018.");
            }
            report.EscalationReportText = sb.ToString().TrimEnd();
            return report;
        }

        private static bool HasPayloadErrorStatus(byte[] rawBytes, ModuleNapixConfig cfg)
        {
            if (rawBytes.Length == 0) return true;
            string raw = Encoding.UTF8.GetString(rawBytes).Trim();
            if (string.IsNullOrEmpty(raw) || raw == "{}" || raw == "[]" || raw.StartsWith("Array", StringComparison.OrdinalIgnoreCase))
                return true;

            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                return IsTopLevelErrorObject(doc.RootElement, cfg);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsTopLevelErrorObject(JsonElement root, ModuleNapixConfig cfg)
        {
            if (root.TryGetProperty("httpCode", out var hc))
            {
                string code = hc.GetString() ?? hc.GetRawText();
                if (!string.IsNullOrEmpty(code) && code != "200") return true;
            }

            if (root.TryGetProperty("status_code", out var sc))
            {
                string code = sc.GetString() ?? sc.GetRawText();
                if (!string.IsNullOrEmpty(code) && code != "200" && code != "1") return true;
            }

            if (root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
            {
                string val = st.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(val) && !val.StartsWith("{") && val.Length >= 16)
                {
                    string dec = AesDecrypt(val, cfg.AuthKey, cfg.IV);
                    if (!string.IsNullOrWhiteSpace(dec)) val = dec;
                }

                if (val.StartsWith("{"))
                {
                    try
                    {
                        using var inner = JsonDocument.Parse(val);
                        if (inner.RootElement.ValueKind == JsonValueKind.Object)
                            return IsTopLevelErrorObject(inner.RootElement, cfg);
                    }
                    catch { }
                }

                string upper = val.ToUpperInvariant();
                if (upper.Contains("INVALID") || upper.Contains("RECORD_NOT_FOUND") ||
                    upper.Contains("RECORD NOT FOUND") || upper.Contains("NO DATA") ||
                    upper.Contains("626") || upper.Contains("628") || upper.Contains("600"))
                    return true;
            }

            if (root.TryGetProperty("response_str", out var rs) && rs.ValueKind == JsonValueKind.String)
            {
                string dec = AesDecrypt(rs.GetString() ?? "", cfg.AuthKey, cfg.IV);
                if (!string.IsNullOrWhiteSpace(dec) && dec.TrimStart().StartsWith("{"))
                {
                    try
                    {
                        using var inner = JsonDocument.Parse(dec);
                        if (inner.RootElement.ValueKind == JsonValueKind.Object)
                            return IsTopLevelErrorObject(inner.RootElement, cfg);
                    }
                    catch { }
                }
            }

            return false;
        }

        private static string ExtractDiagnosticOutcome(byte[] rawBytes, ModuleNapixConfig cfg, bool isSuccess)
        {
            if (rawBytes.Length == 0) return isSuccess ? "200 OK (empty body)" : "Empty error body";
            string raw = Encoding.UTF8.GetString(rawBytes).Trim();
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                    {
                        string dec = AesDecrypt(st.GetString() ?? "", cfg.AuthKey, cfg.IV);
                        if (!string.IsNullOrWhiteSpace(dec))
                            return dec.Length > 140 ? dec[..140] : dec;
                    }
                    if (doc.RootElement.TryGetProperty("response_str", out var rs) && rs.ValueKind == JsonValueKind.String)
                    {
                        string dec = AesDecrypt(rs.GetString() ?? "", cfg.AuthKey, cfg.IV);
                        if (!string.IsNullOrWhiteSpace(dec))
                            return dec.Length > 140 ? dec[..140] + "..." : dec;
                    }
                }
            }
            catch { }
            return raw.Length > 140 ? raw[..140] + "..." : raw;
        }

        public Task<JsonElement?> QueryApiAsync(string endpointBasePath, string endpointAction, string pipeParameters, string module = "MVC") =>
            QueryApiAsync(endpointBasePath, endpointAction, pipeParameters, module, CancellationToken.None);

        public async Task<JsonElement?> QueryApiAsync(string endpointBasePath, string endpointAction, string pipeParameters, string module, CancellationToken cancellationToken)
        {
            string norm = NapixQuotaService.NormalizeModule(module);
            string? cnrHint = ExtractCnrHintFromParams(pipeParameters);
            try
            {
                var tx = await SendNapixRawAsync(endpointBasePath, endpointAction, pipeParameters, module, cancellationToken);
                if (tx == null) return null;

                var statusCode = tx.StatusCode;
                var isSuccess = tx.IsSuccess;
                var rawBytes = tx.RawBytes;
                var cfg = tx.Config;
                string jsonResp = rawBytes.Length > 0 ? Encoding.UTF8.GetString(rawBytes) : string.Empty;

                if (!isSuccess)
                {
                    _logger.LogWarning($"NAPIX API call to {endpointBasePath}/{endpointAction} ({norm}) status: {statusCode}. Body: {jsonResp}");

                    string decryptedErr = "";
                    if (!string.IsNullOrWhiteSpace(jsonResp))
                    {
                        try
                        {
                            using var errDoc = JsonDocument.Parse(jsonResp);
                            if (errDoc.RootElement.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String)
                            {
                                decryptedErr = AesDecrypt(stEl.GetString() ?? "", cfg.AuthKey, cfg.IV);
                            }
                        }
                        catch { }
                    }

                    if (decryptedErr.Contains("626") || decryptedErr.Contains("INVALID_TOKEN") || jsonResp.Contains("626"))
                    {
                        SetError(norm, cnrHint, $"626 (INVALID_TOKEN): eCourts CIS backend rejected request token for dept_id '{cfg.DeptId}'.");
                    }
                    else if (jsonResp.Contains("URL Open error") || jsonResp.Contains("Could not connect to endpoint"))
                    {
                        SetError(norm, cnrHint, "500 (GATEWAY_BACKEND_OFFLINE): NAPIX Gateway could not connect to eCourts CIS backend server at NIC (URL Open error).");
                    }
                    else if (statusCode == System.Net.HttpStatusCode.InternalServerError)
                    {
                        SetError(norm, cnrHint, $"500 (GATEWAY_ERROR): {jsonResp}");
                    }
                    else if (statusCode == System.Net.HttpStatusCode.Unauthorized || statusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        SetError(norm, cnrHint, $"{(int)statusCode} ({statusCode.ToString().ToUpperInvariant()}): NAPIX Gateway rejected OAuth token or subscription.");
                    }
                    else if (statusCode == System.Net.HttpStatusCode.BadRequest)
                    {
                        string rawErr = !string.IsNullOrEmpty(decryptedErr) ? decryptedErr : jsonResp;
                        if (rawErr.Contains("INVALID_CNR", StringComparison.OrdinalIgnoreCase))
                        {
                            SetError(norm, cnrHint, FormatInvalidCnrError(cnrHint));
                        }
                        else if (rawErr.Contains("\"600\"", StringComparison.OrdinalIgnoreCase) || rawErr.Contains("600", StringComparison.OrdinalIgnoreCase))
                        {
                            SetError(norm, cnrHint, FormatGateway600InvalidError(cfg.DeptId, cnrHint, "INVALID", tx.GlobalTransactionId));
                        }
                        else
                        {
                            SetError(norm, cnrHint, $"400 (BAD_REQUEST): {rawErr}");
                        }
                    }
                    else
                    {
                        var txMatch = System.Text.RegularExpressions.Regex.Match(jsonResp, @"_event_transid\s*=\s*'([^']+)'");
                        string refId = txMatch.Success
                            ? txMatch.Groups[1].Value
                            : (!string.IsNullOrWhiteSpace(tx.GlobalTransactionId) ? tx.GlobalTransactionId : string.Empty);
                        string txRef = !string.IsNullOrEmpty(refId) ? $" (Ref: {refId})" : string.Empty;
                        SetError(norm, cnrHint, $"{(int)statusCode} ({statusCode}){txRef}: {jsonResp}");
                        if (jsonResp.TrimStart().StartsWith("<", StringComparison.Ordinal)) return null;
                    }
                }

                if (string.IsNullOrWhiteSpace(jsonResp)) return null;

                if (jsonResp.TrimStart().StartsWith("Array", StringComparison.OrdinalIgnoreCase))
                {
                    var codeMatch = System.Text.RegularExpressions.Regex.Match(jsonResp, @"\[status_code\]\s*=>\s*([^\s\]]+)");
                    var statusMatch = System.Text.RegularExpressions.Regex.Match(jsonResp, @"\[status\]\s*=>\s*([^\s\]]+)");
                    string arrStatusCode = codeMatch.Success ? codeMatch.Groups[1].Value : "626";
                    string statusText = statusMatch.Success ? statusMatch.Groups[1].Value : "INVALID_TOKEN";
                    string syntheticJson = $"{{\"status_code\":\"{arrStatusCode}\",\"status\":\"{statusText}\"}}";
                    _logger.LogWarning($"NAPIX API returned PHP Array response for {endpointBasePath}/{endpointAction} ({norm}): parsed as {syntheticJson}");
                    using var tempDoc = JsonDocument.Parse(syntheticJson);
                    return tempDoc.RootElement.Clone();
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(jsonResp);
                }
                catch (System.Text.Json.JsonException)
                {
                    _logger.LogWarning($"Failed to parse NAPIX response as JSON for {endpointBasePath}/{endpointAction} ({norm}). Raw response: {jsonResp}");
                    return null;
                }

                using (doc)
                {
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("response_str", out var respProp) && respProp.ValueKind == JsonValueKind.String)
                        {
                            string valStr = respProp.GetString() ?? "";
                            if (!string.IsNullOrEmpty(valStr))
                            {
                                try
                                {
                                    string decryptedJson = AesDecrypt(valStr, cfg.AuthKey, cfg.IV);
                                    string? responseToken = doc.RootElement.TryGetProperty("response_token", out var rtProp) && rtProp.ValueKind == JsonValueKind.String
                                        ? rtProp.GetString()
                                        : null;

                                    bool strictHmac = _config.GetValue<bool>("eCourts:StrictResponseHmacVerification", false);
                                    if (!string.IsNullOrWhiteSpace(responseToken))
                                    {
                                        bool hmacOk = VerifyResponseHmacSection135(decryptedJson, responseToken, cfg.HmacKey);
                                        if (!hmacOk)
                                        {
                                            _logger.LogWarning("[NAPIX] Section 13.5 response_token HMAC mismatch on {Endpoint}/{Action} ({Module}).", endpointBasePath, endpointAction, norm);
                                            if (strictHmac)
                                            {
                                                SetError(norm, cnrHint, "Response HMAC verification failed (Section 13.5).");
                                                return null;
                                            }
                                        }
                                    }

                                    _logger.LogInformation($"[NAPIX] Decrypted response_str from {endpointBasePath}/{endpointAction} ({norm}): {decryptedJson.Substring(0, Math.Min(500, decryptedJson.Length))}");
                                    return JsonDocument.Parse(decryptedJson).RootElement.Clone();
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, $"[NAPIX] Failed to decrypt response_str from {endpointBasePath}/{endpointAction} ({norm})");
                                }
                            }
                        }

                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Name.Equals("httpCode", StringComparison.OrdinalIgnoreCase) ||
                                prop.Name.Equals("httpMessage", StringComparison.OrdinalIgnoreCase) ||
                                prop.Name.Equals("moreInformation", StringComparison.OrdinalIgnoreCase))
                                continue;

                            if (prop.Value.ValueKind == JsonValueKind.String)
                            {
                                string valStr = prop.Value.GetString() ?? "";
                                if (!string.IsNullOrEmpty(valStr) && valStr.Length > 20)
                                {
                                    try
                                    {
                                        string decryptedJson = AesDecrypt(valStr, cfg.AuthKey, cfg.IV);
                                        if (!string.IsNullOrWhiteSpace(decryptedJson))
                                        {
                                            string trimmed = decryptedJson.TrimStart();
                                            if (trimmed.StartsWith("{") || trimmed.StartsWith("["))
                                            {
                                                _logger.LogInformation($"[NAPIX] Decrypted property '{prop.Name}' from {endpointBasePath}/{endpointAction} ({norm}): {decryptedJson.Substring(0, Math.Min(500, decryptedJson.Length))}");
                                                return JsonDocument.Parse(decryptedJson).RootElement.Clone();
                                            }
                                            else
                                            {
                                                _logger.LogInformation($"[NAPIX] Decrypted property '{prop.Name}' as plain text from {endpointBasePath}/{endpointAction} ({norm}): {decryptedJson}");
                                                using var tempDoc = JsonDocument.Parse($"{{\"status\": \"{decryptedJson.Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ")}\"}}");
                                                return tempDoc.RootElement.Clone();
                                            }
                                        }
                                    }
                                    catch { }
                                }
                            }
                        }
                    }

                    if (!isSuccess) return null;

                    return doc.RootElement.Clone();
                }
            }
            catch (OperationCanceledException)
            {
                SetError(norm, cnrHint, "Request cancelled or timed out waiting for e-Courts NAPIX Gateway.");
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Exception in NAPIX API query ({norm}): {endpointBasePath}/{endpointAction}");
                return null;
            }
        }

        private static JsonElement? ExtractCaseFromCurrentStatus(JsonElement root, string cnr)
        {
            if (root.ValueKind == JsonValueKind.Object)
            {
                // If it's already an unnested case object with cino
                if (root.TryGetProperty("cino", out var cinoProp) && !string.IsNullOrWhiteSpace(cinoProp.GetString()))
                {
                    return root;
                }

                // Check nested case1, case2, ... or data properties
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        if (prop.Value.TryGetProperty("cino", out var childCino))
                        {
                            string? cinoVal = childCino.GetString();
                            if (string.Equals(cinoVal, cnr, StringComparison.OrdinalIgnoreCase))
                            {
                                return prop.Value;
                            }
                        }
                    }
                }

                // If no exact cino match found, but there's a "case1" property, return that
                if (root.TryGetProperty("case1", out var case1) && case1.ValueKind == JsonValueKind.Object)
                {
                    return case1;
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("cino", out var itemCino))
                    {
                        if (string.Equals(itemCino.GetString(), cnr, StringComparison.OrdinalIgnoreCase))
                        {
                            return item;
                        }
                    }
                }
                if (root.GetArrayLength() > 0 && root[0].ValueKind == JsonValueKind.Object)
                {
                    return root[0];
                }
            }

            return root;
        }

        public async Task<JsonElement?> GetCurrentStatusAsync(string cnr, bool isHighCourt = false, string module = "MVC")
        {
            if (string.IsNullOrWhiteSpace(cnr)) return null;
            string clean = System.Text.RegularExpressions.Regex.Replace(cnr.Trim(), @"[^A-Za-z0-9]", "").ToUpperInvariant();
            if (clean.Length != 16) return null;

            isHighCourt = IsDefinitiveHighCourtCnr(clean);
            string basePath = isHighCourt ? "hc-current-status-api" : "dc-current-status-api";
            var root = await QueryApiAsync(basePath, "currentStatus", $"cino={clean}", module: module);
            if (!root.HasValue || IsErrorJson(root.Value, NapixQuotaService.NormalizeModule(module), clean))
            {
                return null;
            }
            return ExtractCaseFromCurrentStatus(root.Value, clean)?.Clone();
        }

        public async Task<JsonElement?> GetStatesAsync(bool isHighCourt = false, string module = "MVC")
        {
            if (isHighCourt)
            {
                return await QueryApiAsync("hc-state-api", "state", "", module: module);
            }
            return await QueryApiAsync("dc-state-api", "state", "", module: module);
        }

        public async Task<JsonElement?> GetDistrictsAsync(string stateCode, bool isHighCourt = false, string module = "MVC")
        {
            string paramsStr = $"state_code={stateCode}";
            if (isHighCourt)
            {
                return await QueryApiAsync("hc-district-api", "district", paramsStr, module: module);
            }
            return await QueryApiAsync("dc-district-api", "district", paramsStr, module: module);
        }

        public async Task<JsonElement?> GetCourtComplexesAsync(string stateCode, string distCode, string module = "MVC")
        {
            string paramsStr = $"state_code={stateCode}|dist_code={distCode}";
            return await QueryApiAsync("dc-court-complex-api", "courtComplex", paramsStr, module: module);
        }

        public async Task<JsonElement?> GetHighCourtBenchesAsync(string stateCode, string module = "MVC")
        {
            string paramsStr = $"state_code={stateCode}";
            return await QueryApiAsync("hc-bench-master-api", "bench", paramsStr, module: module);
        }

        public async Task<JsonElement?> GetCaseTypesAsync(string? estCode, bool isHighCourt = false, string? stateCode = null, string? distCode = null, string? type = "all", string module = "MVC")
        {
            if (isHighCourt)
            {
                var pList = new List<string>();
                if (!string.IsNullOrWhiteSpace(estCode)) pList.Add($"est_code={estCode.Trim()}");
                if (!string.IsNullOrWhiteSpace(stateCode)) pList.Add($"state_code={stateCode.Trim()}");
                return await QueryApiAsync("hc-case-type-master-api", "casetypemaster", string.Join("|", pList), module: module);
            }
            else
            {
                // Official NAPIX 1.3 §10.2: dc-casetype-master-api/casetypeMaster accepts ONLY est_code={est_code}
                var pList = new List<string>();
                if (!string.IsNullOrWhiteSpace(estCode))
                {
                    pList.Add($"est_code={estCode.Trim()}");
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(stateCode)) pList.Add($"state_code={stateCode.Trim()}");
                    if (!string.IsNullOrWhiteSpace(distCode)) pList.Add($"dist_code={distCode.Trim()}");
                    if (!string.IsNullOrWhiteSpace(type)) pList.Add($"type={type.Trim()}");
                }
                string paramsStr = string.Join("|", pList);

                return await QueryApiAsync("dc-casetype-master-api", "casetypeMaster", paramsStr, module: module);
            }
        }

        public async Task<string?> DiscoverCnrAsync(string estCode, string caseType, string regNo, string regYear, bool isHighCourt = false, string module = "MVC")
        {
            string basePath = isHighCourt ? "hc-case-search-api" : "dc-case-number-api";
            string action   = isHighCourt ? "casesearch"        : "caseSearch";

            var codesToTry = new List<string>();
            if (!string.IsNullOrWhiteSpace(caseType) &&
                !caseType.Equals("Pending", StringComparison.OrdinalIgnoreCase) &&
                !caseType.Equals("Disposed", StringComparison.OrdinalIgnoreCase) &&
                !caseType.Equals("Active", StringComparison.OrdinalIgnoreCase) &&
                !caseType.Equals("Closed", StringComparison.OrdinalIgnoreCase))
            {
                codesToTry.Add(caseType.Trim());
            }

            if (isHighCourt)
            {
                var typesElement = await GetCaseTypesAsync(estCode, true, null, null, null, module: module);
                if (typesElement.HasValue && typesElement.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in typesElement.Value.EnumerateArray())
                    {
                        if (c.TryGetProperty("type_name", out var tName) && c.TryGetProperty("case_type", out var tCode))
                        {
                            string name = tName.GetString() ?? "";
                            if (name.Contains("MFA", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("MV",  StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("MOTOR", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("WRIT", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("WP", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("WA", StringComparison.OrdinalIgnoreCase))
                            {
                                string tc = tCode.GetString() ?? "";
                                if (!string.IsNullOrEmpty(tc) && !codesToTry.Contains(tc))
                                    codesToTry.Add(tc);
                            }
                        }
                    }
                }

                foreach (var fb in new[] { "MFA", "WP", "WA", "47", "83", "MFA-MV" })
                    if (!codesToTry.Contains(fb)) codesToTry.Add(fb);
            }
            else
            {
                foreach (var fb in new[] { "47", "83", "MVC", "ID", "LCA", "EP", "MVD", "101" })
                    if (!codesToTry.Contains(fb)) codesToTry.Add(fb);
            }

            string norm = NapixQuotaService.NormalizeModule(module);
            foreach (var code in codesToTry)
            {
                if (string.IsNullOrWhiteSpace(code)) continue;

                string paramsStr = $"est_code={estCode.Trim()}|case_type={code.Trim()}|reg_no={regNo.Trim()}|reg_year={regYear.Trim()}";
                _logger.LogDebug($"[DiscoverCNR] Trying: {basePath}/{action} params={paramsStr} module={module}");
                var result = await QueryApiAsync(basePath, action, paramsStr, module: module);

                string? foundCnr = ExtractCnrFromElement(result);
                if (!string.IsNullOrEmpty(foundCnr))
                    return foundCnr;

                // Stop trying fallback case-type codes if gateway rejected access/token
                if (result.HasValue) IsErrorJson(result.Value, norm);
                string? lastErr = GetLastModuleError(norm);
                if (!string.IsNullOrEmpty(lastErr) &&
                    (lastErr.Contains("NAPIX_DC_GATEWAY_INVALID", StringComparison.OrdinalIgnoreCase) ||
                     lastErr.Contains("626", StringComparison.OrdinalIgnoreCase)))
                {
                    break;
                }
            }

            return null;
        }

        public async Task<string?> DiscoverCnrByFirAsync(string estCode, string policeStationCode, string firNo, string firYear, string module = "MVC")
        {
            if (string.IsNullOrWhiteSpace(estCode) || string.IsNullOrWhiteSpace(firNo) || string.IsNullOrWhiteSpace(firYear))
                return null;

            try
            {
                string norm = NapixQuotaService.NormalizeModule(module);
                string psCode = string.IsNullOrWhiteSpace(policeStationCode) ? "1" : policeStationCode.Trim();
                string paramsStr = $"est_code={estCode.Trim()}|police_station_code={psCode}|fir_no={firNo.Trim()}|fir_year={firYear.Trim()}";
                _logger.LogInformation("[DiscoverCnrByFir] Querying dc-fir-number/firNumber: {Params} ({Module})", paramsStr, module);

                // Official NAPIX 1.3 §5.9 endpoint: dc-fir-number/firNumber
                var result = await QueryApiAsync("dc-fir-number", "firNumber", paramsStr, module: module);
                if (result.HasValue && !IsErrorJson(result.Value, norm))
                {
                    return ExtractCnrFromElement(result);
                }

                string? lastErr = GetLastModuleError(norm);
                if (!string.IsNullOrEmpty(lastErr) &&
                    (lastErr.Contains("NAPIX_DC_GATEWAY_INVALID", StringComparison.OrdinalIgnoreCase) ||
                     lastErr.Contains("626", StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }

                result = await QueryApiAsync("dc-fir-number-api", "firNumber", paramsStr, module: module);
                return ExtractCnrFromElement(result);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[DiscoverCnrByFir] Exception querying FIR number for {FirNo}/{FirYear} ({Module})", firNo, firYear, module);
                return null;
            }
        }

        public async Task<string?> DiscoverCnrByPartyNameAsync(string estCode, string partyName, string regYear, string pendDisp = "P", bool isHighCourt = false, string module = "MVC")
        {
            if (string.IsNullOrWhiteSpace(estCode) || string.IsNullOrWhiteSpace(partyName))
                return null;

            try
            {
                string basePath = isHighCourt ? "hc-party-name-api" : "dc-party-name-api";
                string action   = isHighCourt ? "partyname"        : "partyName";
                string y = string.IsNullOrWhiteSpace(regYear) ? DateTime.Today.Year.ToString() : regYear.Trim();
                string p = string.IsNullOrWhiteSpace(pendDisp) ? "P" : pendDisp.Trim();
                string cleanParty = partyName.Replace("|", " ").Replace("\r", "").Replace("\n", "").Trim();
                while (cleanParty.Contains("  ")) cleanParty = cleanParty.Replace("  ", " ");

                if (cleanParty.Length < 3)
                {
                    _logger.LogWarning("[DiscoverCnrByParty] Litigant name '{Party}' has fewer than 3 characters required by eCourts API. Skipping.", cleanParty);
                    return null;
                }

                // Official eCourts v1.3 §5.8 and High Court v1.0 §6.7:
                // request_str = encrypted(est_code=value|pend_disp=value|litigant_name=value|reg_year=value)
                string paramsStr = $"est_code={estCode.Trim()}|pend_disp={p}|litigant_name={cleanParty}|reg_year={y}";

                _logger.LogInformation("[DiscoverCnrByParty] Querying {Base}/{Action}: {Params} ({Module})", basePath, action, paramsStr, module);

                var result = await QueryApiAsync(basePath, action, paramsStr, module: module);
                string? cnr = ExtractCnrFromElement(result);
                if (!string.IsNullOrEmpty(cnr)) return cnr;

                return null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[DiscoverCnrByParty] Exception querying party name for {Party} ({Module})", partyName, module);
                return null;
            }
        }

        public async Task<List<MVCCaseManagement.Models.PartyCaseSearchResultItem>> SearchCasesByPartyNameAsync(string estCode, string partyName, string regYear, string pendDisp = "P", bool isHighCourt = true, string module = "MVC")
        {
            var list = new List<MVCCaseManagement.Models.PartyCaseSearchResultItem>();
            if (string.IsNullOrWhiteSpace(estCode) || string.IsNullOrWhiteSpace(partyName))
                return list;

            try
            {
                string basePath = isHighCourt ? "hc-party-name-api" : "dc-party-name-api";
                string action   = isHighCourt ? "partyname"        : "partyName";
                string y = string.IsNullOrWhiteSpace(regYear) ? DateTime.Today.Year.ToString() : regYear.Trim();
                string p = string.IsNullOrWhiteSpace(pendDisp) ? "P" : pendDisp.Trim();
                string cleanParty = partyName.Replace("|", " ").Replace("\r", "").Replace("\n", "").Trim();
                while (cleanParty.Contains("  ")) cleanParty = cleanParty.Replace("  ", " ");

                if (cleanParty.Length < 3)
                {
                    _logger.LogWarning("[SearchCasesByPartyName] Litigant name '{Party}' has fewer than 3 characters required by eCourts API. Skipping.", cleanParty);
                    return list;
                }

                string partyCacheKey = $"napix_party_cache_{estCode.Trim()}_{cleanParty}_{y}_{p}_{isHighCourt}".ToUpperInvariant();
                if (_cache.TryGetValue(partyCacheKey, out List<MVCCaseManagement.Models.PartyCaseSearchResultItem>? cachedResults) && cachedResults != null)
                {
                    return cachedResults;
                }

                // Official eCourts v1.3 §5.8 and High Court v1.0 §6.7:
                // request_str = encrypted(est_code=value|pend_disp=value|litigant_name=value|reg_year=value)
                // Note: Raw string with spaces is AES encrypted; do NOT percent-encode which triggers 610 INVALID_LITIGANT_NAME.
                string paramsStr = $"est_code={estCode.Trim()}|pend_disp={p}|litigant_name={cleanParty}|reg_year={y}";

                _logger.LogInformation("[SearchCasesByPartyName] Querying {Base}/{Action}: {Params} ({Module})", basePath, action, paramsStr, module);

                var result = await QueryApiAsync(basePath, action, paramsStr, module: module);
                if (!result.HasValue || IsErrorJson(result.Value, module))
                    return list;

                var root = result.Value;
                string estName = "";
                if (root.TryGetProperty("establishment_name", out var estEl) && estEl.ValueKind == JsonValueKind.String)
                {
                    estName = estEl.GetString() ?? "";
                }

                string benchName = estCode.ToUpperInvariant() switch
                {
                    "KAHC01" => "Principal Bench (Bengaluru)",
                    "KAHC02" => "Dharwad Bench",
                    "KAHC03" => "Kalaburagi Bench",
                    _ => (!string.IsNullOrEmpty(estName) ? estName : "High Court")
                };

                // Root can contain casenos (dictionary of case1, case2, ...)
                JsonElement casesContainer = root;
                if (root.TryGetProperty("casenos", out var cnEl))
                {
                    casesContainer = cnEl;
                }
                else if (root.TryGetProperty("case_details", out var cdEl))
                {
                    casesContainer = cdEl;
                }

                if (casesContainer.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in casesContainer.EnumerateObject())
                    {
                        var caseObj = prop.Value;
                        if (caseObj.ValueKind == JsonValueKind.Object)
                        {
                            var item = ParsePartyCaseItem(caseObj, estCode, estName, benchName);
                            if (item != null) list.Add(item);
                        }
                    }
                }
                else if (casesContainer.ValueKind == JsonValueKind.Array)
                {
                    foreach (var caseObj in casesContainer.EnumerateArray())
                    {
                        if (caseObj.ValueKind == JsonValueKind.Object)
                        {
                            var item = ParsePartyCaseItem(caseObj, estCode, estName, benchName);
                            if (item != null) list.Add(item);
                        }
                    }
                }

                // Cache positive results for 45 mins; memoize negative / empty results for 30 mins to conserve NAPIX daily quota
                _cache.Set(partyCacheKey, list, list.Count > 0 ? TimeSpan.FromMinutes(45) : TimeSpan.FromMinutes(30));
                return list;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[SearchCasesByPartyName] Exception querying party name for {Party} ({Module})", partyName, module);
                return list;
            }
        }

        public async Task<List<MVCCaseManagement.Models.PartyCaseSearchResultItem>> SearchNwkrtcMultiAliasAsync(
            string estCode, string regYear, string pendDisp = "P", bool isHighCourt = true, List<string>? customAliases = null, string module = "MVC")
        {
            var aliases = (customAliases != null && customAliases.Count > 0)
                ? customAliases
                : NwkrtcPartyMatcher.GetDefaultSearchAliases(estCode);

            var combined = new List<MVCCaseManagement.Models.PartyCaseSearchResultItem>();
            var seenCnrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenRegs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var syncLock = new object();

            var tasks = aliases.Select(async alias =>
            {
                try
                {
                    var items = await SearchCasesByPartyNameAsync(estCode, alias, regYear, pendDisp, isHighCourt, module);
                    if (items != null && items.Count > 0)
                    {
                        lock (syncLock)
                        {
                            foreach (var item in items)
                            {
                                string cnrKey = !string.IsNullOrWhiteSpace(item.CNRNumber) ? item.CNRNumber.Trim() : "";
                                string regKey = $"{item.CaseType}_{item.RegNumber}_{item.RegYear}".Trim();

                                if (!string.IsNullOrEmpty(cnrKey) && seenCnrs.Contains(cnrKey))
                                    continue;

                                if (!string.IsNullOrEmpty(regKey) && regKey != "__" && seenRegs.Contains(regKey))
                                    continue;

                                if (!string.IsNullOrEmpty(cnrKey)) seenCnrs.Add(cnrKey);
                                if (!string.IsNullOrEmpty(regKey) && regKey != "__") seenRegs.Add(regKey);

                                combined.Add(item);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[SearchNwkrtcMultiAliasAsync] Error querying alias {Alias}", alias);
                }
            });

            await Task.WhenAll(tasks);
            return combined;
        }

        private static MVCCaseManagement.Models.PartyCaseSearchResultItem? ParsePartyCaseItem(JsonElement caseObj, string estCode, string estName, string benchName)
        {
            string cnr = GetPartyCaseProp(caseObj, "cino", "cnr", "cnr_number", "cnrNo") ?? "";
            string typeName = GetPartyCaseProp(caseObj, "type_name", "case_type", "type") ?? "";
            string regNo = GetPartyCaseProp(caseObj, "reg_no", "case_no", "regNumber") ?? "";
            string regYr = GetPartyCaseProp(caseObj, "reg_year", "case_year", "year") ?? "";
            string petName = GetPartyCaseProp(caseObj, "pet_name", "petitioner", "party1") ?? "";
            string resName = GetPartyCaseProp(caseObj, "res_name", "respondent", "party2") ?? "";

            if (string.IsNullOrEmpty(cnr) && string.IsNullOrEmpty(regNo)) return null;

            // Extract hearing date, court hall, and case stage if present in gateway response
            string? nextDateRaw = GetPartyCaseProp(caseObj, "next_hearing_date", "next_date", "hearing_date", "date_next_list", "dt_next_hearing", "business_date");
            DateTime? parsedHearingDate = null;
            if (!string.IsNullOrWhiteSpace(nextDateRaw))
            {
                if (DateTime.TryParseExact(nextDateRaw.Trim(), new[] { "dd-MM-yyyy", "yyyy-MM-dd", "d-M-yyyy", "d/M/yyyy", "dd/MM/yyyy", "yyyy/MM/dd" },
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dtOut))
                {
                    parsedHearingDate = dtOut;
                }
                else if (DateTime.TryParse(nextDateRaw.Trim(), out var dtAny))
                {
                    parsedHearingDate = dtAny;
                }

                if (parsedHearingDate.HasValue && (parsedHearingDate.Value.Year < 2000 || parsedHearingDate.Value.Year > 2050))
                {
                    parsedHearingDate = null;
                }
            }

            string? stage = GetPartyCaseProp(caseObj, "purpose_name", "stage", "case_stage", "purpose", "next_purpose");
            string? courtHall = GetPartyCaseProp(caseObj, "court_no", "court_hall", "court_no_judge", "bench_name", "judge_name");
            // IsListedToday is computed dynamically per targetDate in ECourtsController
            bool isListedToday = false;

            // Use NwkrtcPartyMatcher for rigorous multi-designation role detection
            var roleResult = NwkrtcPartyMatcher.DetectRole(petName, resName);
            string role = roleResult.Role;

            return new MVCCaseManagement.Models.PartyCaseSearchResultItem
            {
                CNRNumber = cnr,
                CaseType = typeName,
                RegNumber = regNo,
                RegYear = regYr,
                PetitionerName = petName,
                RespondentName = resName,
                NwkrtcRole = role,
                MatchedDesignation = roleResult.MatchedDesignation,
                EstablishmentName = estName,
                HighCourtBench = benchName,
                NextHearingDate = parsedHearingDate,
                CaseStage = stage,
                CourtHall = courtHall,
                IsListedToday = isListedToday
            };
        }

        private static string? GetPartyCaseProp(JsonElement el, params string[] propertyNames)
        {
            foreach (var name in propertyNames)
            {
                if (el.TryGetProperty(name, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.String)
                    {
                        var s = prop.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
                    }
                    else if (prop.ValueKind == JsonValueKind.Number)
                    {
                        return prop.ToString();
                    }
                }
            }
            return null;
        }

        private static string? ExtractCnrFromElement(JsonElement? element)
        {
            if (!element.HasValue) return null;

            var root = element.Value;

            // ── If root is an Array, recurse into each item
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                {
                    var found = ExtractCnrFromElement(item);
                    if (!string.IsNullOrEmpty(found)) return found;
                }
                return null;
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                // Check direct CNR-like properties
                string[] cnrKeys = new[] { "cino", "cnr", "cnr_number", "cnrNo", "cino_no", "case_cino", "filing_no" };
                foreach (var key in cnrKeys)
                {
                    if (root.TryGetProperty(key, out var prop))
                    {
                        var val = prop.GetString();
                        // CNRs are typically 16 alphanumeric chars; tolerate minor variance
                        if (!string.IsNullOrWhiteSpace(val) && val.Length >= 12)
                            return val.Trim();
                    }
                }

                // Check nested arrays by common key names
                string[] arrayKeys = new[] { "casenos", "cases", "casetype", "data", "results", "caseList", "caseDetails" };
                foreach (var aKey in arrayKeys)
                {
                    if (root.TryGetProperty(aKey, out var arrProp))
                    {
                        if (arrProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in arrProp.EnumerateArray())
                            {
                                var found = ExtractCnrFromElement(item);
                                if (!string.IsNullOrEmpty(found)) return found;
                            }
                        }
                        else if (arrProp.ValueKind == JsonValueKind.Object)
                        {
                            var found = ExtractCnrFromElement(arrProp);
                            if (!string.IsNullOrEmpty(found)) return found;
                        }
                    }
                }
            }

            return null;
        }

        public Task<JsonElement?> GetCnrDetailsAsync(string cnrNumber, bool isHighCourt = false, string module = "MVC") =>
            GetCnrDetailsAsync(cnrNumber, isHighCourt, module, CancellationToken.None);

        public async Task<JsonElement?> GetCnrDetailsAsync(string cnrNumber, bool isHighCourt, string module, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(cnrNumber)) return null;

            string clean = System.Text.RegularExpressions.Regex.Replace(cnrNumber.Trim(), @"[^A-Za-z0-9]", "").ToUpperInvariant();
            if (clean.Length != 16)
            {
                _logger.LogWarning("[NAPIX] Skipping lookup: CNR '{Clean}' has {Length} characters. Valid eCourts CNR must be exactly 16 characters (e.g. KADW200035292024).", clean, clean.Length);
                return null;
            }

            // Strictly derive court tier from CNR so a District CNR never falls back to High Court endpoints (and vice versa).
            bool isDefinitiveHc = IsDefinitiveHighCourtCnr(clean);
            isHighCourt = isDefinitiveHc;

            string norm = NapixQuotaService.NormalizeModule(module);
            _lastModuleErrors.TryRemove(norm, out _);
            _lastCnrErrors.TryRemove($"{norm}:{clean}", out _);

            string basePath = isHighCourt ? "hc-cnr-api" : "dc-cnr-api";
            string action = isHighCourt ? "CNR" : "cnr";

            _logger.LogInformation("[NAPIX] Querying {Court} CNR API: {Base}/{Action} for {CNR} ({Module})",
                isHighCourt ? "High Court" : "District Court", basePath, action, clean, module);

            // Attempt 1: Query strictly with the requested module's own credentials
            var res = await QueryApiAsync(basePath, action, $"cino={clean}", module: module, cancellationToken);
            if (res.HasValue && !IsErrorJson(res.Value, norm, clean))
            {
                _logger.LogInformation("[NAPIX] Successfully fetched {Court} CNR details from {Base}/{Action} for {CNR}",
                    isHighCourt ? "High Court" : "District Court", basePath, action, clean);
                return res;
            }

            string? primaryError = _lastCnrErrors.TryGetValue($"{norm}:{clean}", out var pErr) ? pErr : GetLastModuleError(norm);

            // Do NOT retry authentication failures with unrelated module credentials unless explicitly authorized in config.
            bool allowCrossFallback = _config.GetValue<bool>("eCourts:AllowCrossModuleCredentialFallback", false);
            bool isAuthOrSubErr = primaryError != null &&
                                  (primaryError.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                                   primaryError.Contains("403", StringComparison.OrdinalIgnoreCase) ||
                                   primaryError.Contains("626", StringComparison.OrdinalIgnoreCase) ||
                                   primaryError.Contains("631", StringComparison.OrdinalIgnoreCase) ||
                                   primaryError.Contains("UNAUTHORIZED", StringComparison.OrdinalIgnoreCase));
            if (allowCrossFallback && isAuthOrSubErr &&
                !primaryError!.Contains("NAPIX_DC_GATEWAY_INVALID", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var altMod in new[] { "MVC", "Labour", "OtherCourts" })
                {
                    if (string.Equals(altMod, norm, StringComparison.OrdinalIgnoreCase)) continue;
                    _logger.LogInformation("[NAPIX] Authorized cross-module fallback: {OrigMod} attempt for {CNR} failed ({Err}); retrying with {AltMod}...",
                        norm, clean, primaryError, altMod);
                    var altRes = await QueryApiAsync(basePath, action, $"cino={clean}", module: altMod, cancellationToken);
                    if (altRes.HasValue && !IsErrorJson(altRes.Value, altMod, clean))
                    {
                        _logger.LogInformation("[NAPIX] Successfully fetched {Court} CNR details for {CNR} using {AltMod} credentials",
                            isHighCourt ? "High Court" : "District Court", clean, altMod);
                        return altRes;
                    }
                }
            }

            // Same-tier fallback for District Court CNRs: query dc-current-status-api/currentStatus
            // Skip duplicate call if dc-cnr-api already failed with gateway-wide 600 INVALID (NAPIX_DC_GATEWAY_INVALID)
            if (!cancellationToken.IsCancellationRequested &&
                !isHighCourt &&
                (string.IsNullOrWhiteSpace(primaryError) || !primaryError.Contains("NAPIX_DC_GATEWAY_INVALID", StringComparison.OrdinalIgnoreCase)))
            {
                var statusFallback = await QueryApiAsync("dc-current-status-api", "currentStatus", $"cino={clean}", module: module, cancellationToken);
                if (statusFallback.HasValue && !IsErrorJson(statusFallback.Value, norm, clean))
                {
                    var extracted = ExtractCaseFromCurrentStatus(statusFallback.Value, clean);
                    if (extracted.HasValue && !IsErrorJson(extracted.Value, norm, clean))
                    {
                        _logger.LogInformation("[NAPIX] Successfully fetched District Court CNR details via dc-current-status-api for {CNR}", clean);
                        return extracted.Value.Clone();
                    }
                }
            }

            // Preserve primary gateway error rather than letting secondary fallbacks overwrite it
            if (!string.IsNullOrWhiteSpace(primaryError))
            {
                SetError(norm, clean, primaryError);
            }

            _logger.LogWarning("[NAPIX] CNR lookup for {CNR} returned error/empty ({Error}).", clean, GetLastCnrError(clean, norm) ?? "Empty");
            return null;
        }

        public async Task<JsonElement?> GetCauselistAsync(string estCode, string courtNo, string causelistDate, string type = "civil", bool isHighCourt = false, string module = "MVC")
        {
            if (isHighCourt)
            {
                return await GetHighCourtCauselistDetailsAsync(estCode, courtNo, causelistDate, module: module);
            }
            else
            {
                // Official NAPIX 1.3 §7.1.4: est_code|court_no|causelist_date(yyyy-mm-dd)|ci_cri(2|3)
                string normalizedDate = GetDateVariants(causelistDate).FirstOrDefault() ?? causelistDate.Trim();
                string ciCri = (type.Equals("criminal", StringComparison.OrdinalIgnoreCase) || type == "3") ? "3" : "2";
                string distParams = $"est_code={estCode.Trim()}|court_no={courtNo.Trim()}|causelist_date={normalizedDate}|ci_cri={ciCri}";
                return await QueryApiAsync("dc-causelist-api", "causelist", distParams, module: module);
            }
        }

        public async Task<JsonElement?> GetCaseBusinessAsync(string cnrNumber, string date, bool isHighCourt = false, string module = "MVC")
        {
            if (string.IsNullOrWhiteSpace(cnrNumber)) return null;

            string clean = cnrNumber.Trim().ToUpperInvariant();
            if (!isHighCourt && (clean.StartsWith("KAHC", StringComparison.OrdinalIgnoreCase) || (clean.Length >= 4 && clean.Substring(2, 2).Equals("HC", StringComparison.OrdinalIgnoreCase))))
                isHighCourt = true;

            string norm = NapixQuotaService.NormalizeModule(module);
            var dateVariants = GetDateVariants(date);
            if (dateVariants.Count == 0)
            {
                _logger.LogWarning("[NAPIX] showBusiness skipped for CNR {CNR}: input date '{Date}' is not a valid date format.", clean, date);
                return null;
            }

            string endpoint = isHighCourt ? "hc-show-business-api" : "dc-show-business-api";

            foreach (var dt in dateVariants)
            {
                // Official NAPIX 1.3 §5.3: strictly cino={CNR}|business_date={date}
                var res = await QueryApiAsync(endpoint, "showBusiness", $"cino={clean}|business_date={dt}", module: norm);
                if (res.HasValue && !IsErrorJson(res.Value, norm, clean))
                {
                    _logger.LogInformation("[NAPIX] showBusiness: {CNR} on {Date} via {Endpoint} ({Module})", clean, dt, endpoint, norm);
                    return res;
                }

                string? lastErr = GetLastCnrError(clean, norm);
                if (!string.IsNullOrEmpty(lastErr) &&
                    (lastErr.Contains("NAPIX_DC_GATEWAY_INVALID", StringComparison.OrdinalIgnoreCase) ||
                     lastErr.Contains("626", StringComparison.OrdinalIgnoreCase) ||
                     lastErr.Contains("628", StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }
            }

            return null;
        }

        public async Task<JsonElement?> GetOrdersAsync(string cnrNumber, bool isHighCourt = false, List<string>? candidateDates = null, string module = "MVC")
        {
            if (string.IsNullOrWhiteSpace(cnrNumber)) return null;

            string clean = cnrNumber.Trim().ToUpperInvariant();
            if (!isHighCourt && (clean.StartsWith("HC", StringComparison.OrdinalIgnoreCase) || (clean.Length >= 4 && clean.Substring(2, 2).Equals("HC", StringComparison.OrdinalIgnoreCase))))
            {
                isHighCourt = true;
            }

            // Both hc-cnr-api/CNR and dc-cnr-api/cnr are all-in-one endpoints embedding all orders and judgments
            var cnrResponse = await GetCnrDetailsAsync(clean, isHighCourt, module: module);
            if (cnrResponse.HasValue && !IsErrorJson(cnrResponse.Value))
            {
                _logger.LogInformation("[GetOrdersAsync] Returning orders from CNR response for {CNR} ({Module})", clean, module);
                return cnrResponse;
            }

            return null;
        }

        public async Task<byte[]?> GetOrderPdfBytesAsync(string cnrNumber, string orderNo, string orderDate, bool isHighCourt = false, string module = "MVC")
        {
            if (string.IsNullOrWhiteSpace(cnrNumber)) return null;
            string clean = System.Text.RegularExpressions.Regex.Replace(cnrNumber.Trim(), @"[^A-Za-z0-9]", "").ToUpperInvariant();
            if (clean.Length != 16)
            {
                _logger.LogWarning("[NAPIX] Order PDF fetch skipped: CNR '{Clean}' has {Length} characters (must be 16).", clean, clean.Length);
                return null;
            }
            isHighCourt = IsDefinitiveHighCourtCnr(clean);

            string cleanOrderNo = string.IsNullOrWhiteSpace(orderNo) ? "1" : orderNo.Trim();
            if (int.TryParse(cleanOrderNo, out int parsedNo) && parsedNo > 0)
            {
                cleanOrderNo = parsedNo.ToString();
            }


            // 2. Prepare date variants prioritizing yyyy-MM-dd per official NAPIX 1.3 §5.4 specification
            var dateVariants = new List<string>();
            if (!string.IsNullOrWhiteSpace(orderDate))
            {
                string dtClean = orderDate.Trim();
                DateTime? parsedDt = null;
                var m = System.Text.RegularExpressions.Regex.Match(dtClean, @"^(\d{1,2})[-/](\d{1,2})[-/](\d{4})$");
                if (m.Success)
                {
                    string ymd = $"{m.Groups[3].Value}-{m.Groups[2].Value.PadLeft(2, '0')}-{m.Groups[1].Value.PadLeft(2, '0')}";
                    string dmy = $"{m.Groups[1].Value.PadLeft(2, '0')}-{m.Groups[2].Value.PadLeft(2, '0')}-{m.Groups[3].Value}";
                    dateVariants.Add(ymd);
                    if (!dateVariants.Contains(dmy)) dateVariants.Add(dmy);
                }
                else if (DateTime.TryParse(dtClean, out var dtOut))
                {
                    parsedDt = dtOut;
                    dateVariants.Add(parsedDt.Value.ToString("yyyy-MM-dd"));
                    string dmy = parsedDt.Value.ToString("dd-MM-yyyy");
                    if (!dateVariants.Contains(dmy)) dateVariants.Add(dmy);
                }
                if (!dateVariants.Contains(dtClean)) dateVariants.Add(dtClean);
            }
            else
            {
                dateVariants.Add("");
            }

            // 3. Direct NAPIX Gateway Call via shared SendNapixRawAsync (enforces quota tracking & semaphore)
            string[] endpointBases = isHighCourt
                ? new[] { "hc-order-api", "hc-oreder-api" }
                : new[] { "dc-oreder-api", "dc-order-api" };

            string effectiveModule = isHighCourt ? "HC" : module;

            foreach (var epBase in endpointBases)
            {
                foreach (var dt in dateVariants)
                {
                    var paramCombinations = new List<string>();
                    if (isHighCourt)
                    {
                        if (!string.IsNullOrWhiteSpace(dt))
                        {
                            paramCombinations.Add($"cino={clean}|order_date={dt}");
                            paramCombinations.Add($"cino={clean}|order_no={cleanOrderNo}|order_date={dt}");
                        }
                        else
                        {
                            paramCombinations.Add($"cino={clean}");
                            paramCombinations.Add($"cino={clean}|order_no={cleanOrderNo}");
                        }
                    }
                    else
                    {
                        if (!string.IsNullOrWhiteSpace(dt))
                        {
                            paramCombinations.Add($"cino={clean}|order_no={cleanOrderNo}|order_date={dt}");
                        }
                        else
                        {
                            paramCombinations.Add($"cino={clean}|order_no={cleanOrderNo}");
                            paramCombinations.Add($"cino={clean}");
                        }
                    }

                    foreach (var pipe in paramCombinations)
                    {
                        try
                        {
                            var tx = await SendNapixRawAsync(epBase, "order", pipe, effectiveModule);
                            if (tx == null) return null;

                            var statusCode = tx.StatusCode;
                            var isSuccess = tx.IsSuccess;
                            var rawBytes = tx.RawBytes;
                            var cfg = tx.Config;
                            if (!isSuccess)
                            {
                                string bodyErr = rawBytes.Length > 0 ? Encoding.UTF8.GetString(rawBytes) : "";
                                if (bodyErr.Contains("626") || bodyErr.Contains("INVALID_TOKEN") ||
                                    (!isHighCourt && statusCode == System.Net.HttpStatusCode.BadRequest && bodyErr.Contains("600")))
                                {
                                    // Stop retrying when gateway/token/District block rejects this call class
                                    string dec = "";
                                    try
                                    {
                                        using var ed = JsonDocument.Parse(bodyErr);
                                        if (ed.RootElement.TryGetProperty("status", out var sp))
                                            dec = AesDecrypt(sp.GetString() ?? "", cfg.AuthKey, cfg.IV);
                                    }
                                    catch { }
                                    if (!dec.Contains("INVALID_CNR", StringComparison.OrdinalIgnoreCase) &&
                                        !dec.Contains("INVALID_DATE", StringComparison.OrdinalIgnoreCase) &&
                                        !dec.Contains("INVALID_ORDER_NO", StringComparison.OrdinalIgnoreCase))
                                    {
                                        return null;
                                    }
                                }
                                continue;
                            }

                            if (rawBytes.Length >= 4 && rawBytes[0] == 0x25 && rawBytes[1] == 0x50 && rawBytes[2] == 0x44 && rawBytes[3] == 0x46)
                            {
                                _logger.LogInformation("[NAPIX] Successfully fetched direct raw PDF from {Ep}/order for {Cnr}", epBase, clean);
                                return rawBytes;
                            }

                            string bodyText = Encoding.UTF8.GetString(rawBytes);
                            string? responseStr = null;
                            try
                            {
                                using var doc = JsonDocument.Parse(bodyText);
                                if (doc.RootElement.TryGetProperty("response_str", out var rsProp))
                                {
                                    responseStr = rsProp.GetString();
                                }
                                else if (doc.RootElement.TryGetProperty("status", out var stProp))
                                {
                                    string? st = stProp.GetString();
                                    if (st == "0" || st == "INVALID_CNR" || st == "RECORD NOT FOUND") continue;
                                    if (st == "INVALID_TOKEN") continue;
                                    if (st != null && st.Length > 20)
                                    {
                                        string? decErr = AesDecrypt(st, cfg.AuthKey, cfg.Iv);
                                        if (decErr != null && (decErr.Contains("626") || decErr.Contains("INVALID_TOKEN")))
                                            return null;
                                    }
                                }
                                if (doc.RootElement.TryGetProperty("status_code", out var scProp) && scProp.GetString() == "626")
                                    return null;
                            }
                            catch { }

                            if (!string.IsNullOrWhiteSpace(responseStr))
                            {
                                var decryptedBytes = AesDecryptToBytes(responseStr, cfg.AuthKey, cfg.Iv);
                                var pdfBytes = EnsurePdfBytes(decryptedBytes);
                                if (pdfBytes != null)
                                {
                                    _logger.LogInformation("[NAPIX] Successfully decrypted PDF bytes from {Ep}/order for {Cnr}", epBase, clean);
                                    return pdfBytes;
                                }
                            }
                            else
                            {
                                var pdfBytes = EnsurePdfBytes(rawBytes);
                                if (pdfBytes != null) return pdfBytes;
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "[NAPIX] Error querying order endpoint {Ep}/order for {Cnr}", epBase, clean);
                        }
                    }
                }
            }

            return null;
        }

        private static byte[]? EnsurePdfBytes(byte[]? decryptedBytes)
        {
            if (decryptedBytes == null || decryptedBytes.Length == 0) return null;

            // 1. Direct %PDF magic bytes
            if (decryptedBytes.Length >= 4 &&
                decryptedBytes[0] == 0x25 &&
                decryptedBytes[1] == 0x50 &&
                decryptedBytes[2] == 0x44 &&
                decryptedBytes[3] == 0x46)
            {
                return decryptedBytes;
            }

            // 2. Treat as UTF-8 string (Base64, JSON string, or JSON object)
            try
            {
                string text = Encoding.UTF8.GetString(decryptedBytes).Trim();
                if (string.IsNullOrWhiteSpace(text)) return null;

                // 2a. Unquote string if wrapped in quotes
                if (text.Length >= 2 && text.StartsWith("\"") && text.EndsWith("\""))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(text);
                        if (doc.RootElement.ValueKind == JsonValueKind.String)
                            text = doc.RootElement.GetString()?.Trim() ?? text;
                        else
                            text = text.Substring(1, text.Length - 2).Trim();
                    }
                    catch
                    {
                        text = text.Substring(1, text.Length - 2).Trim();
                    }
                }

                // 2b. Check if it's a JSON object containing properties like pdf, order_pdf, data, etc.
                if (text.StartsWith("{") && text.EndsWith("}"))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(text);
                        var root = doc.RootElement;
                        foreach (var prop in new[] { "pdf", "order_pdf", "data", "file", "pdf_data", "order_data", "order_file", "pdf_content" })
                        {
                            if (root.TryGetProperty(prop, out var p) && p.GetString() is { } b64 && !string.IsNullOrWhiteSpace(b64))
                            {
                                var parsed = TryDecodeBase64Pdf(b64);
                                if (parsed != null) return parsed;
                            }
                        }
                    }
                    catch { }
                }

                // 2c. Direct Base64 string decode
                var directB64 = TryDecodeBase64Pdf(text);
                if (directB64 != null) return directB64;
            }
            catch { }

            return null;
        }

        private static byte[]? TryDecodeBase64Pdf(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            string cleaned = input.Trim('\"', '\'', ' ', '\r', '\n', '\t', '\0')
                                  .Replace("\\\"", "")
                                  .Replace("\"", "")
                                  .Replace("\\/", "/")
                                  .Replace("\\r", "")
                                  .Replace("\\n", "")
                                  .Replace("\r", "")
                                  .Replace("\n", "")
                                  .Replace(" ", "")
                                  .Replace("\t", "");

            if (cleaned.StartsWith("data:application/pdf;base64,", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned.Substring("data:application/pdf;base64,".Length);
            }

            int mod4 = cleaned.Length % 4;
            if (mod4 > 0) cleaned = cleaned.PadRight(cleaned.Length + (4 - mod4), '=');

            try
            {
                byte[] bytes = Convert.FromBase64String(cleaned);
                if (bytes.Length >= 4 && bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46)
                {
                    return bytes;
                }
                if (bytes.Length > 20)
                {
                    return bytes;
                }
            }
            catch { }

            return null;
        }

        private bool IsErrorJson(JsonElement root, string module = "MVC", string? cnrHint = null)
        {
            if (root.ValueKind != JsonValueKind.Object) return false;

            string norm = NapixQuotaService.NormalizeModule(module);

            if (root.TryGetProperty("status_code", out var codeProp))
            {
                string code = codeProp.GetString() ?? codeProp.GetRawText();
                if (!string.IsNullOrEmpty(code) && code != "200" && code != "1")
                {
                    string statusMsg = root.TryGetProperty("status", out var s) ? (s.GetString() ?? "") : "";
                    if (code == "626" || statusMsg.Contains("INVALID_TOKEN", StringComparison.OrdinalIgnoreCase))
                    {
                        SetError(norm, cnrHint, "626 (INVALID_TOKEN): eCourts CIS backend rejected the request parameter or token format.");
                    }
                    else if (code == "628" || statusMsg.Contains("RECORD NOT FOUND", StringComparison.OrdinalIgnoreCase))
                    {
                        SetError(norm, cnrHint, "628 (RECORD_NOT_FOUND): Record is not available in eCourts for this CNR.");
                    }
                    else if (statusMsg.Contains("INVALID_CNR", StringComparison.OrdinalIgnoreCase))
                    {
                        SetError(norm, cnrHint, FormatInvalidCnrError(cnrHint));
                    }
                    else if (code == "600")
                    {
                        SetError(norm, cnrHint, FormatGateway600InvalidError(GetConfigForModule(module).DeptId, cnrHint, statusMsg));
                    }
                    else
                    {
                        SetError(norm, cnrHint, $"{code}: {statusMsg}");
                    }
                    return true;
                }
            }

            if (root.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
            {
                string status = statusProp.GetString() ?? "";
                if (status.StartsWith("wh+", StringComparison.OrdinalIgnoreCase) || status.Contains("SXudd") || status.Contains("wh+SXudd"))
                {
                    SetError(norm, cnrHint, "626 (INVALID_TOKEN): eCourts CIS backend rejected the request parameter or token format.");
                    return true;
                }
                if (status.Length >= 20 && !status.StartsWith("{") && !status.StartsWith("["))
                {
                    try
                    {
                        var cfg = GetConfigForModule(module);
                        string dec = AesDecrypt(status, cfg.AuthKey, cfg.Iv);
                        if (!string.IsNullOrWhiteSpace(dec)) status = dec;
                    }
                    catch { }
                }

                if (status.Contains("626") || status.Contains("INVALID_TOKEN", StringComparison.OrdinalIgnoreCase))
                {
                    SetError(norm, cnrHint, "626 (INVALID_TOKEN): eCourts CIS backend rejected the request parameter or token format.");
                    return true;
                }

                if (status.Equals("INVALID_CNR", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("RECORD NOT FOUND", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("NO DATA", StringComparison.OrdinalIgnoreCase) ||
                    status.Contains("INVALID_CNR", StringComparison.OrdinalIgnoreCase) ||
                    status.Contains("RECORD NOT FOUND", StringComparison.OrdinalIgnoreCase) ||
                    status.StartsWith("INVALID", StringComparison.OrdinalIgnoreCase) ||
                    status.StartsWith("FAIL", StringComparison.OrdinalIgnoreCase) ||
                    status.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase))
                {
                    if (status.Contains("INVALID_CNR", StringComparison.OrdinalIgnoreCase))
                    {
                        SetError(norm, cnrHint, FormatInvalidCnrError(cnrHint));
                    }
                    else
                    {
                        SetError(norm, cnrHint, status);
                    }
                    return true;
                }
            }

            if (root.TryGetProperty("httpCode", out var httpCodeProp))
            {
                string code = httpCodeProp.GetString() ?? httpCodeProp.GetRawText();
                if (!string.IsNullOrEmpty(code) && code != "200")
                {
                    string info = root.TryGetProperty("moreInformation", out var m) ? (m.GetString() ?? "") : "";
                    SetError(norm, cnrHint, $"HTTP {code}: {info}");
                    return true;
                }
            }

            int propCount = 0;
            foreach (var prop in root.EnumerateObject())
            {
                propCount++;
                string name = prop.Name.ToLowerInvariant();
                if (name is "cino" or "cnr" or "cnr_number" or "petitioner" or "pet_name" or "respondent" or "res_name" or 
                    "history_of_case_hearings" or "case_hearings" or "historyofcasehearing" or "orders" or "interimorder" or "finalorder" or 
                    "case_details" or "details" or "case_type" or "registration_date" or "case_number" or "reg_no" or "fil_no" or 
                    "court_name" or "est_name" or "dt_regis" or "next_date" or "business_date" or "purpose_name" or "srno" or "sr_no" or
                    "status" or "response_str" or "data" or "result" or "response")
                {
                    return false;
                }
            }

            return propCount == 0;
        }

        private static List<string> GetDateVariants(string inputDate)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(inputDate))
            {
                return list;
            }

            string clean = inputDate.Trim();

            // Ignore sentinel / non-date strings
            if (clean.Contains("not given", StringComparison.OrdinalIgnoreCase) ||
                clean.Contains("next date", StringComparison.OrdinalIgnoreCase) ||
                clean.Contains("pending", StringComparison.OrdinalIgnoreCase) ||
                clean.Contains("awaited", StringComparison.OrdinalIgnoreCase) ||
                clean.Equals("—") || clean.Equals("-") || clean.Equals("--"))
            {
                return list;
            }

            // Always prioritize yyyy-MM-dd format as required by official NAPIX OpenAPI specs
            if (DateTime.TryParse(clean, out var dt) ||
                DateTime.TryParseExact(clean, new[] { "dd-MM-yyyy", "yyyy-MM-dd", "dd/MM/yyyy", "yyyy/MM/dd", "d-M-yyyy", "d/M/yyyy" },
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out dt))
            {
                if (dt.Year >= 1970 && dt.Year <= 2050)
                {
                    string f1 = dt.ToString("yyyy-MM-dd");
                    string f2 = dt.ToString("dd-MM-yyyy");
                    string f3 = dt.ToString("dd/MM/yyyy");

                    if (!list.Contains(f1)) list.Add(f1);
                    if (!list.Contains(f2)) list.Add(f2);
                    if (!list.Contains(f3)) list.Add(f3);
                }
            }
            else if (System.Text.RegularExpressions.Regex.IsMatch(clean, @"^\d{1,4}[-/.]\d{1,2}[-/.]\d{1,4}$"))
            {
                if (!list.Contains(clean)) list.Add(clean);
            }

            return list;
        }

        public async Task<JsonElement?> GetHighCourtCauselistBenchesAsync(string estCode, string causelistDate, string module = "MVC")
        {
            if (string.IsNullOrWhiteSpace(estCode)) estCode = "KAHC01";
            var dateVariants = GetDateVariants(causelistDate);

            foreach (var d in dateVariants)
            {
                string paramsStr = $"est_code={estCode}|causelist_date={d}";
                var res = await QueryApiAsync("hc-causelist-bench-api", "causelistbench", paramsStr, module: module);
                if (res.HasValue && !IsErrorJson(res.Value)) return res;
            }

            var fallback = await QueryApiAsync("hc-causelist-bench-api", "causelistbench", $"est_code={estCode}", module: module);
            if (fallback.HasValue && !IsErrorJson(fallback.Value)) return fallback;

            return await GetHighCourtBenchMasterAsync(estCode, module: module);
        }

        public async Task<JsonElement?> GetHighCourtCauselistDetailsAsync(string estCode, string benchId, string causelistDate, string module = "MVC")
        {
            if (string.IsNullOrWhiteSpace(estCode)) estCode = "KAHC01";
            var dateVariants = GetDateVariants(causelistDate);

            foreach (var d in dateVariants)
            {
                // Official NAPIX Section 7.2.4 strict sequence: est_code|causelist_date|bench_id
                string paramsStr = !string.IsNullOrWhiteSpace(benchId) && benchId != "ALL"
                    ? $"est_code={estCode}|causelist_date={d}|bench_id={benchId}"
                    : $"est_code={estCode}|causelist_date={d}";

                var res = await QueryApiAsync("hc-causelist-details-api", "causelistdetails", paramsStr, module: module);
                if (res.HasValue && !IsErrorJson(res.Value)) return res;

                // Also try variant with bench_id before causelist_date as secondary fallback
                if (!string.IsNullOrWhiteSpace(benchId) && benchId != "ALL")
                {
                    res = await QueryApiAsync("hc-causelist-details-api", "causelistdetails", $"est_code={estCode}|bench_id={benchId}|causelist_date={d}", module: module);
                    if (res.HasValue && !IsErrorJson(res.Value)) return res;
                }

                // Try showcauselist with official sequence: est_code|bench_id|causelist_id|causelist_date
                res = await QueryApiAsync("hc-show-causelist-api", "showcauselist", $"est_code={estCode}|bench_id={benchId}|causelist_date={d}", module: module);
                if (res.HasValue && !IsErrorJson(res.Value)) return res;
            }

            return null;
        }

        public async Task<JsonElement?> GetHighCourtShowCauselistAsync(string estCode, string benchId, string causelistId, string causelistDate, string module = "MVC")
        {
            if (string.IsNullOrWhiteSpace(estCode)) estCode = "KAHC01";
            var dateVariants = GetDateVariants(causelistDate);
            // NAPIX hc-show-causelist-api requires yyyy-MM-dd first
            var orderedVariants = dateVariants.OrderByDescending(d => d.Length == 10 && d[4] == '-' ? 1 : 0).ToList();

            foreach (var d in orderedVariants)
            {
                string paramsStr = $"est_code={estCode}|bench_id={benchId}|causelist_id={causelistId}|causelist_date={d}";
                var res = await QueryApiAsync("hc-show-causelist-api", "showcauselist", paramsStr, module: module);
                if (res.HasValue && !IsErrorJson(res.Value)) return res;
            }

            return null;
        }

        public async Task<JsonElement?> GetHighCourtBenchMasterAsync(string estCode, string module = "MVC")
        {
            if (string.IsNullOrWhiteSpace(estCode)) estCode = "KAHC01";
            var res = await QueryApiAsync("hc-bench-master-api", "bench", $"est_code={estCode}", module: module);
            if (res.HasValue && !IsErrorJson(res.Value)) return res;
            return await QueryApiAsync("hc-bench-master-api", "bench", "state_code=29", module: module);
        }



        #region Cryptographic Helpers
        private static byte[] NormalizeKey(string keyStr)
        {
            // NAPIX spec (section 15.2.1): Encoding.ASCII.GetBytes(authenticationKey)
            byte[] raw = Encoding.ASCII.GetBytes(keyStr ?? "");
            if (raw.Length == 16 || raw.Length == 24 || raw.Length == 32) return raw;
            byte[] normalized = new byte[16];
            Array.Copy(raw, normalized, Math.Min(raw.Length, 16));
            return normalized;
        }

        private static byte[] NormalizeIV(string ivStr)
        {
            // NAPIX spec (section 15.2.2): Encoding.ASCII.GetBytes(ivString)
            byte[] raw = Encoding.ASCII.GetBytes(ivStr ?? "");
            if (raw.Length == 16) return raw;
            byte[] normalized = new byte[16];
            Array.Copy(raw, normalized, Math.Min(raw.Length, 16));
            return normalized;
        }

        private static string AesEncrypt(string plainText, string keyStr, string ivStr)
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = NormalizeKey(keyStr);
            aes.IV = NormalizeIV(ivStr);

            using var encryptor = aes.CreateEncryptor();
            byte[] plainBytes = Encoding.UTF8.GetBytes(plainText ?? "");
            byte[] encryptedBytes = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
            return Convert.ToBase64String(encryptedBytes);
        }

        private static byte[] AesDecryptCore(string cipherTextBase64, string keyStr, string ivStr, bool requireReadableOrJson)
        {
            if (string.IsNullOrWhiteSpace(cipherTextBase64)) return Array.Empty<byte>();
            string clean = cipherTextBase64.Trim().Replace("\\/", "/").Replace("-", "+").Replace("_", "/");
            int mod4 = clean.Length % 4;
            if (mod4 > 0) clean += new string('=', 4 - mod4);

            byte[] cipherBytes;
            try { cipherBytes = Convert.FromBase64String(clean); }
            catch { return Array.Empty<byte>(); }

            var zeroIv = new byte[16];
            var zeroKey = new byte[16];
            var attempts = new (byte[] Key, byte[] IV)[]
            {
                (NormalizeKey(keyStr), NormalizeIV(ivStr)),
                (NormalizeKey(keyStr), zeroIv),
                (zeroKey, zeroIv)
            };

            byte[] bestPlainBytes = Array.Empty<byte>();
            foreach (var (k, iv) in attempts)
            {
                try
                {
                    using var aes = Aes.Create();
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = k;
                    aes.IV = iv;
                    using var decryptor = aes.CreateDecryptor();
                    byte[] decryptedBytes = decryptor.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);
                    if (decryptedBytes.Length == 0) continue;

                    if (!requireReadableOrJson) return decryptedBytes;

                    string text = Encoding.UTF8.GetString(decryptedBytes);
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    string trimmed = text.Trim();
                    if (trimmed.StartsWith("{") || trimmed.StartsWith("[")) return decryptedBytes;
                    if (bestPlainBytes.Length == 0 && !trimmed.Contains('\0')) bestPlainBytes = decryptedBytes;
                }
                catch { }
            }

            return bestPlainBytes;
        }

        private static string AesDecrypt(string cipherTextBase64, string keyStr, string ivStr)
        {
            var bytes = AesDecryptCore(cipherTextBase64, keyStr, ivStr, requireReadableOrJson: true);
            return bytes.Length > 0 ? Encoding.UTF8.GetString(bytes) : "";
        }

        private static byte[] AesDecryptToBytes(string cipherTextBase64, string keyStr, string ivStr) =>
            AesDecryptCore(cipherTextBase64, keyStr, ivStr, requireReadableOrJson: false);

        private static string HmacSha256(string message, string keyStr)
        {
            // NAPIX spec (section 15.2.3): key = ASCII bytes, data = UTF8 bytes
            using var hmac = new HMACSHA256(Encoding.ASCII.GetBytes(keyStr));
            byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(message));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
            {
                sb.Append(b.ToString("x2"));
            }
            return sb.ToString();
        }

        /// <summary>
        /// Extracts a CNR/cino hint from the pipe-delimited parameter string
        /// so the quota tracker can associate calls with a specific case.
        /// </summary>
        private static string? ExtractCnrHintFromParams(string pipeParameters)
        {
            if (string.IsNullOrWhiteSpace(pipeParameters)) return null;
            foreach (var segment in pipeParameters.Split('|'))
            {
                var eq = segment.IndexOf('=');
                if (eq <= 0) continue;
                var key = segment[..eq].Trim().ToLowerInvariant();
                if (key is "cino" or "cnr_number" or "cnr")
                    return segment[(eq + 1)..].Trim();
            }
            return null;
        }
        #endregion
    }
}