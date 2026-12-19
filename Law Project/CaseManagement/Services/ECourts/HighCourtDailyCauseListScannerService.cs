using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using MVCCaseManagement.DAL;
using MVCCaseManagement.Models;
using MVCCaseManagement.Utils;
using UglyToad.PdfPig;

namespace MVCCaseManagement.Services.ECourts
{
    public class HighCourtDailyCauseListScannerService : IHighCourtCauseListScannerService
    {
        private readonly IECourtsNapixService _napixService;
        private readonly IWebHostEnvironment _env;
        private readonly ILogger<HighCourtDailyCauseListScannerService> _logger;
        private readonly IHighCourtPartySearchStore? _partyStore;
        private readonly DBHelper? _db;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _estLocks =
            new(StringComparer.OrdinalIgnoreCase);

        public HighCourtDailyCauseListScannerService(
            IECourtsNapixService napixService,
            IWebHostEnvironment env,
            ILogger<HighCourtDailyCauseListScannerService> logger,
            IHighCourtPartySearchStore? partyStore = null,
            DBHelper? db = null)
        {
            _napixService = napixService;
            _env = env;
            _logger = logger;
            _partyStore = partyStore;
            _db = db;
        }

        private string GetCacheFilePath(string estCode, DateTime targetDate)
        {
            string cacheDir = Path.Combine(_env.ContentRootPath, "App_Data", "causelist_cache");
            if (!Directory.Exists(cacheDir))
            {
                Directory.CreateDirectory(cacheDir);
            }
            return Path.Combine(cacheDir, $"highcourt_{estCode.ToUpperInvariant()}_{targetDate:yyyy-MM-dd}.json");
        }

        public void PurgePreviousDaysCache(DateTime? referenceDate = null)
        {
            try
            {
                var today = (referenceDate ?? DateTime.Today).Date;
                string cacheDir = Path.Combine(_env.ContentRootPath, "App_Data", "causelist_cache");
                if (!Directory.Exists(cacheDir)) return;

                var files = Directory.GetFiles(cacheDir, "highcourt_*_*.json");
                foreach (var file in files)
                {
                    try
                    {
                        var fileName = Path.GetFileNameWithoutExtension(file);
                        // File naming convention: highcourt_{EST}_{yyyy-MM-dd}
                        var parts = fileName.Split('_');
                        if (parts.Length >= 3 && DateTime.TryParseExact(parts[parts.Length - 1], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var fileDate))
                        {
                            if (fileDate.Date < today)
                            {
                                File.Delete(file);
                                _logger.LogInformation("[CauseListScanner] Purged previous day cause list cache file: {FileName} (Date: {Date:yyyy-MM-dd})", Path.GetFileName(file), fileDate);
                            }
                        }
                    }
                    catch (Exception exF)
                    {
                        _logger.LogWarning(exF, "[CauseListScanner] Error checking/purging cache file {File}", file);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[CauseListScanner] Error purging previous days cause list cache.");
            }
        }

        public async Task<List<PartyCaseSearchResultItem>> GetOrScanDailyCauseListAsync(
            string estCode,
            DateTime targetDate,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            // Prune previous day files automatically so cache remains strictly clean
            PurgePreviousDaysCache();

            if (targetDate.DayOfWeek == DayOfWeek.Saturday || targetDate.DayOfWeek == DayOfWeek.Sunday)
            {
                _logger.LogInformation("[CauseListScanner] Target date {Date:yyyy-MM-dd} is a weekend ({Day}). Court is closed.", targetDate, targetDate.DayOfWeek);
                return new List<PartyCaseSearchResultItem>();
            }
            if (string.IsNullOrWhiteSpace(estCode) || estCode.Equals("ALL", StringComparison.OrdinalIgnoreCase))
            {
                // Multi-bench aggregation: scan Dharwad, Bengaluru Principal, and Kalaburagi benches
                var multiResults = new List<PartyCaseSearchResultItem>();
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var benchTasks = new[] { "KAHC02", "KAHC01", "KAHC03" }
                    .Select(async bCode =>
                    {
                        try
                        {
                            // Dharwad is the primary NWKRTC seat; give full budget. For secondary benches (Bengaluru/Kalaburagi), allow up to 25s for reliable multi-bench scanning
                            if (bCode == "KAHC02")
                            {
                                return await GetOrScanDailyCauseListAsync(bCode, targetDate, forceRefresh, ct);
                            }
                            else
                            {
                                // Secondary benches use a 45s timeout without colliding with KAHC02's per-bench lock
                                using var benchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                benchCts.CancelAfter(TimeSpan.FromSeconds(45));
                                return await GetOrScanDailyCauseListAsync(bCode, targetDate, forceRefresh, benchCts.Token);
                            }
                        }
                        catch (Exception exB)
                        {
                            _logger.LogWarning(exB, "[CauseListScanner] Multi-bench scan error for {Bench} on {Date:yyyy-MM-dd}", bCode, targetDate);
                            return new List<PartyCaseSearchResultItem>();
                        }
                    });

                var allBenchesLists = await Task.WhenAll(benchTasks);
                foreach (var benchList in allBenchesLists)
                {
                    foreach (var item in benchList)
                    {
                        string key = !string.IsNullOrEmpty(item.CNRNumber) && !item.CNRNumber.EndsWith("000000")
                            ? item.CNRNumber.Trim().ToUpperInvariant()
                            : $"{item.CaseType}_{item.RegNumber}_{item.RegYear}".Trim().ToUpperInvariant();

                        if (!seenKeys.Contains(key))
                        {
                            seenKeys.Add(key);
                            multiResults.Add(item);
                        }
                    }
                }

                return multiResults;
            }

            string normEst = estCode.Trim().ToUpperInvariant();
            string cacheFile = GetCacheFilePath(normEst, targetDate);
            string txtFile = Path.ChangeExtension(cacheFile, ".txt");

            // Check for raw text cause list (pasted from High Court website/CIS portal)
            var txtItems = new List<PartyCaseSearchResultItem>();
            if (File.Exists(txtFile))
            {
                try
                {
                    string txtContent = await File.ReadAllTextAsync(txtFile, ct);
                    txtItems = ParseHighCourtCauseListText(txtContent, normEst, "", "Sitting Benches", "Cause List 1", targetDate);
                    _logger.LogInformation("[CauseListScanner] Parsed {Count} matters from raw text causelist file {File}", txtItems.Count, txtFile);
                }
                catch (Exception exT)
                {
                    _logger.LogWarning(exT, "[CauseListScanner] Error parsing raw text causelist {File}", txtFile);
                }
            }

            // Read from cache if present and valid
            if (!forceRefresh && File.Exists(cacheFile))
            {
                try
                {
                    var fileInfo = new FileInfo(cacheFile);
                    bool isHistorical = targetDate.Date < DateTime.Today;
                    bool isFresh = (DateTime.Now - fileInfo.LastWriteTime).TotalHours < 6;

                    if (isHistorical || isFresh)
                    {
                        string json = await File.ReadAllTextAsync(cacheFile, ct);
                        var cachedItems = JsonSerializer.Deserialize<List<PartyCaseSearchResultItem>>(json, new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true
                        });

                        if (cachedItems != null && cachedItems.Count > 0)
                        {
                            if (txtItems.Count > 0)
                            {
                                // Merge txtItems with cachedItems
                                var mergedCache = new Dictionary<string, PartyCaseSearchResultItem>(StringComparer.OrdinalIgnoreCase);
                                foreach (var itm in cachedItems)
                                {
                                    string key = $"{itm.CaseType}_{itm.RegNumber}_{itm.RegYear}".ToUpperInvariant();
                                    mergedCache[key] = itm;
                                }
                                foreach (var itm in txtItems)
                                {
                                    string key = $"{itm.CaseType}_{itm.RegNumber}_{itm.RegYear}".ToUpperInvariant();
                                    mergedCache[key] = itm;
                                }
                                cachedItems = mergedCache.Values
                                    .OrderBy(x => x.CourtHall)
                                    .ThenBy(x => decimal.TryParse(x.CauseListItemNo, out var d) ? d : 9999)
                                    .ToList();

                                // Update cache on disk atomically and merge master store
                                string updatedJson = JsonSerializer.Serialize(cachedItems, new JsonSerializerOptions { WriteIndented = true });
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        string tmpCache = cacheFile + ".tmp";
                                        await File.WriteAllTextAsync(tmpCache, updatedJson, CancellationToken.None);
                                        File.Move(tmpCache, cacheFile, overwrite: true);
                                    }
                                    catch { }
                                });
                                if (_partyStore != null)
                                {
                                    _ = _partyStore.MergeFreshCasesAsync(cachedItems, ct);
                                }
                            }
                            _logger.LogInformation("[CauseListScanner] Loaded {Count} NWKRTC cases from disk cache for {Est} {Date:yyyy-MM-dd}", cachedItems.Count, normEst, targetDate);
                            return cachedItems;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[CauseListScanner] Failed to read disk cache {CacheFile}", cacheFile);
                }
            }

            // Perform scan
            var scanned = await ScanBenchesForDateInternalAsync(normEst, targetDate, ct);

            // Merge scanned with txtItems and existing cached items to prevent loss of verified matters
            var merged = new Dictionary<string, PartyCaseSearchResultItem>(StringComparer.OrdinalIgnoreCase);

            // 1. Existing cache (if any)
            if (File.Exists(cacheFile))
            {
                try
                {
                    string existingJson = await File.ReadAllTextAsync(cacheFile, ct);
                    var existing = JsonSerializer.Deserialize<List<PartyCaseSearchResultItem>>(existingJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (existing != null)
                    {
                        foreach (var itm in existing)
                        {
                            string key = $"{itm.CaseType}_{itm.RegNumber}_{itm.RegYear}".ToUpperInvariant();
                            merged[key] = itm;
                        }
                    }
                }
                catch { }
            }

            // 2. Txt file items
            foreach (var itm in txtItems)
            {
                string key = $"{itm.CaseType}_{itm.RegNumber}_{itm.RegYear}".ToUpperInvariant();
                merged[key] = itm;
            }

            // 3. Fresh scanned items from PDF/NAPIX
            foreach (var itm in scanned)
            {
                string key = $"{itm.CaseType}_{itm.RegNumber}_{itm.RegYear}".ToUpperInvariant();
                merged[key] = itm;
            }

            var finalResults = merged.Values
                .OrderBy(x => x.CourtHall)
                .ThenBy(x => decimal.TryParse(x.CauseListItemNo, out var d) ? d : 9999)
                .ToList();

            // If items found, write cache and merge into master store
            if (finalResults.Count > 0)
            {
                try
                {
                    string json = JsonSerializer.Serialize(finalResults, new JsonSerializerOptions { WriteIndented = true });
                    string tmpCache = cacheFile + ".tmp";
                    await File.WriteAllTextAsync(tmpCache, json, ct);
                    File.Move(tmpCache, cacheFile, overwrite: true);
                    _logger.LogInformation("[CauseListScanner] Cached {Count} NWKRTC cases to {CacheFile}", finalResults.Count, cacheFile);

                    if (_partyStore != null)
                    {
                        _ = _partyStore.MergeFreshCasesAsync(finalResults, ct);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[CauseListScanner] Failed to write cache to {CacheFile}", cacheFile);
                }
            }

            return finalResults;
        }

        public async Task<(int totalBenches, int totalMatters, int nwkrtcMatters)> ScanAndCacheDateAsync(
            string estCode,
            DateTime targetDate,
            CancellationToken ct = default)
        {
            string normEst = string.IsNullOrWhiteSpace(estCode) ? "ALL" : estCode.Trim().ToUpperInvariant();

            // Reuse fresh (< 6h) disk cache during 30-minute background checks to preserve NAPIX hourly quota; interactive syncs pass force=true directly.
            var list = await GetOrScanDailyCauseListAsync(normEst, targetDate, forceRefresh: false, ct);
            return (23, list.Count, list.Count);
        }

        private async Task<List<PartyCaseSearchResultItem>> ScanBenchesForDateInternalAsync(
            string estCode,
            DateTime targetDate,
            CancellationToken ct)
        {
            var estLock = _estLocks.GetOrAdd(estCode ?? "KAHC02", _ => new SemaphoreSlim(1, 1));
            await estLock.WaitAsync(ct);
            try
            {
                string dateStr = targetDate.ToString("yyyy-MM-dd");
                _logger.LogInformation("[CauseListScanner] Starting live bench scan for {Est} on {Date}", estCode, dateStr);

                var benchesResult = await _napixService.GetHighCourtCauselistBenchesAsync(estCode, dateStr);
                if (!benchesResult.HasValue)
                {
                    _logger.LogWarning("[CauseListScanner] No benches returned from NAPIX for {Est} on {Date}", estCode, dateStr);
                    return new List<PartyCaseSearchResultItem>();
                }

                var benchList = new List<(string BenchId, string JudgeName, string CourtNo)>();
                var root = benchesResult.Value;

                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Object)
                        {
                            string bId = prop.Value.TryGetProperty("bench_id", out var bp) ? bp.ToString() : "";
                            string jName = prop.Value.TryGetProperty("judge_name", out var jp) ? jp.GetString() ?? "" : "";
                            string courtNo = prop.Value.TryGetProperty("court_no", out var cp) ? cp.ToString() : "";
                            if (!string.IsNullOrEmpty(bId))
                            {
                                benchList.Add((bId, jName, courtNo));
                            }
                        }
                    }
                }

                _logger.LogInformation("[CauseListScanner] Discovered {Count} sitting benches for {Est} on {Date}", benchList.Count, estCode, dateStr);

                var allResults = new ConcurrentBag<PartyCaseSearchResultItem>();

                // Pre-load known tracked case keys from ECOURTS_TRACKED_CASES to ensure 100% inclusion of tracked matters
                var knownTrackedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (_db != null)
                {
                    try
                    {
                        using var conn = _db.GetConnection();
                        var tracked = await conn.QueryAsync<(string? CaseTypeCode, string? CaseNumber, int? CaseYear, string? CNRNumber)>(
                            "SELECT CaseTypeCode, CaseNumber, CaseYear, CNRNumber FROM admin_Law.ECOURTS_TRACKED_CASES WHERE CaseNumber IS NOT NULL OR CNRNumber IS NOT NULL");
                        foreach (var tc in tracked)
                        {
                            if (!string.IsNullOrWhiteSpace(tc.CNRNumber) && !tc.CNRNumber.EndsWith("000000"))
                            {
                                knownTrackedKeys.Add(tc.CNRNumber.Trim().ToUpperInvariant());
                            }

                            if (!string.IsNullOrWhiteSpace(tc.CaseTypeCode) && !string.IsNullOrWhiteSpace(tc.CaseNumber))
                            {
                                string cType = Regex.Replace(tc.CaseTypeCode.Trim(), @"[^\w]", "").ToUpperInvariant();
                                if (cType.Contains("WRITPETITION") || cType == "WP") cType = "WP";
                                else if (cType.Contains("WRITAPPEAL") || cType == "WA") cType = "WA";
                                else if (cType.Contains("MISCELLANEOUSFIRSTAPPEAL") || cType == "MFA") cType = "MFA";
                                else if (cType.Contains("CONTEMPTOFCALL") || cType == "CCC") cType = "CCC";
                                else if (cType.Contains("REGULARSECONDAPPEAL") || cType == "RSA") cType = "RSA";

                                string cNum = tc.CaseNumber.Trim();
                                string cYr = tc.CaseYear?.ToString() ?? "";
                                if (cNum.Contains('/'))
                                {
                                    var parts = cNum.Split('/');
                                    cNum = parts[0].Trim();
                                    if (string.IsNullOrEmpty(cYr) && parts.Length > 1) cYr = Regex.Replace(parts[1].Trim(), @"[^\d]", "");
                                }
                                cNum = Regex.Replace(cNum, @"[^\d]", "").TrimStart('0');
                                if (int.TryParse(cYr, out int yVal))
                                {
                                    if (yVal < 100) yVal += 2000;
                                    cYr = yVal.ToString();
                                }

                                // Strictly require 4-digit year! NEVER whitelist a number without its year to prevent false-matching private/unrelated cases of other years.
                                if (!string.IsNullOrEmpty(cType) && !string.IsNullOrEmpty(cNum) && !string.IsNullOrEmpty(cYr) && cYr.Length == 4)
                                {
                                    knownTrackedKeys.Add($"{cType}_{cNum}_{cYr}");
                                }
                            }
                        }
                    }
                    catch (Exception exDb)
                    {
                        _logger.LogWarning(exDb, "[CauseListScanner] Could not pre-load tracked cases for cause list whitelist.");
                    }
                }

                // Scan each bench in parallel with bounded concurrency (Max 2 to prevent NAPIX rate-limiting/500 errors)
                await Parallel.ForEachAsync(benchList, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct }, async (bench, token) =>
                {
                    try
                    {
                        var dtlResult = await _napixService.GetHighCourtCauselistDetailsAsync(estCode, bench.BenchId, dateStr);
                        if (!dtlResult.HasValue || dtlResult.Value.ValueKind != JsonValueKind.Object)
                        {
                            return;
                        }

                        foreach (var clProp in dtlResult.Value.EnumerateObject())
                        {
                            if (clProp.Value.ValueKind != JsonValueKind.Object) continue;

                            string clId = clProp.Value.TryGetProperty("causelist_id", out var cip) ? cip.ToString() : "";
                            string clType = clProp.Value.TryGetProperty("cause_list_type", out var ctp) ? ctp.GetString()?.Trim() ?? "Cause List 1" : "Cause List 1";

                            if (string.IsNullOrEmpty(clId)) continue;

                            JsonElement? showResult = null;
                            for (int retry = 1; retry <= 3; retry++)
                            {
                                showResult = await _napixService.GetHighCourtShowCauselistAsync(estCode, bench.BenchId, clId, dateStr);
                                if (showResult.HasValue) break;
                                await Task.Delay(400, token);
                            }
                            if (!showResult.HasValue) continue;

                            string? b64 = null;
                            if (showResult.Value.ValueKind == JsonValueKind.String)
                            {
                                b64 = showResult.Value.GetString();
                            }
                            else if (showResult.Value.ValueKind == JsonValueKind.Object)
                            {
                                if (showResult.Value.TryGetProperty("causelist", out var cp) && cp.ValueKind == JsonValueKind.String)
                                {
                                    b64 = cp.GetString();
                                }
                            }

                            if (string.IsNullOrWhiteSpace(b64) || b64.Length < 100) continue;

                            byte[] pdfBytes;
                            try
                            {
                                pdfBytes = Convert.FromBase64String(b64);
                            }
                            catch
                            {
                                continue;
                            }

                            // Save raw PDF for auditability and inspection
                            try
                            {
                                string pdfDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data", "causelist_pdfs");
                                if (!Directory.Exists(pdfDir)) Directory.CreateDirectory(pdfDir);
                                string pdfFile = Path.Combine(pdfDir, $"{estCode}_{bench.BenchId}_{clId}.pdf");
                                File.WriteAllBytes(pdfFile, pdfBytes);
                            }
                            catch { }

                            var parsedCases = ParseHighCourtCauseListPdf(pdfBytes, estCode, bench.BenchId, bench.JudgeName, clType, targetDate, bench.CourtNo, knownTrackedKeys);
                            foreach (var pc in parsedCases)
                            {
                                allResults.Add(pc);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[CauseListScanner] Error querying bench {BenchId} ({Judge})", bench.BenchId, bench.JudgeName);
                    }
                });

                // Deduplicate by CaseType + RegNumber + RegYear
                var distinctList = allResults
                    .GroupBy(x => $"{x.CaseType}_{x.RegNumber}_{x.RegYear}".ToUpperInvariant())
                    .Select(g => g.First())
                    .OrderBy(x => x.CourtHall)
                    .ThenBy(x => decimal.TryParse(x.CauseListItemNo, out var d) ? d : 9999)
                    .ToList();

                _logger.LogInformation("[CauseListScanner] Completed live scan for {Est} {Date}. Discovered {Count} distinct NWKRTC matters.", estCode, dateStr, distinctList.Count);
                return distinctList;
            }
            finally
            {
                estLock.Release();
            }
        }

        private List<PartyCaseSearchResultItem> ParseHighCourtCauseListPdf(
            byte[] pdfBytes,
            string estCode,
            string benchId,
            string judgeName,
            string causelistType,
            DateTime targetDate,
            string courtNo = "",
            HashSet<string>? knownTrackedKeys = null)
        {
            if (pdfBytes == null || pdfBytes.Length == 0) return new List<PartyCaseSearchResultItem>();

            try
            {
                using var stream = new MemoryStream(pdfBytes);
                using var doc = PdfDocument.Open(stream);

                var fullTextBuilder = new System.Text.StringBuilder();

                for (int p = 1; p <= doc.NumberOfPages; p++)
                {
                    var page = doc.GetPage(p);
                    double pageHeight = page.Height;

                    // Spatial Bounding-Box Margins (Points):
                    // In Karnataka High Court PDFs:
                    // 1. Running tracking header on page 2+: (Date + ListNo + dot + bench code + page No, e.g. "051120261.36742")
                    //    and "Page 2 of 5" are located strictly in the top margin: BoundingBox.Top > pageHeight - 38.
                    // 2. Running footer: website URL / date is located strictly at BoundingBox.Bottom < 25.
                    // 3. On Page 1, title and Court Hall header begin at BoundingBox.Top <= pageHeight - 15.
                    double topMarginCutoff = (p > 1) ? pageHeight - 38 : pageHeight - 15;
                    double bottomMarginCutoff = 25;

                    var words = page.GetWords()
                        .Where(w => w.BoundingBox.Top <= topMarginCutoff && w.BoundingBox.Bottom >= bottomMarginCutoff)
                        .Where(w => !Regex.IsMatch(w.Text, @"^\d{8}\d*\.\d+$")) // Exclude any tracking header tokens (e.g. 051120261.36742)
                        .Where(w => !Regex.IsMatch(w.Text, @"^Website:http", RegexOptions.IgnoreCase))
                        .OrderByDescending(w => w.BoundingBox.Bottom)
                        .ThenBy(w => w.BoundingBox.Left)
                        .ToList();

                    if (!words.Any()) continue;

                    // Group words into horizontal lines by vertical alignment (|ΔY| <= 4.5 points)
                    var lines = new List<List<UglyToad.PdfPig.Content.Word>>();
                    List<UglyToad.PdfPig.Content.Word>? curLine = null;
                    double curY = 0;

                    foreach (var w in words)
                    {
                        if (curLine == null || Math.Abs(w.BoundingBox.Bottom - curY) > 4.5)
                        {
                            curLine = new List<UglyToad.PdfPig.Content.Word> { w };
                            curY = w.BoundingBox.Bottom;
                            lines.Add(curLine);
                        }
                        else
                        {
                            curLine.Add(w);
                        }
                    }

                    // Order words left-to-right on each horizontal line and join with space
                    foreach (var line in lines)
                    {
                        var orderedTokens = line.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text.Trim());
                        string lineText = string.Join(" ", orderedTokens).Trim();
                        if (!string.IsNullOrWhiteSpace(lineText))
                        {
                            fullTextBuilder.AppendLine(lineText);
                        }
                    }
                    fullTextBuilder.AppendLine();
                }

                string fullText = fullTextBuilder.ToString();
                return ParseHighCourtCauseListText(fullText, estCode, benchId, judgeName, causelistType, targetDate, courtNo, knownTrackedKeys);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[ParseHighCourtCauseListPdf] Error parsing PDF for bench {BenchId}", benchId);
                return new List<PartyCaseSearchResultItem>();
            }
        }

        public static List<PartyCaseSearchResultItem> ParseHighCourtCauseListText(
            string fullText,
            string estCode,
            string benchId,
            string judgeName,
            string causelistType,
            DateTime targetDate,
            string courtNo = "",
            HashSet<string>? knownTrackedKeys = null)
        {
            var list = new List<PartyCaseSearchResultItem>();
            if (string.IsNullOrWhiteSpace(fullText)) return list;

            try
            {
                // Extract Court Hall header before cleaning running headers
                string courtHall = "Court Hall";
                if (!string.IsNullOrWhiteSpace(courtNo) && courtNo.Trim() != "0")
                {
                    string cleanCn = courtNo.Trim();
                    courtHall = cleanCn.All(char.IsDigit) ? $"COURT HALL NO : {cleanCn}" : cleanCn;
                }
                else if (!string.IsNullOrWhiteSpace(judgeName) && !Regex.IsMatch(judgeName, @"(?i)(OF\s+KARNATAKA|DHARWAD|BENCH|SITTING|BENGALURU|KALABURAGI)"))
                {
                    courtHall = $"Court Hall ({judgeName.Trim()})";
                }

                // 1. Check for numbered court hall / court no (e.g. COURT HALL NO : 4, COURT NO. 3, COURT HALL 2, CH NO : 5)
                var chNumMatch = Regex.Match(fullText, @"(?:\bCOURT\s+HALL\s*(?:NO\.?|NUMBER)?|\bCOURT\s+NO\.?|\bCH\s*(?:NO\.?|NUMBER)?)\s*[:\s\-]*(\d{1,2})\b", RegexOptions.IgnoreCase);
                if (chNumMatch.Success && chNumMatch.Groups[1].Value != "0")
                {
                    string hNum = chNumMatch.Groups[1].Value.Trim();
                    if (hNum == "98") hNum = "9"; // Normalize OCR/whitespace artifact Hall 98 -> Hall 9
                    bool isDb = Regex.IsMatch(fullText.Substring(0, Math.Min(1200, fullText.Length)), @"\bDIVISION\s+BENCH\b", RegexOptions.IgnoreCase);
                    courtHall = isDb ? $"COURT HALL NO : {hNum} (Division Bench)" : $"COURT HALL NO : {hNum}";
                }
                // 2. Chief Justice's Court
                else if (Regex.IsMatch(fullText.Substring(0, Math.Min(1200, fullText.Length)), @"\bCHIEF\s+JUSTICE(?:'S)?\s+COURT\b", RegexOptions.IgnoreCase))
                {
                    courtHall = "Court Hall 1 (Chief Justice)";
                }
                // 3. Registrar / In Chambers
                else if (Regex.IsMatch(fullText.Substring(0, Math.Min(1200, fullText.Length)), @"\b(ADDL\.?\s*REGISTRAR\s*JUDICIAL|REGISTRAR\s*JUDICIAL|ADDL\.?\s*REGISTRAR\s*GENERAL|REGISTRAR\s*GENERAL)\b", RegexOptions.IgnoreCase))
                {
                    bool inChambers = Regex.IsMatch(fullText.Substring(0, Math.Min(1200, fullText.Length)), @"\bIN\s+CHAMBERS?\b", RegexOptions.IgnoreCase);
                    courtHall = inChambers ? "In Chambers (Addl. Registrar Judicial)" : "Court Hall (Addl. Registrar Judicial)";
                }

                // Extract Cause List No header
                string causeListNo = "1";
                var clNoMatch = Regex.Match(causelistType ?? fullText, @"Cause\s+List\s+No\.?\s*(\d+)", RegexOptions.IgnoreCase);
                if (clNoMatch.Success)
                {
                    causeListNo = clNoMatch.Groups[1].Value.Trim();
                }

                // Strip running page headers and website links so serial numbers and case codes detach cleanly
                // Pre-process fullText:
                // 1. Separate 4-digit years from serial numbers before case types: e.g. "202544WP" -> "2025 44 WP"
                fullText = Regex.Replace(fullText, @"\b(19\d{2}|20\d{2})(\d{1,3}(?:\.\d{1,2})?)(?=(?:wt)?(?:WP|WA|CCC|CP|RP|EP|MFA|MSA|CR|CRP|CRL)\b)", "$1 $2 ", RegexOptions.IgnoreCase);
                // 2. Separate R/P/A-numbers from serial numbers: e.g. "R1660WP" -> "R16 60 WP"
                fullText = Regex.Replace(fullText, @"\b([RPA]\d{1,2})(\d{1,2})(?=(?:wt)?(?:WP|WA|CCC|CP|RP|EP|MFA|MSA|CR|CRP|CRL)\b)", "$1 $2 ", RegexOptions.IgnoreCase);
                // 3. Separate trailing letters from serial numbers: e.g. "RAO27WP" -> "RAO 27 WP"
                fullText = Regex.Replace(fullText, @"(?<=[A-Za-z])(\d{1,3}(?:\.\d{1,2})?)(?=(?:wt)?(?:WP|WA|CCC|CP|RP|EP|MFA|MSA|CR|CRP|CRL)\b)", " $1 ", RegexOptions.IgnoreCase);
                // 4. In Karnataka High Court, headers have the pattern "031120261.367422WP" (Date + ListNo + Dot + BenchId + SerialNo + CaseType).
                if (!string.IsNullOrEmpty(benchId))
                {
                    fullText = Regex.Replace(fullText, $@"\b\d{{8}}\d*\.{Regex.Escape(benchId)}\b", " ", RegexOptions.IgnoreCase);
                }
                fullText = Regex.Replace(fullText, @"Website:http[^\s]*|Page\s+\d+\s+of\s+\d+|\b\d{8}\d*\.\d{3,6}\b", " ", RegexOptions.IgnoreCase);

                // Regex to match item starting row: (Sl.No.) (CaseType) (RegNo/RegYear)
                // In NAPIX PDF text extracted by PdfPig, serial number is often joined to case type without whitespace (e.g. "41WA/100206/2025" or "18WP 64148/2011")
                // Prefix does NOT include 0-9 so leading digits (e.g. "1" in "10WP") are never eaten
                var itemRegex = new Regex(@"(?:^|[\s\r\n\t\.\)\:\-\|\/,]|[A-Za-z]+[\.\:\s]*)(\d{1,3}(?:\.\d{1,2})?)\s*((?:WP|WA|CCC|CP|RP|EP|MFA|MSA|CR|CRP|CRL|EX|MA|RA|RSA|RFA|OS|CA|CC)(?:\.[A-Za-z]+|\([A-Za-z0-9\-]+\))?(?:\s*NO\.?)?)[\s/]+(\d+/\d{4})", RegexOptions.IgnoreCase);
                var matches = itemRegex.Matches(fullText);

                for (int i = 0; i < matches.Count; i++)
                {
                    var m = matches[i];

                    // Check for inline Court Hall transition preceding this item (e.g. concatenated multi-court cause lists)
                    int prevItemEnd = (i == 0) ? 0 : matches[i - 1].Index + matches[i - 1].Length;
                    if (m.Index > prevItemEnd)
                    {
                        string segmentBefore = fullText.Substring(prevItemEnd, m.Index - prevItemEnd);
                        var inlineChMatch = Regex.Match(segmentBefore, @"(?:\bCOURT\s+HALL\s*(?:NO\.?|NUMBER)?|\bCOURT\s+NO\.?|\bCH\s*(?:NO\.?|NUMBER)?)\s*[:\s\-]*(\d{1,2})\b", RegexOptions.IgnoreCase);
                        if (inlineChMatch.Success && !string.IsNullOrWhiteSpace(inlineChMatch.Groups[1].Value) && inlineChMatch.Groups[1].Value != "0")
                        {
                            string chVal = inlineChMatch.Groups[1].Value.Trim();
                            if (chVal == "98") chVal = "9";
                            bool isDb = Regex.IsMatch(segmentBefore, @"\bDIVISION\s+BENCH\b", RegexOptions.IgnoreCase);
                            courtHall = isDb ? $"COURT HALL NO : {chVal} (Division Bench)" : $"COURT HALL NO : {chVal}";
                        }
                        else if (Regex.IsMatch(segmentBefore, @"\b(ADDL\.?\s*REGISTRAR\s*JUDICIAL|REGISTRAR\s*JUDICIAL)\b", RegexOptions.IgnoreCase))
                        {
                            bool inChambers = Regex.IsMatch(segmentBefore, @"\bIN\s+CHAMBERS?\b", RegexOptions.IgnoreCase);
                            courtHall = inChambers ? "In Chambers (Addl. Registrar Judicial)" : "Court Hall (Addl. Registrar Judicial)";
                        }
                    }

                    string rawSerialNo = m.Groups[1].Value.Trim();
                    string serialNo = Regex.Match(rawSerialNo, @"\d{1,3}(?:\.\d{1,2})?$")?.Value ?? rawSerialNo;

                    // Serial Number Sanity:
                    // 1. If serialNo is "0" (e.g. from "10WP" where "1" was consumed before the match):
                    if (serialNo == "0")
                    {
                        int prefixStart = Math.Max(0, m.Index - 5);
                        string prefixSub = fullText.Substring(prefixStart, m.Index - prefixStart);
                        var prevDigitMatch = Regex.Match(prefixSub, @"(\d)$");
                        if (prevDigitMatch.Success)
                        {
                            serialNo = prevDigitMatch.Groups[1].Value + "0";
                        }
                        else
                        {
                            serialNo = "10";
                        }
                    }

                    // 2. Disentangle prepended page numbers (e.g., Page 2 prepended to Serial 11 -> "211", Page 5 to 47 -> "547", Page 7 to 23 -> "723", Page 8 to 17 -> "817")
                    // In regular court halls (not Addl Registrar General/Judicial office objections boards), listings rarely exceed 150.
                    bool isRegistrarBoard = courtHall.Contains("REGISTRAR", StringComparison.OrdinalIgnoreCase);
                    if (!isRegistrarBoard && int.TryParse(serialNo, out int slInt) && slInt > 150)
                    {
                        if (list.Count > 0)
                        {
                            string lastSl = list[list.Count - 1].CauseListItemNo;
                            string lastBase = lastSl.Contains('.') ? lastSl.Split('.')[0] : lastSl;
                            if (serialNo.EndsWith(lastBase))
                            {
                                serialNo = lastSl.Contains('.') ? $"{lastBase}.2" : lastBase;
                            }
                            else if (serialNo.Length == 3)
                            {
                                serialNo = serialNo.Substring(1);
                            }
                            else if (serialNo.Length == 4)
                            {
                                serialNo = serialNo.Substring(2);
                            }
                        }
                        else
                        {
                            if (serialNo.Length == 3)
                            {
                                serialNo = serialNo.Substring(1);
                            }
                            else if (serialNo.Length == 4)
                            {
                                serialNo = serialNo.Substring(2);
                            }
                        }
                    }

                    string rawCaseType = m.Groups[2].Value.Trim().ToUpperInvariant();
                    string caseType = Regex.Replace(rawCaseType, @"\s+NO\.?", "").Trim();
                    string caseNoWithYr = m.Groups[3].Value.Trim();

                    string regNumber = caseNoWithYr;
                    string regYear = targetDate.Year.ToString();
                    var parts = caseNoWithYr.Split('/');
                    if (parts.Length == 2)
                    {
                        regNumber = parts[0].Trim();
                        regYear = parts[1].Trim();
                    }
                    string cleanNum = Regex.Replace(regNumber, @"[^\d]", "").TrimStart('0');
                    if (int.TryParse(regYear, out int yrVal))
                    {
                        if (yrVal < 100) yrVal += 2000;
                        regYear = yrVal.ToString();
                    }

                    int startIndex = m.Index + m.Length;
                    int endIndex = (i + 1 < matches.Count) ? matches[i + 1].Index : fullText.Length;
                    string blockText = (startIndex < fullText.Length && endIndex > startIndex)
                        ? fullText.Substring(startIndex, endIndex - startIndex)
                        : "";

                    string normCaseType = Regex.Replace(caseType, @"[^\w]", "").ToUpperInvariant();
                    if (normCaseType.Contains("WRITPETITION") || normCaseType == "WP") normCaseType = "WP";
                    else if (normCaseType.Contains("WRITAPPEAL") || normCaseType == "WA") normCaseType = "WA";
                    else if (normCaseType.Contains("MISCELLANEOUSFIRSTAPPEAL") || normCaseType == "MFA") normCaseType = "MFA";
                    else if (normCaseType.Contains("CONTEMPTOFCALL") || normCaseType == "CCC") normCaseType = "CCC";
                    else if (normCaseType.Contains("REGULARSECONDAPPEAL") || normCaseType == "RSA") normCaseType = "RSA";

                    string itemKeyWithYr = $"{normCaseType}_{cleanNum}_{regYear}".ToUpperInvariant();
                    bool isKnownTracked = knownTrackedKeys != null && knownTrackedKeys.Contains(itemKeyWithYr);

                    // Check if block contains NWKRTC relevance or is an actively tracked case in NWKRTC database
                    if (!isKnownTracked && !IsNwkrtcRelated(blockText, estCode, caseType))
                    {
                        continue;
                    }

                    // Extract Stage / Purpose
                    string stage = "HEARING";
                    var stageMatch = Regex.Match(blockText, @"\b(ORDERS|HEARING|PRELIMINARY HEARING|ADMISSION|FINAL HEARING|FOR COMPLIANCE|DISMISSAL)\b", RegexOptions.IgnoreCase);
                    if (stageMatch.Success)
                    {
                        stage = stageMatch.Value.ToUpperInvariant();
                    }

                    bool hasExplicitNwkrtc = Regex.IsMatch(blockText, @"(?i)(NWKRTC|N\.?W\.?K\.?R\.?T\.?C\.?|NKWRTC|NWKSRTC|NORTH\s*[- ]?WEST|INTERNAL\s+INSURANCE\s+FUND|SELF\s+INSURANCE\s+FUND|GOKUL\s*ROAD)");

                    // Subject Classification Gate:
                    // Strictly allow Labour (L, KSRTC), Gratuity (L, PG), Service (S, KSRTC), Commercial Tender (GM, TEN),
                    // and Motor Accident Appeals (MFA / MSA) under MV, ECA, WC categories
                    // Strictly exclude Land Revenue (KLR, RES), Land Acquisition (LA, RES / LAC), and general civil/criminal/tax disputes
                    string subjectCategory = "";
                    var allowedCatMatch = Regex.Match(blockText, @"\(\s*(?:L\s*,\s*[A-Za-z0-9\/\-]+|S\s*,\s*[A-Za-z0-9\/\-]+|GM\s*,\s*(?:TEN|CON|RES)|MV\s*,\s*[A-Za-z0-9\/\-]*|ECA\s*,?|WC\s*,?)\s*\)", RegexOptions.IgnoreCase);
                    var excludedCatMatch = Regex.Match(blockText, @"\(\s*(?:KLR|LA|LAC|GM\s*,\s*(?:CPC|CON)|TAX|EDN|HRC)\b", RegexOptions.IgnoreCase);

                    if (!isKnownTracked && excludedCatMatch.Success)
                    {
                        continue; // Strictly exclude Land Revenue, Land Acquisition, General Civil, Tax, etc.
                    }

                    // Also exclude Land Acquisition/SLAO/UKP in MFA/MSA even if category parentheses are absent
                    if (!isKnownTracked && (caseType.Equals("MFA", StringComparison.OrdinalIgnoreCase) || caseType.Equals("MSA", StringComparison.OrdinalIgnoreCase)) &&
                        Regex.IsMatch(blockText, @"(?i)\b(SPECIAL\s*LAND|LAND\s*ACQUISITION|SLAO|UKP|UPPER\s*KRISHNA|LAC\s*NO|L\.A\.C)\b") &&
                        !Regex.IsMatch(blockText, @"(?i)(NWKRTC|NKWRTC|NORTH\s*[- ]?WEST)"))
                    {
                        continue;
                    }

                    if (allowedCatMatch.Success)
                    {
                        subjectCategory = allowedCatMatch.Value.Trim();
                    }
                    else
                    {
                        var anyCatMatch = Regex.Match(blockText, @"\(\s*([A-Za-z]+\s*,\s*[A-Za-z0-9\/\-]+)\s*\)", RegexOptions.IgnoreCase);
                        if (anyCatMatch.Success)
                        {
                            // If it matches a non-transport civil/revenue exclusion without NWKRTC, exclude it
                            if (Regex.IsMatch(anyCatMatch.Value, @"(?i)\b(KLR|TAX|EDN|HRC|LA|LAC|CPC)\b") && !hasExplicitNwkrtc)
                            {
                                continue;
                            }
                            subjectCategory = anyCatMatch.Value.Trim();
                        }
                        else
                        {
                            // In some benches (e.g. Division Bench Writ Appeals / VS-format lists / Contempt CCC), category column is omitted or empty e.g. (, )
                            if (caseType.Equals("CCC", StringComparison.OrdinalIgnoreCase))
                            {
                                subjectCategory = "(CCC)";
                            }
                            else if (caseType.Equals("MFA", StringComparison.OrdinalIgnoreCase) || caseType.Equals("MSA", StringComparison.OrdinalIgnoreCase))
                            {
                                subjectCategory = (blockText.Contains("DEATH", StringComparison.OrdinalIgnoreCase) || 
                                                   blockText.Contains("FATAL", StringComparison.OrdinalIgnoreCase)) 
                                                   ? "(MV, D)" 
                                                   : "(MV, I)";
                            }
                            else
                            {
                                subjectCategory = (blockText.Contains("LABOUR", StringComparison.OrdinalIgnoreCase) || 
                                                   blockText.Contains("WORKMAN", StringComparison.OrdinalIgnoreCase) || 
                                                   blockText.Contains("INDUSTRIAL", StringComparison.OrdinalIgnoreCase)) 
                                                   ? "(L, KSRTC)" 
                                                   : "(S, KSRTC)";
                            }
                        }
                    }

                    // Extract Petitioner and Respondent
                    string petitioner = "";
                    string respondent = "";
                    string advocate = "";

                    if (blockText.Contains("PET:", StringComparison.OrdinalIgnoreCase))
                    {
                        int petIdx = blockText.IndexOf("PET:", StringComparison.OrdinalIgnoreCase);
                        int resIdx = blockText.IndexOf("RES:", StringComparison.OrdinalIgnoreCase);
                        if (resIdx > petIdx)
                        {
                            petitioner = blockText.Substring(petIdx + 4, resIdx - (petIdx + 4)).Trim();
                            respondent = blockText.Substring(resIdx + 4).Trim();
                        }
                        else
                        {
                            petitioner = blockText.Substring(petIdx + 4).Trim();
                        }
                    }
                    else if (blockText.Contains("RES:", StringComparison.OrdinalIgnoreCase))
                    {
                        int resIdx = blockText.IndexOf("RES:", StringComparison.OrdinalIgnoreCase);
                        respondent = blockText.Substring(resIdx + 4).Trim();
                    }
                    else
                    {
                        // Handle VS format (common in Division Bench & Single Judge orders lists)
                        // Seamlessly handles embedded VS even without spaces: "DANDINAVARVSTHE", "BAGBANVSMANAGING", "PATAGARVSTHE"
                        var vsMatch = Regex.Match(blockText, @"(?:\s+|\b|(?<=[A-Za-z0-9\.\)]))\s*VS\s*(?:\s+|\b|(?=[A-Za-z]))", RegexOptions.IgnoreCase);
                        if (vsMatch.Success)
                        {
                            string beforeVs = blockText.Substring(0, vsMatch.Index).Trim().Trim(',', ' ', '\r', '\n');
                            string afterVs = blockText.Substring(vsMatch.Index + vsMatch.Length).Trim();

                            int lastParen = beforeVs.LastIndexOf(')');
                            petitioner = (lastParen >= 0 && lastParen < beforeVs.Length - 1) ? beforeVs.Substring(lastParen + 1).Trim() : beforeVs;

                            var resMatch = Regex.Match(afterVs, @"^(.*?)(?=(?:Mr\.|ADV|IA\s*NO|\d+WP|\d+WA|$))", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                            respondent = resMatch.Success && !string.IsNullOrWhiteSpace(resMatch.Value) ? resMatch.Value.Trim() : afterVs;
                        }
                    }

                    // Strip any attached page header/footer metadata from petitioner and respondent
                    petitioner = Regex.Replace(petitioner, @"Website:http[^\s]*|Page\s+\d+\s+of\s+\d+|COURT\s+HALL\s+NO[^

]*|Cause\s+List\s+No[^

]*|Sl\.No\.[^

]*|Case\s+No\.[^

]*", " ", RegexOptions.IgnoreCase);
                    respondent = Regex.Replace(respondent, @"Website:http[^\s]*|Page\s+\d+\s+of\s+\d+|COURT\s+HALL\s+NO[^

]*|Cause\s+List\s+No[^

]*|Sl\.No\.[^

]*|Case\s+No\.[^

]*", " ", RegexOptions.IgnoreCase);

                    // Extract Counsel/Advocate if present (covers Dharwad, Bengaluru, Kalaburagi standing counsel)
                    var advMatch = Regex.Match(blockText, @"(?:SANTOSHKUMAR\s*(?:G\s*)?RAMPUR|S\s*G\s*RAMPUR|RAMPUR|V\s*V\s*AREKERI|AREKERI|UMESH\s*(?:C\s*)?AINAPUR|AINAPUR|HARISH\s*(?:S\s*)?MAIGUR|MAIGUR|MADANMOHAN\s*(?:M\s*)?KHANNUR|M\s*M\s*KHANNUR|PRASHANT\s*(?:S\s*)?HOSMANI|P\s*S\s*HOSMANI|PRASHANT\s*HOSMANI|PRAKASH\s*(?:N\s*)?HOSAMAN[EI]|P\s*N\s*HOSAMANE|KINI\s*N\s*S|N\s*S\s*KINI|SUNITHA\s*(?:P\s*)?KALASOOR|VEENA\s*HEGDE|HEGDE\s*VEENA|VEERESH\s*(?:R\s*)?BUDIHAL|SHIVAKUMAR\s*(?:S\s*)?BADAWADAGI|S\s*S\s*BHUTI|S\s*C\s*BHUTI|CHANDRASHEKHAR\s*(?:M\s*)?HOSAMANI|C\s*M\s*HOSAMANI|S\s*L\s*MATTI|SHIVANAND\s*L\s*MATTI|VAISHALI\s*(?:K\s*)?KALADAGI|ROHIT\s*(?:S\s*)?PATIL|MANJUNATH\s*(?:A\s*)?KARIGANNAVAR|D\s*VIJAYKUMAR|D\s*VIJAYA\s*KUMAR|PREMAVATHI\s*(?:B\s*)?PATIL|SHWETA\s*KULKARNI|B\s*L\s*SANJEEV|H\s*R\s*GUNDAPPA|F\s*S\s*DABALI|SANTOSH\s*(?:B\s*)?MANE|(?:HANAMANTREDDY|MALLIKARJUN)?\s*(?:S\s*)?SAHUKAR|LINGARAJ\s*MARADI|RAVI\s*HEGDE|KALPANA\s*(?:T\s*)?M|KUPPELUR)", RegexOptions.IgnoreCase);
                    if (advMatch.Success)
                    {
                        advocate = advMatch.Value.ToUpperInvariant();

                        // Clean advocate from respondent if embedded
                        if (!string.IsNullOrEmpty(respondent))
                        {
                            int advIdx = respondent.IndexOf(advMatch.Value, StringComparison.OrdinalIgnoreCase);
                            if (advIdx >= 0)
                            {
                                respondent = respondent.Substring(0, advIdx).Trim();
                            }
                            respondent = Regex.Replace(respondent, @"\bFOR\s*(?:R\d+|\bPROP\.?\b|\bRESPONDENT\b).*", "", RegexOptions.IgnoreCase).Trim();
                        }

                        // Clean advocate from petitioner if embedded
                        if (!string.IsNullOrEmpty(petitioner))
                        {
                            int advIdx = petitioner.IndexOf(advMatch.Value, StringComparison.OrdinalIgnoreCase);
                            if (advIdx >= 0)
                            {
                                petitioner = petitioner.Substring(0, advIdx).Trim();
                            }
                        }
                    }

                    // Strip any attached page header/footer metadata from petitioner and respondent
                    petitioner = Regex.Replace(petitioner, @"Website:http[^\s]*|Page\s+\d+\s+of\s+\d+|COURT\s*HALL\s*NO\s*[:\s]*\d+.*|\d+\s+of\s+\d+.*", " ", RegexOptions.IgnoreCase);
                    respondent = Regex.Replace(respondent, @"Website:http[^\s]*|Page\s+\d+\s+of\s+\d+|COURT\s*HALL\s*NO\s*[:\s]*\d+.*|\d+\s+of\s+\d+.*", " ", RegexOptions.IgnoreCase);

                    petitioner = Regex.Replace(petitioner, @"\s+", " ").Trim();
                    respondent = Regex.Replace(respondent, @"\s+", " ").Trim();

                    if (petitioner.Length > 160) petitioner = petitioner.Substring(0, 160).Trim() + "...";
                    if (respondent.Length > 160) respondent = respondent.Substring(0, 160).Trim() + "...";

                    // Role detection strictly via NwkrtcPartyMatcher
                    string role = "With NWKRTC";
                    bool petIsCorp = NwkrtcPartyMatcher.IsNwkrtcEntity(petitioner, out string petDesig, estCode);
                    bool resIsCorp = NwkrtcPartyMatcher.IsNwkrtcEntity(respondent, out string resDesig, estCode);
                    bool hasStandingCounsel = Regex.IsMatch(blockText, @"(?i)(MADANMOHAN|KHANNUR|HOSMANI|HOSAMANI|HOSAMANE|KINI|KALASOOR|BUDIHAL|BADAWADAGI|BHUTI|MATTI|KALADAGI|KARIGANNAVAR|DABALI|GUNDAPPA|SANJEEV|SAHUKAR|RAMPUR|AREKERI|AINAPUR|MAIGUR)");
                    bool isDharwadBench = string.Equals(estCode, "KAHC02", StringComparison.OrdinalIgnoreCase);

                    // If neither petitioner nor respondent explicitly mentions NWKRTC in the headline,
                    // check if the case is a known tracked NWKRTC case or if an empanelled NWKRTC Standing Counsel
                    // appears on behalf of NWKRTC (e.g. co-respondent in MFA appeals where only R1 is named in cause list)
                    if (!petIsCorp && !resIsCorp)
                    {
                        if (isKnownTracked)
                        {
                            resIsCorp = true;
                            resDesig = "Tracked Case";
                            role = "Against NWKRTC";
                        }
                        else if (hasStandingCounsel && isDharwadBench)
                        {
                            if (Regex.IsMatch(blockText, @"(?i)(FOR\s+(?:PETITIONER|APPELLANT)|PET:\s*[^;\n]*\b(MADANMOHAN|KHANNUR|HOSMANI|HOSAMANI|HOSAMANE|KINI|KALASOOR|BUDIHAL|BADAWADAGI|BHUTI|MATTI|KALADAGI|KARIGANNAVAR|DABALI|GUNDAPPA|SANJEEV|SAHUKAR|RAMPUR|AREKERI|AINAPUR|MAIGUR))"))
                            {
                                petIsCorp = true;
                                petDesig = "Petitioner Corporation";
                                role = "By NWKRTC";
                            }
                            else
                            {
                                resIsCorp = true;
                                resDesig = "Respondent Corporation";
                                role = "Against NWKRTC";
                            }
                        }
                        else
                        {
                            continue;
                        }
                    }

                    if (petIsCorp && !resIsCorp)
                    {
                        role = "By NWKRTC";
                    }
                    else if (!petIsCorp && resIsCorp)
                    {
                        role = "Against NWKRTC";
                    }
                    else
                    {
                        role = "By NWKRTC";
                    }

                    if (role == "With NWKRTC")
                    {
                        if (Regex.IsMatch(blockText, @"(?i)(FOR\s+PETITIONER|FOR\s+APPELLANT)"))
                        {
                            bool advIsNwkrtc = Regex.IsMatch(blockText, @"(?i)(MADANMOHAN|KHANNUR|HOSMANI|HOSAMANI|HOSAMANE|KINI|KALASOOR|HEGDE|BUDIHAL|BADAWADAGI|BHUTI|MATTI|KALADAGI|MARADI|SAHUKAR|KARIGANNAVAR|DABALI|GUNDAPPA|SANJEEV|KUPPELUR)\s+FOR\s+(?:PETITIONER|APPELLANT)");
                            if (advIsNwkrtc) role = "By NWKRTC";
                        }
                        if (role == "With NWKRTC" && Regex.IsMatch(blockText, @"(?i)(FOR\s+RESPONDENT|FOR\s+R1|FOR\s+R2|FOR\s+RES)"))
                        {
                            bool advIsNwkrtc = Regex.IsMatch(blockText, @"(?i)(MADANMOHAN|KHANNUR|HOSMANI|HOSAMANI|HOSAMANE|KINI|KALASOOR|HEGDE|BUDIHAL|BADAWADAGI|BHUTI|MATTI|KALADAGI|MARADI|SAHUKAR|KARIGANNAVAR|DABALI|GUNDAPPA|SANJEEV|KUPPELUR)\s+FOR\s+(?:RESPONDENT|R1|R2|R\d+|RES)");
                            if (advIsNwkrtc) role = "Against NWKRTC";
                        }
                    }

                    string cnrSynth = $"{estCode}{caseType}{regNumber}{regYear}".PadRight(16, '0').Substring(0, 16);
                    string benchName = estCode == "KAHC02" ? "Dharwad Bench" : (estCode == "KAHC03" ? "Kalaburagi Bench" : "Principal Bench (Bengaluru)");

                    // Disambiguate only if the exact serial number is already present in this Court Hall (e.g. companion cases sharing the same item number)
                    if (list.Count > 0 && list.Any(x => !string.IsNullOrEmpty(x.CourtHall) && x.CourtHall.StartsWith(courtHall) && x.CauseListItemNo == serialNo))
                    {
                        string baseSl = serialNo.Contains('.') ? serialNo.Split('.')[0] : serialNo;
                        int suffix = 1;
                        while (list.Any(x => !string.IsNullOrEmpty(x.CourtHall) && x.CourtHall.StartsWith(courtHall) && x.CauseListItemNo == $"{baseSl}.{suffix}"))
                        {
                            suffix++;
                        }
                        serialNo = $"{baseSl}.{suffix}";
                    }

                    list.Add(new PartyCaseSearchResultItem
                    {
                        CNRNumber = cnrSynth,
                        CaseType = caseType,
                        RegNumber = regNumber,
                        RegYear = regYear,
                        PetitionerName = !string.IsNullOrWhiteSpace(petitioner) ? petitioner : (role == "By NWKRTC" ? "The Managing Director, NWKRTC" : "Petitioner"),
                        RespondentName = !string.IsNullOrWhiteSpace(respondent) ? respondent : (role == "Against NWKRTC" ? "The Managing Director, NWKRTC" : "Respondent"),
                        Advocate = advocate,
                        SubjectCategory = subjectCategory,
                        NwkrtcRole = role,
                        MatchedDesignation = role == "By NWKRTC" ? "Petitioner Management" : "Respondent Corporation",
                        EstablishmentName = $"High Court of Karnataka, {benchName}",
                        HighCourtBench = benchName,
                        NextHearingDate = targetDate,
                        CaseStage = stage,
                        CourtHall = $"{courtHall} (Serial No. {serialNo})",
                        CauseListNo = causeListNo,
                        CauseListItemNo = serialNo,
                        // ListingStatus computed automatically
                        IsListedToday = true,
                        IsTrackedInMyCases = false
                    });

                    // Companion cases extraction (e.g. WITH WP 104857/2024 or CONNECTED WITH MFA 100234/2019)
                    var companionRegex = new Regex(@"(?:WITH|CONNECTED\s+WITH|C/W)[\s:]*([A-Za-z]+(?:\.[A-Za-z]+|\([A-Za-z0-9\-]+\))?(?:\s*NO\.?)?)[\s/]+(\d+/\d{4})", RegexOptions.IgnoreCase);
                    var compMatches = companionRegex.Matches(blockText);
                    int compIdx = 1;
                    foreach (Match cm in compMatches)
                    {
                        string cRawType = cm.Groups[1].Value.Trim().ToUpperInvariant();
                        string cType = Regex.Replace(cRawType, @"\s+NO\.?", "").Trim();
                        string cCaseNoWithYr = cm.Groups[2].Value.Trim();
                        var cParts = cCaseNoWithYr.Split('/');
                        if (cParts.Length == 2)
                        {
                            string cRegNo = cParts[0].Trim();
                            string cRegYr = cParts[1].Trim();
                            string cCnrSynth = $"{estCode}{cType}{cRegNo}{cRegYr}".PadRight(16, '0').Substring(0, 16);
                            string baseSl = serialNo.Contains('.') ? serialNo.Split('.')[0] : serialNo;
                            string cSerialNo = $"{baseSl}.{compIdx++}";
                            list.Add(new PartyCaseSearchResultItem
                            {
                                CNRNumber = cCnrSynth,
                                CaseType = cType,
                                RegNumber = cRegNo,
                                RegYear = cRegYr,
                                PetitionerName = !string.IsNullOrWhiteSpace(petitioner) ? petitioner : (role == "By NWKRTC" ? "The Managing Director, NWKRTC" : "Petitioner"),
                                RespondentName = !string.IsNullOrWhiteSpace(respondent) ? respondent : (role == "Against NWKRTC" ? "The Managing Director, NWKRTC" : "Respondent"),
                                Advocate = advocate,
                                SubjectCategory = subjectCategory,
                                NwkrtcRole = role,
                                MatchedDesignation = role == "By NWKRTC" ? "Petitioner Management" : "Respondent Corporation",
                                EstablishmentName = $"High Court of Karnataka, {benchName}",
                                HighCourtBench = benchName,
                                NextHearingDate = targetDate,
                                CaseStage = stage,
                                CourtHall = $"{courtHall} (Serial No. {cSerialNo})",
                                CauseListNo = causeListNo,
                                CauseListItemNo = cSerialNo,
                                IsListedToday = true,
                                IsTrackedInMyCases = false
                            });
                        }
                    }
                }
            }
            catch (Exception)
            {
                // In static parser, return partial parsed list on error
            }

            return list;
        }

        public static bool IsNwkrtcRelated(string text, string estCode = "KAHC02", string caseType = "")
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            bool isMfaOrMsa = caseType.Equals("MFA", StringComparison.OrdinalIgnoreCase) || 
                              caseType.Equals("MSA", StringComparison.OrdinalIgnoreCase);

            bool isDharwadBench = string.Equals(estCode, "KAHC02", StringComparison.OrdinalIgnoreCase);

            // Empanelled NWKRTC Standing Counsel check (Dharwad Bench)
            bool hasStandingCounsel = Regex.IsMatch(text, @"(?i)(MADANMOHAN|KHANNUR|HOSMANI|HOSAMANI|HOSAMANE|KINI|KALASOOR|BUDIHAL|BADAWADAGI|BHUTI|MATTI|KALADAGI|KARIGANNAVAR|DABALI|GUNDAPPA|SANJEEV|SAHUKAR|RAMPUR|AREKERI|AINAPUR|MAIGUR)");
            bool hasDivisionalController = Regex.IsMatch(text, @"(?i)(DIVIS?I?ONAL\s*CONTROL+ER|DIVIS?I?ONALCONTROL+ER|DEPOT\s*MANAGER|DEPOTMANAGER|CHIEF\s*PERSONN?EL\s*MANAGER|C\.?P\.?M\.?\b|DISCIPLINARY\s*AUTHORITY)");

            // 0A. Direct NWKRTC keywords check (used across all downstream exclusion checks)
            bool hasExplicitNwkrtc = Regex.IsMatch(text, @"(?i)(NWKRTC|N[-.\s]*W[-.\s]*K[-.\s]*R[-.\s]*T[-.\s]*C\.?|N[-.\s]*W[-.\s]*K[-.\s]*S[-.\s]*R[-.\s]*T[-.\s]*C\.?|NKWRTC|NWKSRTC|NORTH\s*[- ]?WEST|INTERNAL\s+INSURANCE\s+FUND|SELF\s+INSURANCE\s+FUND|GOKUL\s*ROAD)");
            bool hasNwkrtcDivision = Regex.IsMatch(text, @"(?i)(HUBBALLI|HUBLI|BELAGAVI|BELGAUM|BAGALKOT|GADAG|HAVERI|UTTARA\s*KANNADA|CHIKKODI|SIRSI)");

            // 0B. EXCLUSION: Insurance Companies (dominates MFA claims)
            // Exclude private and state insurance companies UNLESS NWKRTC or an NWKRTC division is an explicitly named party
            if (Regex.IsMatch(text, @"(?i)\b(UNITED\s+INDIA|NATIONAL\s+INSURANCE|NEW\s+INDIA\s+ASSURANCE|ORIENTAL\s+INSURANCE|ICICI\s+LOMBARD|BAJAJ\s+ALLIANZ|SHRIRAM\s+GENERAL|CHOLAMANDALAM|RELIANCE\s+GENERAL|IFFCO\s*TOKIO|TATA\s*AIG|SBI\s+GENERAL|ROYAL\s+SUNDARAM|HDFC\s*ERGO|GO\s*DIGIT|DIGIT\s+INSURANCE|UNIVERSAL\s+SOMPO|MAGMA\s*HDI|LIBERTY\s+GENERAL|STAR\s+HEALTH|FUTURE\s+GENERALI|KOTAK\s+MAHINDRA\s+GENERAL|CARE\s+HEALTH|RAHEJA|ZUNO|ACKO|EDELWEISS|KGID|K\.?G\.?I\.?D|KARNATAKA\s+GOVERNMENT\s+INSURANCE)\b") &&
                !hasExplicitNwkrtc && !(hasNwkrtcDivision && (hasStandingCounsel || hasDivisionalController)))
            {
                return false;
            }

            // 0C. EXCLUSION: Non-transport government departments, revenue, land acquisition, civic bodies, electricity boards
            if (Regex.IsMatch(text, @"(?i)\b(WEST\s*COAST\s*PAPER|PAPER\s*MILLS|POWERGRID|RENEWABLE|CENTRAL\s+TAX|INCOME\s+TAX|LAND\s+TRIBUNAL|LAND\s+RECORDS|DEPUTY\s+COMMISSIONER|ASST\.?\s*COMMISSIONER|TAHSILDAR|POLICE|SUPERINTENDENT\s+OF\s+POLICE|COMMISSIONER\s+OF\s+POLICE|DIRECTOR\s+GENERAL\s+OF\s+POLICE|PWD|PUBLIC\s+WORKS|SPECIAL\s*LAND|LAND\s*ACQUISITION|SLAO|UKP|UPPER\s*KRISHNA|GRAM\s+PANCHAYAT|TALUK\s+PANCHAYAT|ZILLA\s+PANCHAYAT|MUNICIPAL|HDMC|CITY\s+CORPORATION|HESCOM|BESCOM|GESCOM|CHESCOM|MESCOM|KPTCL|KARNATAKA\s+POWER|ELECTRICITY\s+SUPPLY|KRISHNA\s+BHAGYA|KBJNL|KARNATAKA\s+NEERAVARI|KNNL|HOUSING\s+BOARD|KHB|KUWSDB|KUIDFC|URBAN\s+DEVELOPMENT\s+AUTHORITY|APMC|AGRICULTURE\s+DEPARTMENT|HORTICULTURE|FISHERIES|HEALTH\s+DEPARTMENT|DISTRICT\s+HEALTH\s+OFFICER|DHO|EDUCATION\s+DEPARTMENT|DDPI|BEO|BLOCK\s+EDUCATION|PUBLIC\s+INFORMATION|FOREST\s+DEPARTMENT|CONSERVATOR\s+OF\s+FORESTS|RFO|REGIONAL\s+OFFICER|RAILWAY|RAILWAYS|SOUTH\s+WESTERN\s+RAILWAY|POSTAL\s+DEPARTMENT|BSNL|TELECOM|EXCISE\s+DEPARTMENT|MINING|MINES\s+AND\s+GEOLOGY|ISPAT|STEEL|SUGAR|CEMENT|MASJID|TEMPLE|WAKF|MUZRAI|DIOCESAN|TRUST)\b") &&
                !hasExplicitNwkrtc)
            {
                return false;
            }

            // 0D. EXCLUSION: Sibling Corporations (BMTC, KKRTC, NEKRTC, Central KSRTC)
            // Strip High Court roster subject classification codes like (S, KSRTC ), (L, KSRTC ) first so NWKRTC writs are not falsely excluded
            string textNoSubject = Regex.Replace(text, @"\([A-Za-z0-9\s,]+\s*,\s*KSRTC\s*\)", " ", RegexOptions.IgnoreCase);
            if (!hasExplicitNwkrtc && Regex.IsMatch(textNoSubject, @"(?i)\b(BMTC|KKRTC|NEKRTC|NEKSRTC|BANGALORE|BENGALURU|SHANTH?I\s*NAGAR|CENTRAL\s+OFFICE|KALYANA\s+KARNATAKA|NORTH\s*[- ]?EAST)\b"))
            {
                return false;
            }
            if (!hasExplicitNwkrtc && Regex.IsMatch(textNoSubject, @"(?i)\b(KSRTC|KARNATAKA\s+STATE\s+ROAD\s+TRANSPORT|K\.?S\.?R\.?T\.?C\.?)\b"))
            {
                if (!(isDharwadBench && (hasDivisionalController || hasStandingCounsel)))
                {
                    return false;
                }
            }

            // In non-Dharwad benches, exclude general KSRTC unless explicitly NWKRTC
            if (!isDharwadBench && Regex.IsMatch(textNoSubject, @"(?i)(KSRTC|KARNATAKA\s+STATE\s+ROAD\s+TRANSPORT|K\.?S\.?R\.?T\.?C\.?)") &&
                !hasExplicitNwkrtc)
            {
                return false;
            }

            // Exclude pure State of Karnataka / Government disputes without NWKRTC / RTC context
            if (Regex.IsMatch(text, @"\b(STATE\s+OF\s+KARNATAKA)\b", RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(text, @"(NWKRTC|NKWRTC|NORTH\s*[- ]?WEST|DIVIS?I?ONAL\s*CONTROL+ER|DISCIPLINARY\s*AUTHORITY|MANAGEMENT\s*OF\s*NWKRTC)", RegexOptions.IgnoreCase))
            {
                return false;
            }

            // 1. Direct NWKRTC keywords (highest confidence, including internal insurance & concatenated OCR forms)
            if (hasExplicitNwkrtc ||
                Regex.IsMatch(text, @"(?i)MANAGEMENT\s*OF?\s*NWKRTC") ||
                Regex.IsMatch(text, @"(?i)MANAGEMENT\s*OF?\s*N\.?W\.?K\.?R\.?T\.?C") ||
                text.Contains("NWKRTC", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 1b. NWKRTC territorial divisions & operating hubs with transport/officer context
            if (hasNwkrtcDivision &&
                Regex.IsMatch(text, @"(?i)(DIVIS?I?ONAL\s*CONTROL+ER|DEPOT\s*MANAGER|DISCIPLINARY\s*AUTHORITY|MANAGING\s*DIRECTOR|TRANSPORT|ROAD\s*TRANSPORT|NWKRTC)"))
            {
                return true;
            }

            // In non-Dharwad benches (Bengaluru & Kalaburagi), generic officers without NWKRTC or division context belong to Central KSRTC or KKRTC
            if (!isDharwadBench)
            {
                return false;
            }

            // 2. NWKRTC Officers in Dharwad Bench: Divisional Controller, Depot Manager, CPM, Disciplinary Authority
            if (hasDivisionalController)
            {
                return true;
            }

            // 3. Managing Director: In Dharwad Bench, NWKRTC is sued as The Managing Director in accident and labour appeals.
            // Must NOT be an excluded entity (insurance, land acquisition, electricity, police, etc. - already filtered above).
            // Must have explicit NWKRTC, NWKRTC division, transport context, or NWKRTC standing counsel representation.
            if (Regex.IsMatch(text, @"(?i)(MANAGING\s*DIRECTOR|MANAGINGDIRECTOR|THE\s+MANAGING|THE\s+MANAGEMENT)"))
            {
                if (hasExplicitNwkrtc || hasNwkrtcDivision || Regex.IsMatch(text, @"(?i)(TRANSPORT|ROAD\s*TRANSPORT|NWKRTC|INTERNAL\s+INSURANCE)"))
                {
                    return true;
                }
                if (isDharwadBench && (hasStandingCounsel || (!isMfaOrMsa && Regex.IsMatch(text, @"(?i)(MANAGEMENT|CORPORATION)"))))
                {
                    return true;
                }
            }

            // 4. Standing Counsel representation check
            // Note: Advocate appearance can only corroborate an existing transport entity / officer, never a purely private dispute.
            if (hasStandingCounsel)
            {
                bool hasTransportOfficer = hasDivisionalController || Regex.IsMatch(text, @"(?i)(DIVIS?I?ONAL\s*CONTROL+ER|DEPOT\s*MANAGER|MANAGING\s*DIRECTOR|THE\s+MANAGEMENT|INTERNAL\s+INSURANCE|SELF\s+INSURANCE|ROAD\s*TRANSPORT|NWKRTC|NKWRTC)");
                if (hasTransportOfficer)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
